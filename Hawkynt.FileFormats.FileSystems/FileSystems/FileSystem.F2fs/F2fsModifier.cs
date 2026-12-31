#pragma warning disable CS1591
using System.Buffers.Binary;
using System.Text;

namespace FileSystem.F2fs;

/// <summary>
/// In-place modification of an F2FS image — Add and Remove without a full rebuild.
/// F2FS is a log-structured filesystem: mutations append to the open "current" segments
/// (one per CURSEG_* type), update on-disk NAT/SIT entries, and close with a checkpoint
/// built from those tables, whose journals are empty: an entry in a journal overrides the
/// table, so one that is left behind would hand out blocks that are in use. We write the new state into the OLDER of the two checkpoint
/// packs so the previous one stays as a roll-back snapshot, matching the kernel's
/// alternating-checkpoint design.
/// </summary>
/// <remarks>
/// <para>
/// Layout assumptions match <see cref="F2fsWriter"/>: 4 KiB blocks, 512 blocks per 2 MiB
/// segment, single-segment sections, single-section zones, six reserved "current"
/// segments after the populated regions.
/// </para>
/// <para>
/// Scope: root-level files of up to 923 blocks. Supports (1) removal of files of any size;
/// (2) regular dentry blocks — when the root inline
/// dentry region is full we convert the root directory in place to a non-inline directory
/// whose dentries live in a freshly-allocated HOT_DATA block, with all subsequent Adds
/// landing in the same block; (3) curseg exhaustion — when an open current segment fills
/// up we promote a free main-area segment of the correct CURSEG_* type and start writing
/// there. Genuinely out of scope: subdirectory creation, nested removal, encrypted
/// directories, growing the main-area segment count, multi-level indirect inode trees.
/// </para>
/// </remarks>
internal static class F2fsModifier {
  // --- F2FS on-disk constants (kernel include/linux/f2fs_fs.h) ---
  private const uint F2fsMagic = F2fsWriter.F2fsMagic;
  private const int SuperOffset = F2fsWriter.SuperOffset;
  private const int BlockSize = F2fsWriter.BlockSize;
  private const int BlocksPerSeg = F2fsWriter.BlocksPerSeg;
  private const int SlotLen = F2fsWriter.SlotLen;
  private const uint RootIno = F2fsWriter.RootIno;
  private const byte FtRegFile = F2fsWriter.FtRegFile;
  private const byte FtDir = F2fsWriter.FtDir;
  private const byte F2fsInlineDentry = F2fsWriter.F2fsInlineDentry;
  private const byte F2fsDataExist = F2fsWriter.F2fsDataExist;
  private const int AddrsPerInode = F2fsWriter.AddrsPerInode;

  // A checkpoint pack is the checkpoint, the summaries of the open segments and the checkpoint again.
  // The summaries of the data segments share one block while they fit; else each has its own.
  private const int SummaryEntryBytes = 7;
  private const int CompactSummaryCapacity = (BlockSize - 2 * F2fsWriter.SumJournalSize - F2fsWriter.SumFooterSize) / SummaryEntryBytes; // 439
  internal const int CompactPackBlocks = F2fsWriter.CpPackTotalBlockCount;
  internal const int NormalPackBlocks = 8;

  // Inline-dentry region inside an inode (kernel constants — see F2fsWriter).
  private const int InlineDentryStart = 364;
  private const int NrInlineDentry = F2fsWriter.NrInlineDentry; // 182
  private const int InlineBitmapSize = F2fsWriter.InlineDentryBitmapSize; // 23
  private const int InlineDentryReserved = F2fsWriter.InlineDentryReserved; // 7
  private const int InlineDentryBase = InlineDentryStart + InlineBitmapSize + InlineDentryReserved;
  private const int InlineNameBase = InlineDentryBase + NrInlineDentry * 11;

  // Regular (block-based) dentry block layout, matching writer.
  private const int NrDentryInBlock = F2fsWriter.NrDentryInBlock; // 214
  private const int DentryBlockBitmapSize = F2fsWriter.DentryBlockBitmapSize; // 27
  private const int DentryBlockReserved = F2fsWriter.DentryBlockReserved; // 3
  private const int DentryBlockEntryBase = DentryBlockBitmapSize + DentryBlockReserved; // 30
  private const int DentryBlockNameBase = DentryBlockEntryBase + NrDentryInBlock * 11; // 30 + 2354 = 2384

  // SIT entry: vblocks(2) + valid_map(64) + mtime(8) = 74 bytes; 4096/74 = 55 entries/block.
  private const int SitEntriesPerBlock = BlockSize / 74; // 55
  private const int SitEntryBytes = 74;
  // NAT entry: version(1) + ino(4) + block_addr(4) = 9 bytes; 4095/9 = 455 entries/block.
  private const int NatEntriesPerBlock = 4095 / 9; // 455

  // Inode field offsets.
  private const int InodeInlineFlagOff = 3;
  private const int InodeSizeOff = 16;
  private const int InodeBlocksOff = 24;
  private const int InodeCurrentDepthOff = 72;
  private const int InodeIAddrOff = 360;

  /// <summary>
  /// Adds the named in-memory files to the root directory of <paramref name="image"/>
  /// using log-structured appends to the open current segments. Returns the mutated image.
  /// </summary>
  public static byte[] AddFiles(byte[] image, IReadOnlyList<(string Name, byte[] Data)> files) {
    if (files.Count == 0) return image;

    var disk = (byte[])image.Clone();
    var sb = ParseSuperblock(disk);
    var activeCp = ReadActiveCheckpoint(disk, sb);

    foreach (var (rawName, data) in files) {
      var name = rawName.Replace('\\', '/');
      if (name.Contains('/'))
        throw new NotSupportedException(
          "F2fs: in-place Add only supports root-level files. Subdirectory creation is genuinely out of scope.");

      AddOneFile(disk, sb, ref activeCp, name, data);
    }

    WriteCheckpoint(disk, sb, activeCp);
    return disk;
  }

  /// <summary>
  /// Removes the named entries from the root directory of <paramref name="image"/>:
  /// clears the dentry bitmap bits, invalidates on-disk NAT entries, clears the SIT
  /// valid_map bits for the inode + data blocks, and bumps the checkpoint. Returns the
  /// mutated image.
  /// </summary>
  public static byte[] RemoveFiles(byte[] image, IReadOnlyList<string> entryNames) {
    if (entryNames.Count == 0) return image;

    var disk = (byte[])image.Clone();
    var sb = ParseSuperblock(disk);
    var activeCp = ReadActiveCheckpoint(disk, sb);

    foreach (var rawName in entryNames) {
      var name = rawName.Replace('\\', '/');
      if (name.Contains('/'))
        throw new NotSupportedException(
          "F2fs: in-place Remove only supports root-level files. Nested removal is genuinely out of scope.");

      RemoveOneFile(disk, sb, ref activeCp, name);
    }

    WriteCheckpoint(disk, sb, activeCp);
    return disk;
  }

  // ────────────────────────────────────────────────────────────────────────
  // Internal model
  // ────────────────────────────────────────────────────────────────────────

  private sealed class Superblock {
    public int CpBlkAddr;
    public int SitBlkAddr;
    public int NatBlkAddr;
    public int SsaBlkAddr;
    public int MainBlkAddr;
    public int SegmentCountMain;
  }

  private sealed class CheckpointState {
    public int SlotIndex;           // 0 or 1 — which CP slot we'll write the updated state to.
    public int ActiveSlotIndex;     // the slot we read the active state from (= 1 - SlotIndex).
    public ulong CheckpointVersion; // new version we'll stamp.
    public ulong ValidBlockCount;
    public uint ValidNodeCount;
    public uint ValidInodeCount;
    public uint NextFreeNid;
    public int[] CurSegnos = new int[8];   // mirrors CurSegnos layout in writer.
    public int[] CurBlkoffs = new int[8];  // 0..2 data, 3..5 node.
    public ulong NowSecs;
  }

  // ────────────────────────────────────────────────────────────────────────
  // Superblock + checkpoint parsing
  // ────────────────────────────────────────────────────────────────────────

  private static Superblock ParseSuperblock(byte[] disk) {
    var sbOff = SuperOffset;
    var magic = BinaryPrimitives.ReadUInt32LittleEndian(disk.AsSpan(sbOff));
    if (magic != F2fsMagic)
      throw new InvalidDataException("F2fs: bad superblock magic.");

    return new Superblock {
      CpBlkAddr = (int)BinaryPrimitives.ReadUInt32LittleEndian(disk.AsSpan(sbOff + 76)),
      SitBlkAddr = (int)BinaryPrimitives.ReadUInt32LittleEndian(disk.AsSpan(sbOff + 80)),
      NatBlkAddr = (int)BinaryPrimitives.ReadUInt32LittleEndian(disk.AsSpan(sbOff + 84)),
      SsaBlkAddr = (int)BinaryPrimitives.ReadUInt32LittleEndian(disk.AsSpan(sbOff + 88)),
      MainBlkAddr = (int)BinaryPrimitives.ReadUInt32LittleEndian(disk.AsSpan(sbOff + 92)),
      SegmentCountMain = (int)BinaryPrimitives.ReadUInt32LittleEndian(disk.AsSpan(sbOff + 68)),
    };
  }

  // Picks the CP pack with the higher checkpoint_ver as the active source, and returns the
  // OTHER slot index as the write target with version = active + 1. This matches the
  // kernel's alternating-checkpoint design — the previous active stays as the rollback.
  private static CheckpointState ReadActiveCheckpoint(byte[] disk, Superblock sb) {
    var cp0Off = sb.CpBlkAddr * BlockSize;
    var cp1Off = (sb.CpBlkAddr + BlocksPerSeg) * BlockSize;
    var ver0 = BinaryPrimitives.ReadUInt64LittleEndian(disk.AsSpan(cp0Off));
    var ver1 = BinaryPrimitives.ReadUInt64LittleEndian(disk.AsSpan(cp1Off));

    var activeOff = ver0 >= ver1 ? cp0Off : cp1Off;
    var activeVer = Math.Max(ver0, ver1);
    var targetSlot = ver0 >= ver1 ? 1 : 0;

    var s = new CheckpointState {
      SlotIndex = targetSlot,
      ActiveSlotIndex = 1 - targetSlot,
      CheckpointVersion = activeVer + 1,
      ValidBlockCount = BinaryPrimitives.ReadUInt64LittleEndian(disk.AsSpan(activeOff + 16)),
      ValidNodeCount = BinaryPrimitives.ReadUInt32LittleEndian(disk.AsSpan(activeOff + 144)),
      ValidInodeCount = BinaryPrimitives.ReadUInt32LittleEndian(disk.AsSpan(activeOff + 148)),
      NextFreeNid = BinaryPrimitives.ReadUInt32LittleEndian(disk.AsSpan(activeOff + 152)),
      NowSecs = (ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
    };

    // CurSegnos layout in writer: indices 0..2 = data (HOT/WARM/COLD), 3..5 = node (HOT/WARM/COLD).
    // On disk: cur_node_segno[8] at +36, cur_node_blkoff[8] at +68 — node 0..2 = HOT/WARM/COLD.
    //          cur_data_segno[8] at +84, cur_data_blkoff[8] at +116 — data 0..2 = HOT/WARM/COLD.
    for (var i = 0; i < 3; ++i) {
      s.CurSegnos[i] = (int)BinaryPrimitives.ReadUInt32LittleEndian(disk.AsSpan(activeOff + 84 + i * 4));
      s.CurBlkoffs[i] = BinaryPrimitives.ReadUInt16LittleEndian(disk.AsSpan(activeOff + 116 + i * 2));
      s.CurSegnos[3 + i] = (int)BinaryPrimitives.ReadUInt32LittleEndian(disk.AsSpan(activeOff + 36 + i * 4));
      s.CurBlkoffs[3 + i] = BinaryPrimitives.ReadUInt16LittleEndian(disk.AsSpan(activeOff + 68 + i * 2));
    }

    return s;
  }

  // ────────────────────────────────────────────────────────────────────────
  // Add: append data + node blocks to cursegs, update NAT/SIT, insert dentry.
  // ────────────────────────────────────────────────────────────────────────

  private static void AddOneFile(byte[] disk, Superblock sb, ref CheckpointState cp,
    string name, byte[] data) {

    // Resolve current segments (writer's CurSegnos order: HOT_DATA, WARM_DATA, COLD_DATA,
    // HOT_NODE, WARM_NODE, COLD_NODE → use WARM_DATA (idx 1) for file data and
    // WARM_NODE (idx 4) for the file inode, matching the writer's main-area placement).
    var warmDataIdx = F2fsWriter.CursegWarmData;     // 1
    var warmNodeIdx = F2fsWriter.CursegWarmNode;     // 4

    var blocksNeeded = data.Length == 0 ? 0 : (data.Length + BlockSize - 1) / BlockSize;
    if (blocksNeeded > AddrsPerInode)
      throw new NotSupportedException(
        $"F2fs: '{name}' cannot be added in place: files over {AddrsPerInode * BlockSize:N0} bytes need nodes besides their inode.");

    // ── Allocate data blocks from the WARM_DATA curseg, advancing to a fresh segment ──
    // if the open one would overflow. The kernel does this exact thing in allocate_segment_by_default.
    var dataBlocks = new List<int>(blocksNeeded);
    for (var i = 0; i < blocksNeeded; ++i) {
      EnsureCursegHasRoom(disk, sb, cp, warmDataIdx, F2fsWriter.CursegWarmData);
      var blk = sb.MainBlkAddr + cp.CurSegnos[warmDataIdx] * BlocksPerSeg + cp.CurBlkoffs[warmDataIdx];
      Array.Clear(disk, blk * BlockSize, BlockSize);
      var len = Math.Min(BlockSize, data.Length - i * BlockSize);
      Buffer.BlockCopy(data, i * BlockSize, disk, blk * BlockSize, len);
      dataBlocks.Add(blk);

      // SIT: mark valid in the curseg's on-disk valid_map + bump vblocks.
      SitMarkBlockValid(disk, sb, cp.CurSegnos[warmDataIdx], cp.CurBlkoffs[warmDataIdx]);
      cp.CurBlkoffs[warmDataIdx] += 1;
    }

    // ── Allocate the inode block from the WARM_NODE curseg. ──────────────
    EnsureCursegHasRoom(disk, sb, cp, warmNodeIdx, F2fsWriter.CursegWarmNode);
    var inodeBlock = sb.MainBlkAddr + cp.CurSegnos[warmNodeIdx] * BlocksPerSeg + cp.CurBlkoffs[warmNodeIdx];
    var newNid = cp.NextFreeNid;

    // Write the inode block.
    WriteRegularFileInode(disk, inodeBlock * BlockSize, newNid, name, data.Length, dataBlocks, parentNid: RootIno);
    SitMarkBlockValid(disk, sb, cp.CurSegnos[warmNodeIdx], cp.CurBlkoffs[warmNodeIdx]);
    cp.CurBlkoffs[warmNodeIdx] += 1;

    // ── On-disk NAT entry for the new nid. ───────────────────────────────
    WriteNatEntry(disk, sb.NatBlkAddr, newNid, ino: newNid, blockAddr: (uint)inodeBlock);

    // ── SSA entries for the inode + data blocks. ─────────────────────────
    WriteSsaEntry(disk, sb, inodeBlock, newNid, ofsInNode: 0, isNode: true);
    for (var i = 0; i < dataBlocks.Count; ++i)
      WriteSsaEntry(disk, sb, dataBlocks[i], newNid, ofsInNode: (ushort)i, isNode: false);

    // ── Insert root dentry (inline or, after conversion, a regular dentry block). ──
    InsertRootDentry(disk, sb, cp, newNid, name, FtRegFile);

    // ── Advance cursors + counts. ────────────────────────────────────────
    cp.NextFreeNid = newNid + 1;
    cp.ValidNodeCount += 1;
    cp.ValidInodeCount += 1;
    cp.ValidBlockCount += (ulong)(1 + blocksNeeded);
  }

  // ────────────────────────────────────────────────────────────────────────
  // Remove: clear dentry, invalidate NAT, clear SIT bits, decrement counts.
  // ────────────────────────────────────────────────────────────────────────

  private static void RemoveOneFile(byte[] disk, Superblock sb, ref CheckpointState cp, string name) {
    // 1) Find dentry in root's dentry storage (inline or regular block-based) + capture nid.
    var rootInodeBlock = LookupNat(disk, sb, RootIno);
    if (rootInodeBlock <= 0)
      throw new InvalidDataException("F2fs: root NAT entry missing.");

    var rootInodeOff = rootInodeBlock * BlockSize;
    if (!FindRootDentry(disk, rootInodeOff, name, out var nid, out var loc))
      return; // not present → nothing to do (idempotent).

    // 2) Look up the inode block via NAT.
    var inodeBlock = LookupNat(disk, sb, nid);
    if (inodeBlock <= 0) {
      // Stale dentry pointing at unmapped nid — still clear the bitmap and move on.
      ClearRootDentry(disk, loc);
      return;
    }

    // 3) Collect data block addresses from i_addr[].
    var iAddrOff = inodeBlock * BlockSize + InodeIAddrOff;
    var dataBlocks = new List<int>();
    for (var i = 0; i < AddrsPerInode; ++i) {
      var addr = (int)BinaryPrimitives.ReadUInt32LittleEndian(disk.AsSpan(iAddrOff + i * 4));
      if (addr > 0) dataBlocks.Add(addr);
    }

    // A larger file goes on in nodes: i_nid[0..1] list blocks, i_nid[2..3] such nodes, i_nid[4] lists of them.
    var nodes = new List<(uint Nid, int Block)>();
    for (var slot = 0; slot < 5; ++slot)
      CollectNode(disk, sb, BinaryPrimitives.ReadUInt32LittleEndian(disk.AsSpan(inodeBlock * BlockSize + F2fsWriter.INidOffset + slot * 4)),
        slot < 2 ? 1 : slot < 4 ? 2 : 3, nodes, dataBlocks);

    // 4) Clear dentry bitmap bits + entry bytes.
    ClearRootDentry(disk, loc);

    // 5) Invalidate on-disk NAT entry for the nid (block_addr=0, ino=0 — recycles the nid).
    WriteNatEntry(disk, sb.NatBlkAddr, nid, ino: 0, blockAddr: 0);
    foreach (var node in nodes) {
      WriteNatEntry(disk, sb.NatBlkAddr, node.Nid, ino: 0, blockAddr: 0);
      ClearOneBlockInSit(disk, sb, node.Block);
      Array.Clear(disk, node.Block * BlockSize, BlockSize);
    }

    // 6) Clear SIT valid_map bits + decrement vblocks for the inode block + data blocks.
    ClearOneBlockInSit(disk, sb, inodeBlock);
    foreach (var blk in dataBlocks)
      ClearOneBlockInSit(disk, sb, blk);

    // Zero the inode block + data blocks so the bytes are physically gone (wipe).
    Array.Clear(disk, inodeBlock * BlockSize, BlockSize);
    foreach (var blk in dataBlocks)
      Array.Clear(disk, blk * BlockSize, BlockSize);

    // 7) Update counts.
    var freedNodes = (uint)(1 + nodes.Count);
    cp.ValidNodeCount = cp.ValidNodeCount > freedNodes ? cp.ValidNodeCount - freedNodes : 0;
    cp.ValidInodeCount = cp.ValidInodeCount > 0 ? cp.ValidInodeCount - 1 : 0;
    var freed = (ulong)(1 + nodes.Count + dataBlocks.Count);
    cp.ValidBlockCount = cp.ValidBlockCount > freed ? cp.ValidBlockCount - freed : 0;
  }

  /// <summary>Notes a node and everything below it; at the lowest level that is content.</summary>
  private static void CollectNode(byte[] disk, Superblock sb, uint nid, int levels, List<(uint Nid, int Block)> nodes, List<int> dataBlocks) {
    if (nid == 0) return;
    var block = LookupNat(disk, sb, nid);
    if (block <= 0) return;
    nodes.Add((nid, block));
    for (var i = 0; i < F2fsWriter.NidsPerBlock; ++i) {
      var value = BinaryPrimitives.ReadUInt32LittleEndian(disk.AsSpan(block * BlockSize + i * 4));
      if (value == 0) continue;
      if (levels > 1) CollectNode(disk, sb, value, levels - 1, nodes, dataBlocks);
      else dataBlocks.Add((int)value);
    }
  }

  // ────────────────────────────────────────────────────────────────────────
  // Curseg management
  // ────────────────────────────────────────────────────────────────────────

  // Ensures the current segment for cursegIdx has at least 1 free block. When the open
  // segment is full, picks a free main-area segment, types it correctly in the SIT, and
  // makes it the new current segment with blkoff=0. This mirrors the kernel's
  // allocate_segment_by_default policy: when CURSEG_* is exhausted, allocate a fresh one.
  private static void EnsureCursegHasRoom(byte[] disk, Superblock sb, CheckpointState cp,
    int cursegIdx, int cursegType) {
    if (cp.CurBlkoffs[cursegIdx] < BlocksPerSeg)
      return;

    // Find a free segment in the main area: vblocks==0 and not already a curseg.
    var inUse = new HashSet<int>();
    for (var i = 0; i < cp.CurSegnos.Length; ++i)
      inUse.Add(cp.CurSegnos[i]);

    var freeSeg = -1;
    for (var s = 0; s < sb.SegmentCountMain; ++s) {
      if (inUse.Contains(s)) continue;
      var (_, vblocks, _) = ReadSitOnDisk(disk, sb, s);
      if (vblocks == 0) { freeSeg = s; break; }
    }
    if (freeSeg < 0)
      throw new NotSupportedException(
        $"F2fs: main-area segment count exhausted — no free segment available to promote to curseg "
        + $"type {cursegType}. Growing the image is genuinely out of scope (would require resizing "
        + $"the SB, NAT, SIT and SSA areas).");

    // Type the new curseg correctly: store type in the high bits of vblocks.
    var (sitOff, _, _) = ReadSitOnDisk(disk, sb, freeSeg);
    WriteSitOnDiskVblocks(disk, sitOff, cursegType, vblocks: 0,
      mtime: (ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds());

    cp.CurSegnos[cursegIdx] = freeSeg;
    cp.CurBlkoffs[cursegIdx] = 0;
  }

  // ────────────────────────────────────────────────────────────────────────
  // Root dentry helpers — supports inline AND regular (block-based) layouts.
  // ────────────────────────────────────────────────────────────────────────

  private readonly record struct DentryLocation(
    bool IsInline,
    int BitmapAbsOff,
    int EntryAbsOff,
    int NameAbsOff,
    int Slot,
    int SlotsConsumed,
    int SlotLenBase);

  private static bool FindRootDentry(byte[] disk, int rootInodeOff, string name,
    out uint nid, out DentryLocation loc) {
    var inlineFlag = disk[rootInodeOff + InodeInlineFlagOff];
    if ((inlineFlag & F2fsInlineDentry) != 0)
      return FindInlineDentry(disk, rootInodeOff, name, out nid, out loc);

    // Non-inline: walk regular dentry blocks in i_addr[].
    return FindBlockDentry(disk, rootInodeOff, name, out nid, out loc);
  }

  private static void ClearRootDentry(byte[] disk, DentryLocation loc) {
    for (var k = 0; k < loc.SlotsConsumed; ++k) {
      var b = loc.Slot + k;
      disk[loc.BitmapAbsOff + b / 8] &= (byte)~(1 << (b % 8));
    }
    Array.Clear(disk, loc.EntryAbsOff + loc.Slot * 11, 11);
    Array.Clear(disk, loc.NameAbsOff + loc.Slot * SlotLen, loc.SlotsConsumed * SlotLen);
  }

  private static bool FindInlineDentry(byte[] disk, int inodeOff, string name,
    out uint nid, out DentryLocation loc) {
    nid = 0;
    var bitmapOff = inodeOff + InlineDentryStart;
    var dentryOff = inodeOff + InlineDentryBase;
    var nameOff = inodeOff + InlineNameBase;
    loc = default;

    for (var i = 0; i < NrInlineDentry;) {
      var bit = (disk[bitmapOff + i / 8] >> (i % 8)) & 1;
      if (bit == 0) { ++i; continue; }

      var entryOff = dentryOff + i * 11;
      var ino = BinaryPrimitives.ReadUInt32LittleEndian(disk.AsSpan(entryOff + 4));
      var nameLen = BinaryPrimitives.ReadUInt16LittleEndian(disk.AsSpan(entryOff + 8));
      var slots = nameLen <= 0 ? 1 : (nameLen + SlotLen - 1) / SlotLen;

      if (ino != 0 && nameLen > 0 && nameLen <= 255) {
        var fnOff = nameOff + i * SlotLen;
        var thisName = Encoding.UTF8.GetString(disk, fnOff, Math.Min((int)nameLen, NrInlineDentry * SlotLen - i * SlotLen));
        if (thisName == name) {
          nid = ino;
          loc = new DentryLocation(IsInline: true,
            BitmapAbsOff: bitmapOff, EntryAbsOff: dentryOff, NameAbsOff: nameOff,
            Slot: i, SlotsConsumed: slots, SlotLenBase: SlotLen);
          return true;
        }
      }
      i += slots;
    }
    return false;
  }

  // Walk every populated i_addr[pgofs] dentry block until the name is found.
  private static bool FindBlockDentry(byte[] disk, int inodeOff, string name,
    out uint nid, out DentryLocation loc) {
    nid = 0;
    loc = default;
    for (var pgofs = 0; pgofs < AddrsPerInode; ++pgofs) {
      var addrOff = inodeOff + InodeIAddrOff + pgofs * 4;
      var dataBlock = (int)BinaryPrimitives.ReadUInt32LittleEndian(disk.AsSpan(addrOff));
      if (dataBlock == 0) continue;
      var blockOff = dataBlock * BlockSize;
      var bitmapOff = blockOff;
      var entryOff = blockOff + DentryBlockEntryBase;
      var nameOff = blockOff + DentryBlockNameBase;

      for (var i = 0; i < NrDentryInBlock;) {
        var bit = (disk[bitmapOff + i / 8] >> (i % 8)) & 1;
        if (bit == 0) { ++i; continue; }

        var thisEntryOff = entryOff + i * 11;
        var ino = BinaryPrimitives.ReadUInt32LittleEndian(disk.AsSpan(thisEntryOff + 4));
        var nameLen = BinaryPrimitives.ReadUInt16LittleEndian(disk.AsSpan(thisEntryOff + 8));
        var slots = nameLen <= 0 ? 1 : (nameLen + SlotLen - 1) / SlotLen;

        if (ino != 0 && nameLen > 0 && nameLen <= 255) {
          var fnOff = nameOff + i * SlotLen;
          var maxNameSpan = NrDentryInBlock * SlotLen - i * SlotLen;
          var thisName = Encoding.UTF8.GetString(disk, fnOff, Math.Min((int)nameLen, maxNameSpan));
          if (thisName == name) {
            nid = ino;
            loc = new DentryLocation(IsInline: false,
              BitmapAbsOff: bitmapOff, EntryAbsOff: entryOff, NameAbsOff: nameOff,
              Slot: i, SlotsConsumed: slots, SlotLenBase: SlotLen);
            return true;
          }
        }
        i += slots;
      }
    }
    return false;
  }

  // Inserts a single child dentry into the root directory. Uses inline storage when the
  // root still carries F2FS_INLINE_DENTRY; on inline-region overflow, performs an
  // in-place conversion to a regular dentry block (allocates one HOT_DATA block, migrates
  // every existing inline dentry into it, clears the inline flag and points i_addr[0] at
  // the new block), and then writes the new dentry into that block.
  private static void InsertRootDentry(byte[] disk, Superblock sb, CheckpointState cp,
    uint childNid, string name, byte fileType) {
    var rootInodeBlock = LookupNat(disk, sb, RootIno);
    if (rootInodeBlock <= 0)
      throw new InvalidDataException("F2fs: root NAT entry missing.");

    var rootInodeOff = rootInodeBlock * BlockSize;
    var inlineFlag = disk[rootInodeOff + InodeInlineFlagOff];

    if ((inlineFlag & F2fsInlineDentry) != 0) {
      if (TryInsertInline(disk, rootInodeOff, childNid, name, fileType))
        return;
      // Inline region full → convert to regular dentry block and fall through.
      ConvertRootToRegularDentry(disk, sb, cp, rootInodeBlock);
    }

    // Non-inline: write into a regular dentry block (allocating one if needed).
    InsertIntoBlockDentry(disk, sb, cp, rootInodeBlock, childNid, name, fileType);
  }

  private static bool TryInsertInline(byte[] disk, int inodeOff,
    uint childNid, string name, byte fileType) {
    var bitmapOff = inodeOff + InlineDentryStart;
    var dentryOff = inodeOff + InlineDentryBase;
    var nameOff = inodeOff + InlineNameBase;

    var nameBytes = Encoding.UTF8.GetBytes(name);
    var nameLen = Math.Min(nameBytes.Length, 255);
    var slotsNeeded = Math.Max(1, (nameLen + SlotLen - 1) / SlotLen);

    var free = FindFreeRun(disk, bitmapOff, NrInlineDentry, slotsNeeded);
    if (free < 0) return false;

    WriteDentryAtSlot(disk, bitmapOff, dentryOff, nameOff,
      free, slotsNeeded, childNid, nameBytes, nameLen, fileType);
    return true;
  }

  // Convert the root inode from inline-dentry to a regular block-based dentry directory.
  // Allocates one fresh HOT_DATA block, copies every inline dentry (including "." and "..")
  // into it using the regular dentry-block layout, clears the inline-dentry flag on the
  // inode, writes the new block address into i_addr[0] (pgofs 0), bumps i_size to one
  // block and i_blocks to 2, and refreshes SIT/SSA for the new block.
  private static void ConvertRootToRegularDentry(byte[] disk, Superblock sb, CheckpointState cp,
    int rootInodeBlock) {
    var hotDataIdx = F2fsWriter.CursegHotData; // 0
    EnsureCursegHasRoom(disk, sb, cp, hotDataIdx, F2fsWriter.CursegHotData);

    var newBlock = sb.MainBlkAddr + cp.CurSegnos[hotDataIdx] * BlocksPerSeg + cp.CurBlkoffs[hotDataIdx];
    var newBlockOff = newBlock * BlockSize;
    Array.Clear(disk, newBlockOff, BlockSize);

    var rootInodeOff = rootInodeBlock * BlockSize;
    var bitmapOff = rootInodeOff + InlineDentryStart;
    var dentryOff = rootInodeOff + InlineDentryBase;
    var nameOff = rootInodeOff + InlineNameBase;

    var dstBitmapOff = newBlockOff;
    var dstEntryOff = newBlockOff + DentryBlockEntryBase;
    var dstNameOff = newBlockOff + DentryBlockNameBase;

    // Migrate every populated inline dentry — preserving the original logical order so
    // "." / ".." (which the writer placed at slots 0/1) stay at slots 0/1 in the new block.
    var dstSlot = 0;
    for (var i = 0; i < NrInlineDentry;) {
      var bit = (disk[bitmapOff + i / 8] >> (i % 8)) & 1;
      if (bit == 0) { ++i; continue; }

      var entryOff = dentryOff + i * 11;
      var nameLen = BinaryPrimitives.ReadUInt16LittleEndian(disk.AsSpan(entryOff + 8));
      var slots = nameLen <= 0 ? 1 : (nameLen + SlotLen - 1) / SlotLen;

      if (nameLen <= 0 || nameLen > 255) { i += slots; continue; }

      if (dstSlot + slots > NrDentryInBlock)
        throw new InvalidOperationException(
          "F2fs: regular dentry block cannot hold the migrated inline dentries (capacity 214 slots).");

      // Copy the 11-byte dir entry.
      Buffer.BlockCopy(disk, entryOff, disk, dstEntryOff + dstSlot * 11, 11);
      // Copy the filename slot range.
      Buffer.BlockCopy(disk, nameOff + i * SlotLen,
        disk, dstNameOff + dstSlot * SlotLen, slots * SlotLen);
      // Mark bitmap bits.
      for (var k = 0; k < slots; ++k) {
        var b = dstSlot + k;
        disk[dstBitmapOff + b / 8] |= (byte)(1 << (b % 8));
      }
      dstSlot += slots;
      i += slots;
    }

    // Clear inline-dentry storage in the root inode (bitmap + entries + names + reserved).
    Array.Clear(disk, bitmapOff, InlineBitmapSize + InlineDentryReserved
      + NrInlineDentry * 11 + NrInlineDentry * SlotLen);

    // Flip the inline flag bits: drop INLINE_DENTRY, keep DATA_EXIST (kernel invariant).
    var newFlag = (byte)((disk[rootInodeOff + InodeInlineFlagOff] & ~F2fsInlineDentry) | F2fsDataExist);
    disk[rootInodeOff + InodeInlineFlagOff] = newFlag;

    // i_addr[0] (pgofs 0) → new dentry block address. Earlier writer convention stored
    // the inline-reserved sentinel in i_addr[0] as zero; reuse that slot.
    BinaryPrimitives.WriteUInt32LittleEndian(disk.AsSpan(rootInodeOff + InodeIAddrOff),
      (uint)newBlock);

    // i_size = one block; i_blocks = 2 (inode + one data block).
    BinaryPrimitives.WriteUInt64LittleEndian(disk.AsSpan(rootInodeOff + InodeSizeOff), (ulong)BlockSize);
    BinaryPrimitives.WriteUInt64LittleEndian(disk.AsSpan(rootInodeOff + InodeBlocksOff), 2UL);

    // Update SIT for the new block + SSA so fsck cross-checks pass.
    SitMarkBlockValid(disk, sb, cp.CurSegnos[hotDataIdx], cp.CurBlkoffs[hotDataIdx]);
    WriteSsaEntry(disk, sb, newBlock, RootIno, ofsInNode: 0, isNode: false);
    cp.CurBlkoffs[hotDataIdx] += 1;
    cp.ValidBlockCount += 1; // the new dentry block.
  }

  // Inserts a dentry into a non-inline directory. The hash of a name leads to one bucket of
  // blocks on every level, and a lookup searches nothing else, so the dentry goes into the first
  // of those blocks with room; a block that is not there yet is allocated from HOT_DATA.
  private static void InsertIntoBlockDentry(byte[] disk, Superblock sb, CheckpointState cp,
    int rootInodeBlock, uint childNid, string name, byte fileType) {
    var rootInodeOff = rootInodeBlock * BlockSize;
    var nameBytes = Encoding.UTF8.GetBytes(name);
    var nameLen = Math.Min(nameBytes.Length, 255);
    var slotsNeeded = Math.Max(1, (nameLen + SlotLen - 1) / SlotLen);

    var hash = F2fsWriter.F2fsNameHash(nameBytes.AsSpan(0, nameLen));
    int pgofsFree;
    for (var level = 0; ; ++level) {
      var first = F2fsWriter.DirBlockIndex(level, (int)(hash % (uint)F2fsWriter.DirBuckets(level)));
      var blocks = F2fsWriter.BucketBlocks(level);
      if (first + blocks > AddrsPerInode)
        throw new NotSupportedException(
          "F2fs: the root directory needs more than the 923 blocks its inode can name, which cannot be done in place.");
      pgofsFree = -1;
      for (var pgofs = first; pgofs < first + blocks; ++pgofs) {
        var dataBlock = (int)BinaryPrimitives.ReadUInt32LittleEndian(disk.AsSpan(rootInodeOff + InodeIAddrOff + pgofs * 4));
        if (dataBlock == 0) {
          if (pgofsFree < 0) pgofsFree = pgofs;
          continue;
        }
        var blockOff = dataBlock * BlockSize;
        var free = FindFreeRun(disk, blockOff, NrDentryInBlock, slotsNeeded);
        if (free < 0) continue;
        WriteDentryAtSlot(disk, blockOff, blockOff + DentryBlockEntryBase, blockOff + DentryBlockNameBase, free, slotsNeeded,
          childNid, nameBytes, nameLen, fileType);
        return;
      }
      if (pgofsFree >= 0) break;
    }

    // No room in the blocks there are: allocate a HOT_DATA block and point i_addr[pgofs] at it.
    var hotDataIdx = F2fsWriter.CursegHotData;
    EnsureCursegHasRoom(disk, sb, cp, hotDataIdx, F2fsWriter.CursegHotData);

    var newBlock = sb.MainBlkAddr + cp.CurSegnos[hotDataIdx] * BlocksPerSeg + cp.CurBlkoffs[hotDataIdx];
    var newBlockOff = newBlock * BlockSize;
    Array.Clear(disk, newBlockOff, BlockSize);
    BinaryPrimitives.WriteUInt32LittleEndian(
      disk.AsSpan(rootInodeOff + InodeIAddrOff + pgofsFree * 4), (uint)newBlock);

    // Write the dentry into slot 0 of the new block.
    var bitmap = newBlockOff;
    var entry = newBlockOff + DentryBlockEntryBase;
    var nm = newBlockOff + DentryBlockNameBase;
    WriteDentryAtSlot(disk, bitmap, entry, nm, slot: 0, slotsConsumed: slotsNeeded,
      childNid, nameBytes, nameLen, fileType);

    // SIT + SSA + counts.
    SitMarkBlockValid(disk, sb, cp.CurSegnos[hotDataIdx], cp.CurBlkoffs[hotDataIdx]);
    WriteSsaEntry(disk, sb, newBlock, RootIno, ofsInNode: (ushort)pgofsFree, isNode: false);
    cp.CurBlkoffs[hotDataIdx] += 1;
    cp.ValidBlockCount += 1;

    // Bump i_size + i_blocks.
    var sizeOff = rootInodeOff + InodeSizeOff;
    var newSize = (ulong)((long)(pgofsFree + 1) * BlockSize);
    var curSize = BinaryPrimitives.ReadUInt64LittleEndian(disk.AsSpan(sizeOff));
    if (newSize > curSize)
      BinaryPrimitives.WriteUInt64LittleEndian(disk.AsSpan(sizeOff), newSize);
    var depthOff = rootInodeOff + InodeCurrentDepthOff;
    BinaryPrimitives.WriteUInt32LittleEndian(disk.AsSpan(depthOff), Math.Max(
      BinaryPrimitives.ReadUInt32LittleEndian(disk.AsSpan(depthOff)), (uint)F2fsWriter.DirCurrentDepth(pgofsFree + 1)));

    var blocksOff = rootInodeOff + InodeBlocksOff;
    var curBlocks = BinaryPrimitives.ReadUInt64LittleEndian(disk.AsSpan(blocksOff));
    BinaryPrimitives.WriteUInt64LittleEndian(disk.AsSpan(blocksOff), curBlocks + 1);

  }

  // Finds a run of `slotsNeeded` consecutive cleared bits in the dentry bitmap.
  private static int FindFreeRun(byte[] disk, int bitmapAbsOff, int nrSlots, int slotsNeeded) {
    for (var i = 0; i <= nrSlots - slotsNeeded; ++i) {
      var ok = true;
      for (var k = 0; k < slotsNeeded; ++k) {
        var b = i + k;
        if (((disk[bitmapAbsOff + b / 8] >> (b % 8)) & 1) != 0) { ok = false; break; }
      }
      if (ok) return i;
    }
    return -1;
  }

  private static void WriteDentryAtSlot(byte[] disk, int bitmapAbsOff, int entryAbsOff,
    int nameAbsOff, int slot, int slotsConsumed, uint childNid, byte[] nameBytes,
    int nameLen, byte fileType) {
    // Mark bitmap bits.
    for (var k = 0; k < slotsConsumed; ++k) {
      var b = slot + k;
      disk[bitmapAbsOff + b / 8] |= (byte)(1 << (b % 8));
    }

    // Write the f2fs_dir_entry.
    var entryOff = entryAbsOff + slot * 11;
    var hash = F2fsWriter.F2fsNameHash(nameBytes.AsSpan(0, nameLen));
    BinaryPrimitives.WriteUInt32LittleEndian(disk.AsSpan(entryOff), hash);
    BinaryPrimitives.WriteUInt32LittleEndian(disk.AsSpan(entryOff + 4), childNid);
    BinaryPrimitives.WriteUInt16LittleEndian(disk.AsSpan(entryOff + 8), (ushort)nameLen);
    disk[entryOff + 10] = fileType;

    // Write the filename across consecutive slots.
    nameBytes.AsSpan(0, nameLen).CopyTo(disk.AsSpan(nameAbsOff + slot * SlotLen));
  }

  // ────────────────────────────────────────────────────────────────────────
  // NAT helpers
  // ────────────────────────────────────────────────────────────────────────

  private static int LookupNat(byte[] disk, Superblock sb, uint nid) {
    var natBlock = (int)(nid / NatEntriesPerBlock);
    var natIdx = (int)(nid % NatEntriesPerBlock);
    var off = (sb.NatBlkAddr + natBlock) * BlockSize + natIdx * 9;
    if (off + 9 > disk.Length) return -1;
    return (int)BinaryPrimitives.ReadUInt32LittleEndian(disk.AsSpan(off + 5));
  }

  private static void WriteNatEntry(byte[] disk, int natBlkAddr, uint nid, uint ino, uint blockAddr) {
    var natBlock = (int)(nid / NatEntriesPerBlock);
    var natIdx = (int)(nid % NatEntriesPerBlock);
    var off = (natBlkAddr + natBlock) * BlockSize + natIdx * 9;
    disk[off] = 1; // version
    BinaryPrimitives.WriteUInt32LittleEndian(disk.AsSpan(off + 1), ino);
    BinaryPrimitives.WriteUInt32LittleEndian(disk.AsSpan(off + 5), blockAddr);
  }

  // ────────────────────────────────────────────────────────────────────────
  // SIT helpers
  // ────────────────────────────────────────────────────────────────────────

  private static (int Off, ushort Vblocks, int Type) ReadSitOnDisk(byte[] disk, Superblock sb, int segno) {
    var sitBlock = segno / SitEntriesPerBlock;
    var sitIdx = segno % SitEntriesPerBlock;
    var off = (sb.SitBlkAddr + sitBlock) * BlockSize + sitIdx * SitEntryBytes;
    var vblocksField = BinaryPrimitives.ReadUInt16LittleEndian(disk.AsSpan(off));
    var vblocks = (ushort)(vblocksField & 0x3FF);
    var type = vblocksField >> 10;
    return (off, vblocks, type);
  }

  private static void WriteSitOnDiskVblocks(byte[] disk, int sitOff, int type, ushort vblocks, ulong mtime) {
    BinaryPrimitives.WriteUInt16LittleEndian(disk.AsSpan(sitOff), (ushort)((type << 10) | (vblocks & 0x3FF)));
    BinaryPrimitives.WriteUInt64LittleEndian(disk.AsSpan(sitOff + 66), mtime);
  }

  private static void SitMarkBlockValid(byte[] disk, Superblock sb, int segno, int blkInSeg) {
    var (off, vblocks, type) = ReadSitOnDisk(disk, sb, segno);
    var mapByte = off + 2 + blkInSeg / 8;
    var mask = (byte)(1 << (7 - blkInSeg % 8)); // MSB-first per F2FS f2fs_set_bit.
    if ((disk[mapByte] & mask) == 0) {
      disk[mapByte] |= mask;
      vblocks = (ushort)(vblocks + 1);
    }
    WriteSitOnDiskVblocks(disk, off, type, vblocks, mtime: (ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds());
  }

  private static void ClearOneBlockInSit(byte[] disk, Superblock sb, int absoluteBlock) {
    var rel = absoluteBlock - sb.MainBlkAddr;
    if (rel < 0) return;
    var segno = rel / BlocksPerSeg;
    var blkInSeg = rel % BlocksPerSeg;
    if (segno >= sb.SegmentCountMain) return;

    var (off, vblocks, type) = ReadSitOnDisk(disk, sb, segno);
    var mapByte = off + 2 + blkInSeg / 8;
    var mask = (byte)(1 << (7 - blkInSeg % 8));
    if ((disk[mapByte] & mask) != 0) {
      disk[mapByte] &= (byte)~mask;
      vblocks = vblocks > 0 ? (ushort)(vblocks - 1) : (ushort)0;
    }
    WriteSitOnDiskVblocks(disk, off, type, vblocks, mtime: (ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds());
  }

  // ────────────────────────────────────────────────────────────────────────
  // SSA helpers
  // ────────────────────────────────────────────────────────────────────────

  private static void WriteSsaEntry(byte[] disk, Superblock sb, int absoluteBlock, uint nid, ushort ofsInNode, bool isNode) {
    var rel = absoluteBlock - sb.MainBlkAddr;
    if (rel < 0) return;
    var segno = rel / BlocksPerSeg;
    var blkInSeg = rel % BlocksPerSeg;
    if (segno >= sb.SegmentCountMain) return;

    var ssaBlockOff = (sb.SsaBlkAddr + segno) * BlockSize;
    var entryOff = ssaBlockOff + blkInSeg * 7;
    BinaryPrimitives.WriteUInt32LittleEndian(disk.AsSpan(entryOff), nid);
    disk[entryOff + 4] = 1; // version
    BinaryPrimitives.WriteUInt16LittleEndian(disk.AsSpan(entryOff + 5), ofsInNode);

    // Footer at end of SSA block: entry_type(1) at offset SUM_ENTRIES_SIZE + SUM_JOURNAL_SIZE.
    const int footerTypeOff = 7 * 512 + 507; // 4091
    disk[ssaBlockOff + footerTypeOff] = (byte)(isNode ? 1 : 0);
  }

  // ────────────────────────────────────────────────────────────────────────
  // Inode block writer (regular file). Mirrors F2fsWriter.WriteRegularFileInode.
  // ────────────────────────────────────────────────────────────────────────

  private static void WriteRegularFileInode(byte[] disk, int off, uint ino, string name,
    int size, IReadOnlyList<int> dataBlocks, uint parentNid) {

    Array.Clear(disk, off, BlockSize);
    var s = disk.AsSpan(off, BlockSize);

    BinaryPrimitives.WriteUInt16LittleEndian(s[0..], 0x81A4); // i_mode: S_IFREG | 0644
    BinaryPrimitives.WriteUInt32LittleEndian(s[12..], 1);     // i_links
    BinaryPrimitives.WriteUInt64LittleEndian(s[16..], (ulong)size);
    BinaryPrimitives.WriteUInt64LittleEndian(s[24..], (ulong)(1 + dataBlocks.Count));
    var now = (ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    BinaryPrimitives.WriteUInt64LittleEndian(s[32..], now);
    BinaryPrimitives.WriteUInt64LittleEndian(s[40..], now);
    BinaryPrimitives.WriteUInt64LittleEndian(s[48..], now);
    BinaryPrimitives.WriteUInt32LittleEndian(s[84..], parentNid);

    var nameBytes = Encoding.UTF8.GetBytes(name);
    var namelen = Math.Min(nameBytes.Length, 255);
    BinaryPrimitives.WriteUInt32LittleEndian(s[88..], (uint)namelen);
    nameBytes.AsSpan(0, namelen).CopyTo(s[92..]);

    const int iAddrOff = 360;
    for (var i = 0; i < dataBlocks.Count; ++i)
      BinaryPrimitives.WriteUInt32LittleEndian(s[(iAddrOff + i * 4)..], (uint)dataBlocks[i]);

    // Node footer at block end (24 bytes).
    var footerOff = BlockSize - 24;
    BinaryPrimitives.WriteUInt32LittleEndian(s[footerOff..], ino);
    BinaryPrimitives.WriteUInt32LittleEndian(s[(footerOff + 4)..], ino);
    BinaryPrimitives.WriteUInt64LittleEndian(s[(footerOff + 12)..], 1UL);
  }

  // ────────────────────────────────────────────────────────────────────────
  // Checkpoint writer: the whole pack, from the tables just written.
  // ────────────────────────────────────────────────────────────────────────

  private static void WriteCheckpoint(byte[] disk, Superblock sb, CheckpointState cp) {
    var pack = (sb.CpBlkAddr + cp.SlotIndex * BlocksPerSeg) * BlockSize;
    var checkpoint = disk.AsSpan((sb.CpBlkAddr + cp.ActiveSlotIndex * BlocksPerSeg) * BlockSize, BlockSize).ToArray();
    Array.Clear(disk, pack, NormalPackBlocks * BlockSize);

    // The open segments: 0..2 hold data, 3..5 nodes (hot, warm, cold).
    var compact = cp.CurBlkoffs[0] + cp.CurBlkoffs[1] + cp.CurBlkoffs[2] <= CompactSummaryCapacity;
    var blocks = compact ? CompactPackBlocks : NormalPackBlocks;
    if (compact) {
      var at = pack + BlockSize + 2 * F2fsWriter.SumJournalSize;
      for (var i = 0; i < 3; ++i) {
        Summaries(i).CopyTo(disk.AsSpan(at));
        at += Summaries(i).Length;
      }
    } else
      for (var i = 0; i < 3; ++i) Summaries(i).CopyTo(disk.AsSpan(pack + (1 + i) * BlockSize));
    for (var i = 0; i < 3; ++i) {
      var block = pack + (blocks - 4 + i) * BlockSize;
      Summaries(3 + i).CopyTo(disk.AsSpan(block));
      disk[block + BlockSize - F2fsWriter.SumFooterSize] = 1; // SUM_TYPE_NODE
    }

    BinaryPrimitives.WriteUInt64LittleEndian(checkpoint, cp.CheckpointVersion);
    BinaryPrimitives.WriteUInt64LittleEndian(checkpoint.AsSpan(16), cp.ValidBlockCount);
    BinaryPrimitives.WriteUInt32LittleEndian(checkpoint.AsSpan(32), (uint)Enumerable.Range(0, sb.SegmentCountMain)
      .Count(segment => ReadSitOnDisk(disk, sb, segment).Vblocks == 0 && !cp.CurSegnos.AsSpan(0, 6).Contains(segment)));
    for (var i = 0; i < 3; ++i) {
      BinaryPrimitives.WriteUInt32LittleEndian(checkpoint.AsSpan(84 + i * 4), (uint)cp.CurSegnos[i]);
      BinaryPrimitives.WriteUInt16LittleEndian(checkpoint.AsSpan(116 + i * 2), (ushort)cp.CurBlkoffs[i]);
      BinaryPrimitives.WriteUInt32LittleEndian(checkpoint.AsSpan(36 + i * 4), (uint)cp.CurSegnos[3 + i]);
      BinaryPrimitives.WriteUInt16LittleEndian(checkpoint.AsSpan(68 + i * 2), (ushort)cp.CurBlkoffs[3 + i]);
    }
    BinaryPrimitives.WriteUInt32LittleEndian(checkpoint.AsSpan(132), F2fsWriter.CpUmountFlag | (compact ? F2fsWriter.CpCompactSumFlag : 0));
    BinaryPrimitives.WriteUInt32LittleEndian(checkpoint.AsSpan(136), (uint)blocks);
    BinaryPrimitives.WriteUInt32LittleEndian(checkpoint.AsSpan(144), cp.ValidNodeCount);
    BinaryPrimitives.WriteUInt32LittleEndian(checkpoint.AsSpan(148), cp.ValidInodeCount);
    BinaryPrimitives.WriteUInt32LittleEndian(checkpoint.AsSpan(152), cp.NextFreeNid);

    // CRC over [0, 4092) with F2FS_SUPER_MAGIC as seed (matches writer).
    const int checksumOffset = 4092;
    BinaryPrimitives.WriteUInt32LittleEndian(checkpoint.AsSpan(checksumOffset), F2fsWriter.F2fsCrc32(F2fsMagic, checkpoint.AsSpan(0, checksumOffset)));
    checkpoint.CopyTo(disk, pack);
    checkpoint.CopyTo(disk, pack + (blocks - 1) * BlockSize);

    // What the summary area says about the blocks an open segment has given out.
    ReadOnlySpan<byte> Summaries(int open)
      => disk.AsSpan((sb.SsaBlkAddr + cp.CurSegnos[open]) * BlockSize, cp.CurBlkoffs[open] * SummaryEntryBytes);
  }
}
