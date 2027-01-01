#pragma warning disable CS1591
using System.Buffers.Binary;
using System.Text;

namespace FileSystem.Xenix;

/// <summary>
/// In-place modifier for Microsoft / SCO Xenix V (s5fs-compatible) filesystem
/// images emitted by <see cref="XenixWriter"/>. Performs Add / Remove with
/// O(touched bytes) random-access I/O against the existing image — only the
/// superblock, the affected inode slots, the root directory's first zone, and
/// the file's data zones are read or written.
///
/// <para><b>s5fs free-list caches.</b> The on-disk superblock carries an inode
/// free-list cache (<c>s_ninode</c> + <c>s_inode[NICINOD]</c>) and a data-zone
/// free-list cache (<c>s_nfree</c> + <c>s_free[NICFREE]</c>). On
/// <see cref="AddFile"/> we pop from the cache (refilling from a full
/// inode-table scan when empty); on <see cref="RemoveFile"/> we push back into
/// it. The zone list is checked against the inodes before every edit and rebuilt
/// where the two disagree, as <c>fsck -s</c> does: the WORM writer leaves it
/// empty, and a list that names a file's zone would have the next file written
/// over that one.</para>
///
/// <para><b>Scope.</b> Files are addressed through the inode's 10 direct zone
/// slots only — same budget as the WORM writer. Files larger than
/// <c>10 * blockSize</c> bytes are rejected with
/// <see cref="NotSupportedException"/> (indirect blocks are out of scope here
/// the same way they are for WORM). Additions extend the image past its current
/// length when new zones are needed. Inode allocation reuses unused slots
/// inside the existing inode table — when the table is exhausted the operation
/// throws cleanly; growing the inode table would require shifting every data
/// zone and is left to a full rebuild.</para>
///
/// <para><b>Root-only.</b> The modifier wires new dir-ents into the root
/// directory (inode 2). Nested paths flatten to their leaf names (matching the
/// flat-root scope of the IArchiveModifiable contract for s5fs-style writers).</para>
/// </summary>
public static class XenixModifier {

  // ── On-disk constants (mirror XenixWriter) ──────────────────────────────
  private const int BootBlockSize = 1024;
  private const int SuperblockOffset = 1024;
  private const int BlockSize = 1024;          // we always emit type-code 2 (1024 B blocks)
  private const int InodeSize = 64;
  private const int InodesPerBlock = BlockSize / InodeSize; // 16
  internal const uint MagicXenix = 0x002B5544;
  private const int RootInode = 2;
  private const int DirectZones = 10;
  private const int DirEntrySize = 16;
  private const int MaxNameLength = 14;
  private const uint MaxZone = 0xFFFFFF;       // an inode names a zone in 24 bits

  // S_IFREG | 0644
  private const ushort ModeRegularFile = 0x81A4;
  private const ushort InodeModeDir = 0x4000;

  // s5fs superblock cache sizes (Xenix V tunables).
  //
  // Layout (LE) we maintain inside the superblock at +SuperblockOffset:
  //   sb +  0  u16 s_isize          (first zone behind the inode list)
  //   sb +  2  u32 s_fsize          (total blocks in the filesystem)
  //   sb +  6  u16 s_nfree          (count of free-zone entries in s_free[])
  //   sb +  8  u32 s_free[NICFREE]  (cached free-zone block numbers)
  //   sb +  8 + 4*NICFREE  u16 s_ninode       (count of free-inode entries)
  //   sb + 10 + 4*NICFREE  u16 s_inode[NICINOD] (cached free-inode numbers)
  //
  // s5fs ties s_nfree/s_ninode and the cache arrays together; we keep both
  // caches inside the existing 1024-byte superblock and pick sizes that fit
  // comfortably below the magic at +504.
  //
  //   NICFREE = 50 zones (4 B each = 200 B) — historical Xenix tunable.
  //   NICINOD = 100 inodes (2 B each = 200 B) — historical Xenix tunable.
  //
  // The cache lives at sb+0..sb+412, well clear of the magic at sb+504.
  private const int NicFree = 50;
  private const int NicInod = 100;

  private const int OffSIsize = 0;
  private const int OffSFsize = 2;
  private const int OffSNfree = 6;
  private const int OffSFree = 8;
  private const int OffSNinode = OffSFree + 4 * NicFree;          // 208
  private const int OffSInode = OffSNinode + 2;                   // 210
  private const int CacheEndOff = OffSInode + 2 * NicInod;        // 410
  private const int OffSMagic = 0x3F8;  // genuine Xenix s_magic (0x2B5544)
  private const int OffSType = 0x3FC;   // genuine Xenix s_type

  // ── Public API ──────────────────────────────────────────────────────────

  /// <summary>
  /// Adds a regular file under the root directory of an existing Xenix V image
  /// with name <paramref name="name"/> and body <paramref name="data"/>.
  /// Throws <see cref="NotSupportedException"/> for files larger than
  /// <c>10 * 1024</c> bytes (only direct zones are addressed), and throws
  /// <see cref="IOException"/> if the inode table or root directory has no
  /// remaining slot.
  /// </summary>
  public static void AddFile(Stream image, string name, byte[] data) {
    ArgumentNullException.ThrowIfNull(image);
    ArgumentNullException.ThrowIfNull(name);
    ArgumentNullException.ThrowIfNull(data);

    if (data.Length > DirectZones * BlockSize)
      throw new NotSupportedException(
        $"Xenix R/W: only direct zones are addressed (max {DirectZones * BlockSize} bytes per file); "
        + $"got {data.Length} bytes.");

    var sb = ReadSuperblock(image);
    VerifyMagic(sb);

    // Refill caches lazily from a full image scan when empty.
    if (BinaryPrimitives.ReadUInt16LittleEndian(sb.AsSpan(OffSNinode)) == 0)
      RefillInodeCache(image, sb);
    EnsureFreeList(image, sb);

    // 1. Allocate inode.
    var newInodeNum = PopInode(sb)
      ?? throw new IOException("Xenix R/W: no free inodes available in the inode table.");

    // 2. Allocate zones. The volume grows when its free list is empty.
    var zonesNeeded = (data.Length + BlockSize - 1) / BlockSize;
    var allocatedZones = new List<uint>(zonesNeeded);
    for (var i = 0; i < zonesNeeded; i++)
      allocatedZones.Add(PopZone(image, sb));

    // 3. Write the file body into the allocated zones.
    var written = 0;
    foreach (var zone in allocatedZones) {
      var toWrite = Math.Min(BlockSize, data.Length - written);
      var blockBytes = new byte[BlockSize];
      if (toWrite > 0) Array.Copy(data, written, blockBytes, 0, toWrite);
      WriteAt(image, (long)zone * BlockSize, blockBytes);
      written += toWrite;
    }

    // 4. Build and write the new inode.
    var inodeBytes = new byte[InodeSize];
    BinaryPrimitives.WriteUInt16LittleEndian(inodeBytes, ModeRegularFile);
    BinaryPrimitives.WriteUInt16LittleEndian(inodeBytes.AsSpan(2), 1); // nlinks
    BinaryPrimitives.WriteUInt32LittleEndian(inodeBytes.AsSpan(8), (uint)data.Length);
    for (var i = 0; i < allocatedZones.Count; i++)
      Write24(inodeBytes.AsSpan(12 + i * 3), allocatedZones[i]);
    // mtime/atime/ctime past +40 — we leave zeroed for parity with WORM.
    WriteInode(image, (uint)newInodeNum, inodeBytes);

    // 5. Append a dir-ent inside the root directory.
    AppendRootDirEntry(image, sb, (uint)newInodeNum, name);

    // 6. Persist the superblock.
    WriteSuperblock(image, sb);
  }

  /// <summary>
  /// Removes the named regular file from the root directory of an existing
  /// Xenix V image. Returns <c>false</c> if no such entry exists; refuses to
  /// remove directories.
  /// </summary>
  public static bool RemoveFile(Stream image, string name, bool wipeData = true) {
    ArgumentNullException.ThrowIfNull(image);
    ArgumentNullException.ThrowIfNull(name);

    var sb = ReadSuperblock(image);
    VerifyMagic(sb);

    var truncatedName = TruncateName(name);

    // Walk the root directory's direct zones for the matching entry.
    var rootInode = ReadInode(image, RootInode);
    var (rootMode, rootSize, rootZones) = ParseInode(rootInode);
    if ((rootMode & 0xF000) != InodeModeDir)
      throw new InvalidDataException("Xenix R/W: root inode is not a directory.");

    for (var zi = 0; zi < DirectZones; zi++) {
      var zone = rootZones[zi];
      if (zone == 0) break;
      var dirData = ReadBlock(image, (long)zone * BlockSize);
      for (var off = 0; off + DirEntrySize <= dirData.Length; off += DirEntrySize) {
        var ino = BinaryPrimitives.ReadUInt16LittleEndian(dirData.AsSpan(off));
        if (ino == 0) continue;
        var entryName = ReadNullTermString(dirData, off + 2, MaxNameLength);
        if (!entryName.Equals(truncatedName, StringComparison.OrdinalIgnoreCase)) continue;

        // Read the target inode + refuse directories.
        var tgt = ReadInode(image, ino);
        var (tgtMode, _, _) = ParseInode(tgt);
        if ((tgtMode & 0xF000) == InodeModeDir)
          throw new InvalidOperationException(
            $"Xenix R/W: refusing to remove directory '{name}'.");

        // 1. Zero the dirent (16 bytes) — entry slot becomes reusable.
        Array.Clear(dirData, off, DirEntrySize);
        WriteAt(image, (long)zone * BlockSize, dirData);

        // Another name still holds the file: only the count goes down.
        var links = BinaryPrimitives.ReadUInt16LittleEndian(tgt.AsSpan(2));
        if (links > 1) {
          BinaryPrimitives.WriteUInt16LittleEndian(tgt.AsSpan(2), (ushort)(links - 1));
          WriteInode(image, ino, tgt);
          return true;
        }

        // 2. Free every block the file holds, its indirect blocks included.
        EnsureFreeList(image, sb);
        foreach (var fz in BlocksOf(image, tgt).ToList()) {
          if (wipeData)
            WriteAt(image, (long)fz * BlockSize, new byte[BlockSize]);
          PushZone(image, sb, fz);
        }

        // 3. Zero the inode (64 bytes) — slot becomes reusable.
        WriteInode(image, ino, new byte[InodeSize]);

        // 4. Push freed inode number onto the s_inode[] cache.
        PushInode(sb, ino);

        WriteSuperblock(image, sb);
        return true;
      }
    }

    return false;
  }

  // ── s5fs cache pop / push (inode + zone) ────────────────────────────────

  private static int? PopInode(byte[] sb) {
    var n = BinaryPrimitives.ReadUInt16LittleEndian(sb.AsSpan(OffSNinode));
    if (n == 0) return null;
    // LIFO: pop from the top.
    n--;
    var inum = BinaryPrimitives.ReadUInt16LittleEndian(sb.AsSpan(OffSInode + n * 2));
    BinaryPrimitives.WriteUInt16LittleEndian(sb.AsSpan(OffSNinode), n);
    BinaryPrimitives.WriteUInt16LittleEndian(sb.AsSpan(OffSInode + n * 2), 0);
    return inum;
  }

  private static void PushInode(byte[] sb, uint inodeNumber) {
    var n = BinaryPrimitives.ReadUInt16LittleEndian(sb.AsSpan(OffSNinode));
    if (n >= NicInod) {
      // Cache full — drop the entry. Next refill scan will recover it.
      return;
    }
    BinaryPrimitives.WriteUInt16LittleEndian(sb.AsSpan(OffSInode + n * 2), (ushort)inodeNumber);
    BinaryPrimitives.WriteUInt16LittleEndian(sb.AsSpan(OffSNinode), (ushort)(n + 1));
  }

  /// <summary>
  /// Takes the next free zone. Slot 0 of the list is not a zone like the others: it names the
  /// block that holds the next part of the list, or is zero where the list ends. With nothing
  /// left on the list the volume grows by one zone.
  /// </summary>
  private static uint PopZone(Stream image, byte[] sb) {
    var n = BinaryPrimitives.ReadUInt16LittleEndian(sb.AsSpan(OffSNfree)) - 1;
    var zone = BinaryPrimitives.ReadUInt32LittleEndian(sb.AsSpan(OffSFree + n * 4));
    if (zone == 0) {
      var size = BinaryPrimitives.ReadUInt32LittleEndian(sb.AsSpan(OffSFsize));
      if (size > MaxZone) throw new IOException("Xenix R/W: the volume has no free zone and cannot grow further.");
      BinaryPrimitives.WriteUInt32LittleEndian(sb.AsSpan(OffSFsize), size + 1);
      return size;
    }

    if (n > 0) {
      BinaryPrimitives.WriteUInt32LittleEndian(sb.AsSpan(OffSFree + n * 4), 0);
      BinaryPrimitives.WriteUInt16LittleEndian(sb.AsSpan(OffSNfree), (ushort)n);
      return zone;
    }

    // The block that holds the next part of the list is itself free once that part is loaded.
    var chain = ReadBlock(image, (long)zone * BlockSize);
    chain.AsSpan(0, 2).CopyTo(sb.AsSpan(OffSNfree));
    chain.AsSpan(2, NicFree * 4).CopyTo(sb.AsSpan(OffSFree));
    return zone;
  }

  /// <summary>
  /// Puts a zone on the free list. When the superblock has no slot left, its part of the list
  /// moves into the zone being freed, and that zone becomes slot 0.
  /// </summary>
  private static void PushZone(Stream image, byte[] sb, uint zone) {
    var n = BinaryPrimitives.ReadUInt16LittleEndian(sb.AsSpan(OffSNfree));
    if (n >= NicFree) {
      var chain = new byte[BlockSize];
      sb.AsSpan(OffSNfree, 2).CopyTo(chain);
      sb.AsSpan(OffSFree, NicFree * 4).CopyTo(chain.AsSpan(2));
      WriteAt(image, (long)zone * BlockSize, chain);
      sb.AsSpan(OffSFree, NicFree * 4).Clear();
      n = 0;
    }

    BinaryPrimitives.WriteUInt32LittleEndian(sb.AsSpan(OffSFree + n * 4), zone);
    BinaryPrimitives.WriteUInt16LittleEndian(sb.AsSpan(OffSNfree), (ushort)(n + 1));
  }

  // ── Cache refill from full scan ─────────────────────────────────────────

  /// <summary>
  /// Refills the inode cache by scanning the inode table for unused slots
  /// (<c>mode == 0</c>). The 1-based "reserved" inode 1 is skipped (Xenix
  /// reserves it for boot/bad-block bookkeeping). Stops at NICINOD entries.
  /// </summary>
  private static void RefillInodeCache(Stream image, byte[] sb) {
    var totalInodesInTable = (int)(FirstDataZone(image, sb) - 2) * InodesPerBlock;
    BinaryPrimitives.WriteUInt16LittleEndian(sb.AsSpan(OffSNinode), 0);

    var inodeTableStart = 2L * BlockSize;
    // Walk inodes 2..N — inode 1 is reserved, root is 2 (always allocated,
    // so a zero-mode at inode 2 means a malformed image, which we ignore).
    for (var ino = 3; ino <= totalInodesInTable; ino++) {
      var off = inodeTableStart + (long)(ino - 1) * InodeSize;
      if (off + InodeSize > image.Length) break;
      image.Position = off;
      var modeBuf = new byte[2];
      image.ReadExactly(modeBuf);
      var mode = BinaryPrimitives.ReadUInt16LittleEndian(modeBuf);
      if (mode != 0) continue;
      PushInode(sb, (uint)ino);
      if (BinaryPrimitives.ReadUInt16LittleEndian(sb.AsSpan(OffSNinode)) >= NicInod) break;
    }
  }

  // ── Free list against the inodes ────────────────────────────────────────

  /// <summary>
  /// Builds the free list anew from what no inode holds, as <c>fsck -s</c> does. A
  /// defragmentation ends with this: the list names zones one by one, and the moves have put
  /// files onto some of them.
  /// </summary>
  internal static void RebuildFreeList(Stream image) {
    ArgumentNullException.ThrowIfNull(image);
    var sb = ReadSuperblock(image);
    VerifyMagic(sb);
    RebuildFreeList(image, sb, UsedZones(image, sb));
    WriteSuperblock(image, sb);
  }

  private static void RebuildFreeList(Stream image, byte[] sb, HashSet<uint> used) {
    sb.AsSpan(OffSFree, NicFree * 4).Clear();    // slot 0 stays zero: the end of the list
    BinaryPrimitives.WriteUInt16LittleEndian(sb.AsSpan(OffSNfree), 1);
    var first = FirstDataZone(image, sb);
    // Highest first, so that the lowest zone is the next one handed out.
    // Zones the image does not reach are left out, whatever size the superblock claims.
    var size = Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(sb.AsSpan(OffSFsize)), image.Length / BlockSize);
    for (var zone = size - 1; zone >= first; --zone)
      if (!used.Contains((uint)zone)) PushZone(image, sb, (uint)zone);
  }

  /// <summary>
  /// Replaces a free list that cannot be right: an empty one without its end mark, one that
  /// names a zone a file holds, a zone outside the data area or the same zone twice, or one
  /// whose chain leads nowhere. Allocating from such a list writes one file over another.
  /// </summary>
  private static void EnsureFreeList(Stream image, byte[] sb) {
    var used = UsedZones(image, sb);

    // Volumes that grew while the recorded size stayed behind have files past their end.
    var size = BinaryPrimitives.ReadUInt32LittleEndian(sb.AsSpan(OffSFsize));
    var needed = used.Count == 0 ? 0 : used.Max() + 1;
    if (size < needed) BinaryPrimitives.WriteUInt32LittleEndian(sb.AsSpan(OffSFsize), needed);

    if (!IsFreeListSound(image, sb, used)) RebuildFreeList(image, sb, used);
  }

  private static bool IsFreeListSound(Stream image, byte[] sb, HashSet<uint> used) {
    var first = FirstDataZone(image, sb);
    var size = BinaryPrimitives.ReadUInt32LittleEndian(sb.AsSpan(OffSFsize));
    var seen = new HashSet<uint>();
    var count = BinaryPrimitives.ReadUInt16LittleEndian(sb.AsSpan(OffSNfree));
    var slots = sb.AsSpan(OffSFree, NicFree * 4).ToArray();
    while (true) {
      if (count is 0 or > NicFree) return false;
      for (var i = 0; i < count; ++i) {
        var zone = BinaryPrimitives.ReadUInt32LittleEndian(slots.AsSpan(i * 4));
        if (i == 0 && zone == 0) continue;
        if (zone < first || zone >= size || used.Contains(zone) || !seen.Add(zone)) return false;
      }

      var next = BinaryPrimitives.ReadUInt32LittleEndian(slots);
      if (next == 0) return true;
      if (((long)next + 1) * BlockSize > image.Length) return false;
      var chain = ReadBlock(image, (long)next * BlockSize);
      count = BinaryPrimitives.ReadUInt16LittleEndian(chain);
      slots = chain.AsSpan(2, NicFree * 4).ToArray();
    }
  }

  /// <summary>Every zone some inode holds.</summary>
  private static HashSet<uint> UsedZones(Stream image, byte[] sb) {
    var used = new HashSet<uint>();
    var inodes = (uint)((FirstDataZone(image, sb) - 2) * InodesPerBlock);
    for (var ino = 1u; ino <= inodes; ++ino)
      used.UnionWith(BlocksOf(image, ReadInode(image, ino)));
    return used;
  }

  /// <summary>
  /// The zones an inode holds: data, and the indirect blocks that name the data past the tenth
  /// zone. A pointer of zero is a hole and holds nothing.
  /// </summary>
  private static IEnumerable<uint> BlocksOf(Stream image, byte[] inode) {
    // Files, folders and links have zones; a device keeps its number in the same place.
    var (mode, _, roots) = ParseInode(inode);
    if ((mode & 0xF000) is not (0x8000 or InodeModeDir or 0xA000)) yield break;
    for (var i = 0; i < roots.Length; ++i)
      foreach (var zone in Tree(roots[i], Math.Max(0, i - DirectZones + 1)))
        yield return zone;

    IEnumerable<uint> Tree(uint zone, int levels) {
      if (zone == 0 || ((long)zone + 1) * BlockSize > image.Length) yield break;
      yield return zone;
      if (levels == 0) yield break;
      var table = ReadBlock(image, (long)zone * BlockSize);
      for (var i = 0; i < BlockSize; i += 4)
        foreach (var below in Tree(BinaryPrimitives.ReadUInt32LittleEndian(table.AsSpan(i)), levels - 1))
          yield return below;
    }
  }

  // ── Root directory dirent append ────────────────────────────────────────

  private static void AppendRootDirEntry(Stream image, byte[] sb, uint inodeNumber, string name) {
    var truncated = TruncateName(name);
    var rootInode = ReadInode(image, RootInode);
    var (mode, size, zones) = ParseInode(rootInode);
    if ((mode & 0xF000) != InodeModeDir)
      throw new InvalidDataException("Xenix R/W: root inode is not a directory.");

    // Walk the existing direct zones for a free slot.
    for (var zi = 0; zi < DirectZones; zi++) {
      var zone = zones[zi];
      if (zone == 0) {
        // No more zones — allocate a fresh one, link it onto the inode, and
        // place the entry at offset 0.
        var newZone = PopZone(image, sb);
        zones[zi] = newZone;
        var dirData = new byte[BlockSize];
        WriteDirEntry(dirData, 0, inodeNumber, truncated);
        WriteAt(image, (long)newZone * BlockSize, dirData);
        UpdateInodeZones(image, RootInode, mode, size + BlockSize, zones);
        return;
      }
      var existing = ReadBlock(image, (long)zone * BlockSize);
      for (var off = 0; off + DirEntrySize <= existing.Length; off += DirEntrySize) {
        var ino = BinaryPrimitives.ReadUInt16LittleEndian(existing.AsSpan(off));
        if (ino != 0) continue;
        WriteDirEntry(existing, off, inodeNumber, truncated);
        WriteAt(image, (long)zone * BlockSize, existing);
        // Size grows only when we append past current EOF inside this zone.
        var endOfThisSlot = (long)zi * BlockSize + off + DirEntrySize;
        if (endOfThisSlot > size)
          UpdateInodeSize(image, RootInode, (uint)endOfThisSlot);
        return;
      }
    }

    throw new IOException("Xenix R/W: root directory full (10 direct zones exhausted).");
  }

  private static void WriteDirEntry(byte[] disk, int offset, uint inode, string name) {
    BinaryPrimitives.WriteUInt16LittleEndian(disk.AsSpan(offset), (ushort)inode);
    var nameBytes = Encoding.ASCII.GetBytes(name);
    var copyLen = Math.Min(nameBytes.Length, MaxNameLength);
    Array.Clear(disk, offset + 2, MaxNameLength);
    Array.Copy(nameBytes, 0, disk, offset + 2, copyLen);
  }

  // ── Superblock / inode read-write ───────────────────────────────────────

  private static byte[] ReadSuperblock(Stream image) {
    if (image.Length < SuperblockOffset + BlockSize)
      throw new InvalidDataException("Xenix R/W: image too small for superblock.");
    image.Position = SuperblockOffset;
    var sb = new byte[BlockSize];
    image.ReadExactly(sb);
    return sb;
  }

  private static void WriteSuperblock(Stream image, byte[] sb) =>
    WriteAt(image, SuperblockOffset, sb);

  private static void VerifyMagic(byte[] sb) {
    var magic = BinaryPrimitives.ReadUInt32LittleEndian(sb.AsSpan(OffSMagic));
    if (magic != MagicXenix)
      throw new InvalidDataException(
        $"Xenix R/W: invalid magic 0x{magic:X8} (expected 0x{MagicXenix:X8}).");
    var type = BinaryPrimitives.ReadUInt32LittleEndian(sb.AsSpan(OffSType));
    if (type != 2)
      throw new NotSupportedException(
        $"Xenix R/W: only 1024-byte blocks (type=2) are supported; image type={type}.");
  }

  /// <summary>
  /// The first zone behind the inode table: <c>s_isize</c>, or where a volume leaves that
  /// empty the root directory's first zone, which is where such a volume starts its data.
  /// </summary>
  private static uint FirstDataZone(Stream image, byte[] sb) {
    uint recorded = BinaryPrimitives.ReadUInt16LittleEndian(sb.AsSpan(OffSIsize));
    if (recorded > 2 && (long)recorded * BlockSize <= image.Length) return recorded;
    var (_, _, zones) = ParseInode(ReadInode(image, RootInode));
    if (zones[0] <= 2)
      throw new InvalidDataException(
        $"Xenix R/W: root inode's first zone is {zones[0]}; expected > 2.");
    return zones[0];
  }

  private static byte[] ReadInode(Stream image, uint inodeNumber) {
    var off = 2L * BlockSize + (long)(inodeNumber - 1) * InodeSize;
    if (off + InodeSize > image.Length)
      throw new InvalidDataException(
        $"Xenix R/W: inode {inodeNumber} past end of image (size={image.Length}).");
    image.Position = off;
    var buf = new byte[InodeSize];
    image.ReadExactly(buf);
    return buf;
  }

  private static void WriteInode(Stream image, uint inodeNumber, byte[] inode) =>
    WriteAt(image, 2L * BlockSize + (long)(inodeNumber - 1) * InodeSize, inode);

  private static (ushort mode, uint size, uint[] zones) ParseInode(byte[] inode) {
    var mode = BinaryPrimitives.ReadUInt16LittleEndian(inode);
    var size = BinaryPrimitives.ReadUInt32LittleEndian(inode.AsSpan(8));
    var zones = new uint[13];
    for (var i = 0; i < 13; i++)
      zones[i] = Read24(inode.AsSpan(12 + i * 3));
    return (mode, size, zones);
  }

  private static void UpdateInodeSize(Stream image, uint inodeNumber, uint newSize) {
    var inode = ReadInode(image, inodeNumber);
    BinaryPrimitives.WriteUInt32LittleEndian(inode.AsSpan(8), newSize);
    WriteInode(image, inodeNumber, inode);
  }

  private static void UpdateInodeZones(Stream image, uint inodeNumber, ushort mode, uint size, uint[] zones) {
    var inode = ReadInode(image, inodeNumber);
    BinaryPrimitives.WriteUInt16LittleEndian(inode, mode);
    BinaryPrimitives.WriteUInt32LittleEndian(inode.AsSpan(8), size);
    for (var i = 0; i < Math.Min(zones.Length, 13); i++)
      Write24(inode.AsSpan(12 + i * 3), zones[i]);
    WriteInode(image, inodeNumber, inode);
  }

  // ── Block-level I/O ─────────────────────────────────────────────────────

  private static byte[] ReadBlock(Stream image, long offset) {
    if (offset + BlockSize > image.Length) {
      // Extend the image with a fresh zero block so the caller can edit it.
      image.Position = offset;
      var pad = new byte[BlockSize];
      image.Write(pad, 0, BlockSize);
      return pad;
    }
    image.Position = offset;
    var buf = new byte[BlockSize];
    image.ReadExactly(buf);
    return buf;
  }

  private static void WriteAt(Stream image, long offset, byte[] data) {
    if (offset > image.Length) {
      image.Position = image.Length;
      var gap = offset - image.Length;
      while (gap > 0) {
        var chunk = (int)Math.Min(gap, BlockSize);
        image.Write(new byte[chunk], 0, chunk);
        gap -= chunk;
      }
    }
    image.Position = offset;
    image.Write(data, 0, data.Length);
  }

  // ── Bit helpers (24-bit zone addresses, name truncation, null-term strings) ──

  private static uint Read24(ReadOnlySpan<byte> s) =>
    s[0] | ((uint)s[1] << 8) | ((uint)s[2] << 16);

  private static void Write24(Span<byte> dest, uint val) {
    dest[0] = (byte)(val & 0xFF);
    dest[1] = (byte)((val >> 8) & 0xFF);
    dest[2] = (byte)((val >> 16) & 0xFF);
  }

  private static string TruncateName(string name) {
    // SplitPath flattens nested paths to the leaf name; we do the same here
    // so callers can supply "etc/passwd" and we'll wire the entry as
    // "passwd" inside the root dir.
    var leaf = name;
    var slash = Math.Max(leaf.LastIndexOf('/'), leaf.LastIndexOf('\\'));
    if (slash >= 0) leaf = leaf[(slash + 1)..];
    return leaf.Length > MaxNameLength ? leaf[..MaxNameLength] : leaf;
  }

  private static string ReadNullTermString(byte[] data, int offset, int maxLen) {
    var end = offset;
    var limit = Math.Min(offset + maxLen, data.Length);
    while (end < limit && data[end] != 0) end++;
    return Encoding.ASCII.GetString(data, offset, end - offset);
  }
}
