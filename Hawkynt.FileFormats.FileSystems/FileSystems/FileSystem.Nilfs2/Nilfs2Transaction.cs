using System.Buffers.Binary;
using Compression.Core.DiskImage;

namespace FileSystem.Nilfs2;

/// <summary>
/// Writes changed files to a volume as its driver does: as a new checkpoint at the end of the log.
/// </summary>
/// <remarks>
/// <para>Only free blocks are written, and the superblocks last, so the checkpoint before is whole
/// until the new one is, and can still be mounted afterwards. A file keeps the blocks that did not
/// change; its map is written anew.</para>
/// <para>Blocks are named by virtual numbers that the address table turns into places. A number is
/// never used again: it gets an end, and with it every earlier checkpoint still finds its block.
/// The address table itself is the one file that names places, so it is laid out last.</para>
/// <para>Structures: <c>nilfs2_ondisk.h</c> of Linux (LGPL-2.1-or-later). What they mean was
/// measured on volumes that Linux wrote, and Linux reads and writes the result.</para>
/// </remarks>
internal sealed class Nilfs2Transaction {
  internal const ulong RootInode = 2, FirstUserInode = 11;
  private const ulong AddressTable = 3, CheckpointFile = 4, UsageFile = 5, InodeTable = 6;

  private const uint SummaryMagic = 0x1EAFFA11;
  private const int SummaryHeader = 64, FileInfoBytes = 24, MinLogBlocks = 2;
  private const int SuperRootHeader = 16, CheckpointInode = 64;
  private const ushort LogBegins = 1, LogEnds = 2, LogHasSuperRoot = 4;
  private const uint SegmentIsDirty = 2, CheckpointIsInvalid = 2;
  private const int InodeBlocks = 0, InodeMap = 56;

  /// <summary>Segments the driver keeps for itself; a volume with fewer free ones is full.</summary>
  private const long ReservedSegments = 8;

  /// <summary>What a file is made of after the change, and which of it has to be written.</summary>
  private sealed class Plan {
    public required Nilfs2MappedFile File;
    public required long[] Keys;
    public required ulong[] Pointers;
    public required int[]? Changed; // null: every block
    public required Nilfs2BlockTree Tree;
    public required ulong[] NodePointers;
    public long[] Places = [];
    public int ToWrite => this.DataToWrite + this.NodePointers.Length;
    public int DataToWrite => this.Changed?.Length ?? this.Keys.Length;
    public int KeyAt(int index) => this.Changed?[index] ?? index;
    public int Blocks => this.Keys.Length + this.NodePointers.Length;
  }

  /// <summary>The part of a file that stands in one log.</summary>
  private readonly record struct Part(Plan Plan, int From, int Count);

  private sealed class Log {
    public required long Start, Segment, Next;
    public required ulong Sequence;
    public readonly List<Part> Parts = [];
    public int SummaryBytes = SummaryHeader, Payload;
    public bool HasSuperRoot;
    public int SummaryBlocks(int blockSize) => (this.SummaryBytes - 1) / blockSize + 1;
    public int Blocks(int blockSize) => this.SummaryBlocks(blockSize) + this.Payload + (this.HasSuperRoot ? 1 : 0);
  }

  private readonly Nilfs2Volume? _volume;
  private readonly Nilfs2MappedFile _addresses, _checkpoints, _usage, _inodes;
  private readonly Nilfs2Pool _addressPool, _inodePool;
  private readonly byte[] _superblock;
  private readonly Dictionary<ulong, Nilfs2MappedFile> _files = [];
  private readonly List<ulong> _retired = [];
  private long _segments, _inodeCount, _blockCount;

  public Nilfs2Geometry Geometry { get; }
  public ulong Time { get; }
  public ulong Checkpoint { get; }

  /// <summary>How long a new volume is at least, or one that is laid out anew.</summary>
  public long MinimumLength { get; init; }

  /// <summary>Continues a volume.</summary>
  public Nilfs2Transaction(Nilfs2Volume volume, ulong time) {
    this._volume = volume;
    (this.Geometry, this.Time, this.Checkpoint) = (volume.Geometry, time, volume.Checkpoint + 1);
    this._superblock = volume.SuperblockBytes.AsSpan().ToArray();
    this._segments = (long)U64(this._superblock, 0x18);
    Nilfs2MappedFile Table(Nilfs2Inode inode) => new(inode.Number, volume, inode, volume.BlockSize);
    (this._addresses, this._checkpoints, this._usage, this._inodes) = (Table(volume.Addresses), Table(volume.Checkpoints), Table(volume.Usage), Table(volume.Inodes));
    (this._addressPool, this._inodePool) = this.Pools();
    var (block, at) = this.PlaceOfCheckpoint(volume.Checkpoint);
    var entry = this._checkpoints.Peek(block)!.AsSpan(at);
    (this._inodeCount, this._blockCount) = ((long)U64(entry, 48), (long)U64(entry, 56));
  }

  /// <summary>Starts an empty volume.</summary>
  /// <param name="superblock">A superblock that lacks only what depends on the content.</param>
  public Nilfs2Transaction(Nilfs2Geometry geometry, byte[] superblock, ulong time) {
    (this.Geometry, this.Time, this.Checkpoint, this._superblock) = (geometry, time, 1, superblock);
    Nilfs2MappedFile Table(ulong number) => new(number, null, null, geometry.BlockSize);
    (this._addresses, this._checkpoints, this._usage, this._inodes) = (Table(AddressTable), Table(CheckpointFile), Table(UsageFile), Table(InodeTable));
    (this._addressPool, this._inodePool) = this.Pools();
  }

  private (Nilfs2Pool Addresses, Nilfs2Pool Inodes) Pools()
    => (new(this._addresses, this.Geometry.BlockSize, this.Geometry.AddressSize, 1), new(this._inodes, this.Geometry.BlockSize, this.Geometry.InodeSize, FirstUserInode));

  // ── files ──────────────────────────────────────────────────────────────

  /// <summary>Makes an inode, the next free one unless a number is given.</summary>
  public ulong CreateInode(ushort mode, ushort links, ulong modified, ulong? number = null) {
    if (number is { } fixedNumber) this._inodePool.Take(fixedNumber);
    var taken = number ?? this._inodePool.Take();
    var inode = this._inodePool.Open(taken);
    BinaryPrimitives.WriteUInt64LittleEndian(inode[16..], this.Time);
    BinaryPrimitives.WriteUInt64LittleEndian(inode[24..], modified);
    BinaryPrimitives.WriteUInt16LittleEndian(inode[48..], mode);
    BinaryPrimitives.WriteUInt16LittleEndian(inode[50..], links);
    this._files[taken] = new(taken, null, null, this.Geometry.BlockSize);
    ++this._inodeCount;
    return taken;
  }

  /// <summary>An inode, to be changed.</summary>
  public Span<byte> OpenInode(ulong number) => this._inodePool.Open(number);

  /// <summary>An inode, to be read.</summary>
  public ReadOnlySpan<byte> PeekInode(ulong number) => this._inodePool.Peek(number);

  /// <summary>A file whose blocks or inode are to be changed.</summary>
  public Nilfs2MappedFile OpenFile(ulong number) {
    if (this._files.TryGetValue(number, out var file)) return file;
    this._files.Add(number, file = new(number, this._volume, new(number, this.PeekInode(number).ToArray()), this.Geometry.BlockSize));
    return file;
  }

  /// <summary>Gives a file new content in place of what it had.</summary>
  public void SetContent(ulong number, string name, long size, Func<Stream> open) {
    var file = this.OpenFile(number);
    this.Retire(file);
    file.Content = (name, size, open);
    BinaryPrimitives.WriteInt64LittleEndian(this.OpenInode(number)[8..], size);
  }

  /// <summary>Takes a file off the volume.</summary>
  public void DeleteFile(ulong number) {
    this.Retire(this.OpenFile(number));
    this._files.Remove(number);
    this._inodePool.Free(number);
    --this._inodeCount;
  }

  private void Retire(Nilfs2MappedFile file) {
    this._retired.AddRange(file.Pointers.Values);
    this._retired.AddRange(file.Nodes);
    this._blockCount -= file.Pointers.Count + file.Nodes.Count;
    file.Pointers.Clear();
    file.Nodes.Clear();
    file.Changed.Clear();
    file.Content = null;
  }

  // ── the new checkpoint ─────────────────────────────────────────────────

  /// <summary>Writes the changes.</summary>
  /// <exception cref="IOException">The volume has no room and cannot grow.</exception>
  public void Commit(Stream image) {
    var blockSize = this.Geometry.BlockSize;
    var plans = new List<Plan>();
    foreach (var file in this._files.Values.OrderBy(f => f.Number)) {
      var before = file.Pointers.Count + file.Nodes.Count;
      var plan = this.PlanFile(file);
      this._blockCount += plan.Blocks - before;
      // The driver counts in units of 512 bytes.
      BinaryPrimitives.WriteUInt64LittleEndian(this.OpenInode(file.Number)[InodeBlocks..], (ulong)plan.Blocks * (ulong)(blockSize / 512));
      plan.Tree.WriteMap(this.OpenInode(file.Number)[InodeMap..], plan.Pointers, plan.NodePointers);
      plans.Add(plan);
    }
    var inodesBefore = this._inodes.Pointers.Count + this._inodes.Nodes.Count;
    var inodes = this.PlanFile(this._inodes);
    this._blockCount += inodes.Blocks - inodesBefore;
    plans.Add(inodes);

    var (block, at) = this.OpenCheckpoint();
    var checkpoints = this.PlanFile(this._checkpoints);
    plans.Add(checkpoints);

    // The usage counts where the log ends up, and so do the addresses of that count. A bound is enough to choose segments.
    this.ApplyRetired();
    var (chain, grown) = this.ChooseSegments(plans);
    if (this._volume != null && grown > 0) Grow(image, this._superblock, this.LengthFor(this._segments));
    this.UsageOf(0); // the counts at its start
    foreach (var segment in chain) this.UsageOf(segment);
    if (this._volume is { } volume) this.UsageOf((volume.LogEnd.End - 1) / this.Geometry.BlocksPerSegment);
    var usage = this.PlanFile(this._usage);
    plans.Add(usage);
    this.ApplyRetired();

    var addresses = this.PlanFile(this._addresses);
    plans.Add(addresses);
    var logs = this.LayOut(plans, chain);
    foreach (var plan in plans)
      for (var i = 0; i < plan.Places.Length; ++i) {
        var pointer = plan == addresses ? 0 : i < plan.DataToWrite ? plan.Pointers[plan.KeyAt(i)] : plan.NodePointers[i - plan.DataToWrite];
        if (pointer != 0) BinaryPrimitives.WriteInt64LittleEndian(this._addressPool.Open(pointer), plan.Places[i]);
        else if (i < plan.DataToWrite) plan.Pointers[plan.KeyAt(i)] = (ulong)plan.Places[i];
        else plan.NodePointers[i - plan.DataToWrite] = (ulong)plan.Places[i];
      }
    var clean = this.CountUsage(logs, grown);
    this.FillCheckpoint(this._checkpoints.Open(block).AsSpan(at, this.Geometry.CheckpointSize), inodes, logs.Sum(l => (long)l.Blocks(blockSize)));
    var superRoot = this.BuildSuperRoot(addresses, checkpoints, usage);

    if (this._volume == null) image.SetLength(this.LengthFor(this._segments));
    try {
      for (var i = 0; i < logs.Count; ++i)
        this.WriteLog(image, logs[i], (ushort)((i == 0 ? LogBegins : 0) | (i == logs.Count - 1 ? LogEnds | LogHasSuperRoot : 0)), superRoot);
      image.Flush();
    } catch {
      this._content?.Dispose();
      if (this._volume != null && grown > 0) {
        // A volume that grew may have its log where the second superblock was.
        var length = (long)U64(this._superblock, 0x20);
        image.SetLength(length);
        image.Position = Nilfs2Superblock.SecondaryOffset(length);
        image.Write(this._superblock);
      }
      throw;
    }
    this.WriteSuperblocks(image, logs[^1], clean);
  }

  /// <summary>Gives every new block a number, and a place in a map that is made anew. The address table has no numbers.</summary>
  private Plan PlanFile(Nilfs2MappedFile file) {
    long[] keys;
    ulong[] pointers;
    int[]? changed = null;
    if (file.Content is { } content) {
      keys = new long[checked((int)((content.Size + this.Geometry.BlockSize - 1) / this.Geometry.BlockSize))];
      for (var i = 0; i < keys.Length; ++i) keys[i] = i;
      pointers = new ulong[keys.Length];
    } else {
      keys = [.. file.Pointers.Keys.Union(file.Changed.Keys).Order()];
      pointers = [.. keys.Select(k => file.Pointers.GetValueOrDefault(k))];
      changed = [.. file.Changed.Keys.Select(k => Array.BinarySearch(keys, k))];
    }
    var tree = new Nilfs2BlockTree(keys, this.Geometry.BlockSize);
    var plan = new Plan { File = file, Keys = keys, Pointers = pointers, Changed = changed, Tree = tree, NodePointers = new ulong[tree.Nodes.Count] };
    if (file == this._addresses) return plan;

    for (var i = 0; i < plan.DataToWrite; ++i) {
      if (pointers[plan.KeyAt(i)] is not 0 and var old) this._retired.Add(old);
      pointers[plan.KeyAt(i)] = this.TakeAddress();
    }
    this._retired.AddRange(file.Nodes);
    for (var i = 0; i < plan.NodePointers.Length; ++i) plan.NodePointers[i] = this.TakeAddress();
    return plan;
  }

  private ulong TakeAddress() {
    var number = this._addressPool.Take();
    var entry = this._addressPool.Open(number);
    BinaryPrimitives.WriteUInt64LittleEndian(entry[8..], this.Checkpoint);
    BinaryPrimitives.WriteUInt64LittleEndian(entry[16..], ulong.MaxValue);
    return number;
  }

  /// <summary>From this checkpoint on the blocks are no longer used; those before still find them.</summary>
  private void ApplyRetired() {
    foreach (var number in this._retired) BinaryPrimitives.WriteUInt64LittleEndian(this._addressPool.Open(number)[16..], this.Checkpoint);
    this._retired.Clear();
  }

  // ── segments ───────────────────────────────────────────────────────────

  private (long Block, int At) PlaceOfUsage(long segment) {
    var size = this.Geometry.UsageSize;
    var (block, at) = Math.DivRem(segment + (24 + size - 1) / size, this.Geometry.BlockSize / size);
    return (block, (int)at * size);
  }

  /// <summary>How a segment is used, to be changed.</summary>
  private Span<byte> UsageOf(long segment) {
    var (block, at) = this.PlaceOfUsage(segment);
    return this._usage.Open(block).AsSpan(at, this.Geometry.UsageSize);
  }

  private (uint Blocks, uint Flags) PeekUsage(long segment) {
    var (block, at) = this.PlaceOfUsage(segment);
    return this._usage.Peek(block) is { } bytes ? (U32(bytes, at + 8), U32(bytes, at + 12)) : (0, 0);
  }

  /// <summary>The segments the log goes on in, one more than it needs, and how many of them are new.</summary>
  private (List<long> Chain, long Grown) ChooseSegments(List<Plan> plans) {
    var geometry = this.Geometry;
    var free = new List<long>();
    var room = 0L;
    if (this._volume is { } volume) {
      var (end, _, next) = volume.LogEnd;
      var current = (end - 1) / geometry.BlocksPerSegment;
      room = geometry.EndOf(current) - end;
      // Where the log said it would go on; its driver has taken that segment out of the free ones.
      var announced = next / geometry.BlocksPerSegment;
      if (announced > 0 && announced < this._segments && announced != current && this.PeekUsage(announced) is (0, 0 or SegmentIsDirty)) free.Add(announced);
      for (var segment = 0L; segment < this._segments; ++segment)
        if (segment != current && (free.Count == 0 || segment != free[0]) && this.PeekUsage(segment).Flags == 0) free.Add(segment);
    }

    long At(int index) => index < free.Count ? free[index] : this._segments + index - free.Count;
    var used = 0;
    for (; room < this.Bound(plans, used, At); ++used) room += geometry.EndOf(At(used)) - geometry.StartOf(At(used));
    var chain = Enumerable.Range(0, used + 1).Select(At).ToList();
    if (this._volume == null) {
      this._segments = this.SegmentsOfNewVolume(chain.Count);
      return (chain, this._segments);
    }
    var missing = (long)chain.Count - free.Count;
    if (missing <= 0) return (chain, 0);
    var before = this._segments;
    this._segments = this.WithRoom(before + missing);
    return (chain, this._segments - before);
  }

  /// <summary>How many blocks the log takes at most when it goes on in so many more segments.</summary>
  private long Bound(List<Plan> plans, int segments, Func<int, long> segmentAt) {
    var blockSize = this.Geometry.BlockSize;
    var usage = new HashSet<long> { 0 };
    if (this._volume is { } volume) usage.Add(this.PlaceOfUsage((volume.LogEnd.End - 1) / this.Geometry.BlocksPerSegment).Block);
    for (var i = 0; i <= segments; ++i) usage.Add(this.PlaceOfUsage(segmentAt(i)).Block);
    var usageBlocks = usage.Count + Nilfs2BlockTree.CountNodes(this._usage.Pointers.Count + usage.Count, blockSize);
    // Each of them takes a number and ends one, and both stand in the address table; so may the marks of a new group.
    var addressBlocks = this._addresses.Changed.Count + usageBlocks + this._usage.Nodes.Count + 6L;
    addressBlocks += Nilfs2BlockTree.CountNodes((int)(this._addresses.Pointers.Count + addressBlocks), blockSize);
    var blocks = plans.Sum(p => (long)p.ToWrite) + usageBlocks + addressBlocks + 1;
    // No record of a summary goes across the end of a block, so up to 23 bytes of each are lost; every log begins one.
    var summary = (blocks * 16 + (plans.Count + 2 + segments + 1) * (long)FileInfoBytes) / (blockSize - FileInfoBytes) + 1;
    return blocks + summary + 2 * (segments + 1);
  }

  private long LengthFor(long segments)
    => Math.Max(this._volume == null ? this.MinimumLength : 0, segments * this.Geometry.BlocksPerSegment * this.Geometry.BlockSize + Math.Max(Nilfs2Superblock.SecondaryBackOffset, this.Geometry.BlockSize));

  /// <summary>Adds a little room and what the driver keeps back: a twentieth, but no less than eight segments.</summary>
  private long WithRoom(long needed) {
    const long Spare = 8L << 20;
    var wanted = needed + ReservedSegments + Spare / (this.Geometry.BlocksPerSegment * this.Geometry.BlockSize) + 1;
    return wanted + wanted / 19;
  }

  private long SegmentsOfNewVolume(long needed)
    => Math.Max(this.WithRoom(needed), (this.MinimumLength - Math.Max(Nilfs2Superblock.SecondaryBackOffset, this.Geometry.BlockSize)) / (this.Geometry.BlocksPerSegment * this.Geometry.BlockSize));

  private static void Grow(Stream image, byte[] superblock, long length) {
    const string Full = "NILFS2: the volume has no room for the change";
    if (image.Length > (long)U64(superblock, 0x20)) throw new IOException($"{Full}, and the image holds something behind it.");
    try {
      image.SetLength(length);
    } catch (NotSupportedException e) {
      throw new IOException($"{Full}, and the image cannot grow.", e);
    }
  }

  /// <summary>Enters what the logs take. Returns how many segments stay free.</summary>
  private long CountUsage(List<Log> logs, long grown) {
    var header = this._usage.Open(0);
    var (clean, dirty) = ((long)U64(header, 0) + grown, (long)U64(header, 8));
    var last = 0L;
    void Enter(long segment, int blocks) {
      var usage = this.UsageOf(segment);
      if (U32(usage, 12) == 0) {
        --clean;
        ++dirty;
        last = segment;
      }
      BinaryPrimitives.WriteUInt64LittleEndian(usage, blocks == 0 ? U64(usage, 0) : this.Time);
      BinaryPrimitives.WriteUInt32LittleEndian(usage[8..], U32(usage, 8) + (uint)blocks);
      BinaryPrimitives.WriteUInt32LittleEndian(usage[12..], U32(usage, 12) | SegmentIsDirty);
    }
    foreach (var log in logs) Enter(log.Segment, log.Blocks(this.Geometry.BlockSize));
    Enter(logs[^1].Next, 0);
    BinaryPrimitives.WriteInt64LittleEndian(header, clean);
    BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(8), dirty);
    if (last != 0) BinaryPrimitives.WriteInt64LittleEndian(header.AsSpan(16), last);
    return clean;
  }

  // ── logs ───────────────────────────────────────────────────────────────

  /// <summary>Cuts what is to be written into logs, none of which leaves its segment, and gives each block its place.</summary>
  private List<Log> LayOut(List<Plan> plans, List<long> chain) {
    var (blockSize, geometry) = (this.Geometry.BlockSize, this.Geometry);
    var logs = new List<Log>();
    var used = 0;
    Log Begin(long start, long segment, ulong sequence) {
      logs.Add(new() { Start = start, Segment = segment, Sequence = sequence, Next = chain[used] * geometry.BlocksPerSegment });
      return logs[^1];
    }
    Log BeginNext(ulong sequence) {
      var segment = chain[used++];
      return Begin(geometry.StartOf(segment), segment, sequence);
    }
    Log log;
    if (this._volume is { } volume) {
      var (end, sequence, _) = volume.LogEnd;
      var current = (end - 1) / geometry.BlocksPerSegment;
      log = geometry.EndOf(current) - end >= MinLogBlocks ? Begin(end, current, sequence) : BeginNext(sequence + 1);
    } else {
      log = BeginNext(0);
    }

    bool Fits(int summaryBytes, int payload) => (summaryBytes - 1) / blockSize + 1 + payload <= geometry.EndOf(log.Segment) - log.Start;
    foreach (var plan in plans) {
      plan.Places = new long[plan.ToWrite];
      for (var i = 0; i < plan.ToWrite; ++i) {
        int With(Log target) {
          var isNew = target.Parts.Count == 0 || target.Parts[^1].Plan != plan;
          var at = isNew ? After(target.SummaryBytes, FileInfoBytes, blockSize) : target.SummaryBytes;
          return After(at, this.RecordSize(plan, i), blockSize);
        }
        if (!Fits(With(log), log.Payload + 1)) log = BeginNext(log.Sequence + 1);
        log.SummaryBytes = With(log);
        ++log.Payload;
        if (log.Parts.Count > 0 && log.Parts[^1] is var part && part.Plan == plan) log.Parts[^1] = part with { Count = part.Count + 1 };
        else log.Parts.Add(new(plan, i, 1));
      }
    }
    if (!Fits(log.SummaryBytes, log.Payload + 1)) log = BeginNext(log.Sequence + 1);
    log.HasSuperRoot = true;

    foreach (var written in logs) {
      var place = written.Start + written.SummaryBlocks(blockSize);
      foreach (var (plan, from, count) in written.Parts)
        for (var i = from; i < from + count; ++i) plan.Places[i] = place++;
    }
    return logs;
  }

  /// <summary>Where a record of a summary ends. None goes across the end of a block.</summary>
  private static int After(int at, int size, int blockSize) => (at % blockSize + size > blockSize ? at + blockSize - at % blockSize : at) + size;

  private int RecordSize(Plan plan, int index) => plan.File == this._addresses == index < plan.DataToWrite ? 8 : 16;

  private byte[] BuildSummary(Log log, ushort kind) {
    var blockSize = this.Geometry.BlockSize;
    var summary = new byte[log.SummaryBlocks(blockSize) * blockSize];
    var at = SummaryHeader;
    Span<byte> Next(int size) {
      at = After(at, size, blockSize);
      return summary.AsSpan(at - size, size);
    }
    foreach (var (plan, from, count) in log.Parts) {
      var data = Math.Clamp(plan.DataToWrite - from, 0, count);
      var info = Next(FileInfoBytes);
      BinaryPrimitives.WriteUInt64LittleEndian(info, plan.File.Number);
      BinaryPrimitives.WriteUInt64LittleEndian(info[8..], plan.File.Number is AddressTable or CheckpointFile or UsageFile ? 0 : this.Checkpoint);
      BinaryPrimitives.WriteInt32LittleEndian(info[16..], count);
      BinaryPrimitives.WriteInt32LittleEndian(info[20..], data);
      for (var i = from; i < from + count; ++i) {
        var record = Next(this.RecordSize(plan, i));
        var isData = i < plan.DataToWrite;
        if (plan.File != this._addresses) {
          BinaryPrimitives.WriteUInt64LittleEndian(record, isData ? plan.Pointers[plan.KeyAt(i)] : plan.NodePointers[i - plan.DataToWrite]);
          if (isData) BinaryPrimitives.WriteInt64LittleEndian(record[8..], plan.Keys[plan.KeyAt(i)]);
        } else if (isData) {
          BinaryPrimitives.WriteInt64LittleEndian(record, plan.Keys[plan.KeyAt(i)]);
        } else {
          var node = plan.Tree.Nodes[i - plan.DataToWrite];
          BinaryPrimitives.WriteInt64LittleEndian(record, node.FirstKey);
          record[8] = node.Level;
        }
      }
    }

    BinaryPrimitives.WriteUInt32LittleEndian(summary.AsSpan(8), SummaryMagic);
    BinaryPrimitives.WriteUInt16LittleEndian(summary.AsSpan(12), SummaryHeader);
    BinaryPrimitives.WriteUInt16LittleEndian(summary.AsSpan(14), kind);
    BinaryPrimitives.WriteUInt64LittleEndian(summary.AsSpan(16), log.Sequence);
    BinaryPrimitives.WriteUInt64LittleEndian(summary.AsSpan(24), this.Time);
    BinaryPrimitives.WriteInt64LittleEndian(summary.AsSpan(32), log.Next);
    BinaryPrimitives.WriteInt32LittleEndian(summary.AsSpan(40), log.Blocks(blockSize));
    BinaryPrimitives.WriteInt32LittleEndian(summary.AsSpan(44), log.Parts.Count);
    BinaryPrimitives.WriteInt32LittleEndian(summary.AsSpan(48), log.SummaryBytes);
    BinaryPrimitives.WriteUInt64LittleEndian(summary.AsSpan(56), this.Checkpoint);
    BinaryPrimitives.WriteUInt32LittleEndian(summary.AsSpan(4), Nilfs2Superblock.Crc32Le(this.Geometry.Seed, summary.AsSpan(8, log.SummaryBytes - 8)));
    return summary;
  }

  private Stream? _content;

  private void WriteLog(Stream image, Log log, ushort kind, byte[] superRoot) {
    var blockSize = this.Geometry.BlockSize;
    var summary = this.BuildSummary(log, kind);
    var crc = Nilfs2Superblock.Crc32Le(this.Geometry.Seed, summary.AsSpan(4));
    var buffer = new byte[Math.Max(blockSize, 1 << 18)];
    var filled = 0;
    image.Position = log.Start * blockSize + summary.Length;
    void Send() {
      crc = Nilfs2Superblock.Crc32Le(crc, buffer.AsSpan(0, filled));
      image.Write(buffer, 0, filled);
      filled = 0;
    }
    Span<byte> Next() {
      if (filled == buffer.Length) Send();
      filled += blockSize;
      return buffer.AsSpan(filled - blockSize, blockSize);
    }
    foreach (var (plan, from, count) in log.Parts)
      for (var i = from; i < from + count; ++i) {
        var block = Next();
        if (i >= plan.DataToWrite) plan.Tree.WriteNode(i - plan.DataToWrite, block, plan.Pointers, plan.NodePointers);
        else if (plan.File.Content is { } content) this.ReadContent(content, i, block);
        else plan.File.Changed[plan.Keys[plan.KeyAt(i)]].CopyTo(block);
      }
    if (log.HasSuperRoot) superRoot.CopyTo(Next());
    Send();
    BinaryPrimitives.WriteUInt32LittleEndian(summary, crc);
    image.Position = log.Start * blockSize;
    image.Write(summary);
  }

  /// <summary>Reads the next block of a file; they are asked for in order.</summary>
  private void ReadContent((string Name, long Size, Func<Stream> Open) content, int index, Span<byte> block) {
    if (index == 0) this._content = content.Open();
    var offset = (long)index * block.Length;
    var length = (int)Math.Min(block.Length, content.Size - offset);
    var read = this._content!.ReadAtLeast(block[..length], length, throwOnEndOfStream: false);
    if (read < length) throw new InvalidOperationException($"NILFS2: '{content.Name}' was announced as {content.Size:N0} bytes but only {offset + read:N0} could be read.");
    block[length..].Clear();
    if (offset + length < content.Size) return;
    this._content.Dispose();
    this._content = null;
  }

  // ── what leads to the files ────────────────────────────────────────────

  private (long Block, int At) PlaceOfCheckpoint(ulong number) {
    var size = this.Geometry.CheckpointSize;
    var (block, at) = Math.DivRem((long)number - 1 + (32 + size - 1) / size, this.Geometry.BlockSize / size);
    return (block, (int)at * size);
  }

  /// <summary>Enters the new checkpoint in the counts.</summary>
  private (long Block, int At) OpenCheckpoint() {
    var place = this.PlaceOfCheckpoint(this.Checkpoint);
    var size = this.Geometry.CheckpointSize;
    var header = this._checkpoints.Open(0);
    BinaryPrimitives.WriteUInt64LittleEndian(header, U64(header, 0) + 1);
    var entries = this._checkpoints.Open(place.Block);
    // An entry without a checkpoint says so. Those of this library once did not.
    for (var at = place.Block == 0 ? (32 + size - 1) / size * size : 0; at + size <= entries.Length; at += size)
      if (U64(entries, at + 24) == 0) BinaryPrimitives.WriteUInt32LittleEndian(entries.AsSpan(at), CheckpointIsInvalid);
    return place;
  }

  private void FillCheckpoint(Span<byte> entry, Plan inodes, long written) {
    var size = this.Geometry.CheckpointSize;
    var (block, _) = this.PlaceOfCheckpoint(this.Checkpoint);
    entry.Clear();
    BinaryPrimitives.WriteUInt64LittleEndian(entry[24..], this.Checkpoint);
    BinaryPrimitives.WriteUInt64LittleEndian(entry[32..], this.Time);
    BinaryPrimitives.WriteInt64LittleEndian(entry[40..], written);
    BinaryPrimitives.WriteInt64LittleEndian(entry[48..], this._inodeCount);
    BinaryPrimitives.WriteInt64LittleEndian(entry[56..], this._blockCount);
    this.WriteTableInode(entry[CheckpointInode..], this._volume?.Inodes, inodes);
    if (block == 0) return;
    // The first entry of every block but the first one also counts those in use.
    var entries = this._checkpoints.Open(block);
    var count = 0u;
    for (var at = 0; at + size <= entries.Length; at += size)
      if ((U32(entries, at) & CheckpointIsInvalid) == 0) ++count;
    BinaryPrimitives.WriteUInt32LittleEndian(entries.AsSpan(4), count);
  }

  private void WriteTableInode(Span<byte> inode, Nilfs2Inode? before, Plan plan) {
    if (before != null) {
      before.Bytes.CopyTo(inode);
    } else {
      BinaryPrimitives.WriteUInt64LittleEndian(inode[16..], this.Time);
      BinaryPrimitives.WriteUInt64LittleEndian(inode[24..], this.Time);
      BinaryPrimitives.WriteUInt16LittleEndian(inode[48..], 0x8000);
      BinaryPrimitives.WriteUInt16LittleEndian(inode[50..], 1);
    }
    BinaryPrimitives.WriteUInt64LittleEndian(inode, (ulong)plan.Blocks);
    plan.Tree.WriteMap(inode[InodeMap..], plan.Pointers, plan.NodePointers);
  }

  private byte[] BuildSuperRoot(Plan addresses, Plan checkpoints, Plan usage) {
    var block = this._volume?.SuperRoot.AsSpan().ToArray() ?? new byte[this.Geometry.BlockSize];
    var size = this.Geometry.InodeSize;
    var length = this._volume == null ? SuperRootHeader + 3 * size : BinaryPrimitives.ReadUInt16LittleEndian(block.AsSpan(4));
    BinaryPrimitives.WriteUInt16LittleEndian(block.AsSpan(4), (ushort)length);
    BinaryPrimitives.WriteUInt64LittleEndian(block.AsSpan(8), this.Time);
    this.WriteTableInode(block.AsSpan(SuperRootHeader), this._volume?.Addresses, addresses);
    this.WriteTableInode(block.AsSpan(SuperRootHeader + size), this._volume?.Checkpoints, checkpoints);
    this.WriteTableInode(block.AsSpan(SuperRootHeader + 2 * size), this._volume?.Usage, usage);
    BinaryPrimitives.WriteUInt32LittleEndian(block, Nilfs2Superblock.Crc32Le(this.Geometry.Seed, block.AsSpan(4, length - 4)));
    return block;
  }

  private void WriteSuperblocks(Stream image, Log last, long cleanSegments) {
    var super = this._superblock;
    var before = (long)U64(super, 0x20);
    var length = this._volume == null || this._segments != (long)U64(super, 0x18) ? this.LengthFor(this._segments) : before;
    BinaryPrimitives.WriteInt64LittleEndian(super.AsSpan(0x18), this._segments);
    BinaryPrimitives.WriteInt64LittleEndian(super.AsSpan(0x20), length);
    BinaryPrimitives.WriteUInt64LittleEndian(super.AsSpan(0x38), this.Checkpoint);
    BinaryPrimitives.WriteInt64LittleEndian(super.AsSpan(0x40), last.Start);
    BinaryPrimitives.WriteUInt64LittleEndian(super.AsSpan(0x48), last.Sequence);
    BinaryPrimitives.WriteInt64LittleEndian(super.AsSpan(0x50), cleanSegments * this.Geometry.BlocksPerSegment);
    BinaryPrimitives.WriteUInt64LittleEndian(super.AsSpan(0x68), this.Time);
    Nilfs2Superblock.Seal(super);
    image.Position = Nilfs2Superblock.PrimaryOffset;
    image.Write(super);
    image.Flush();
    image.Position = Nilfs2Superblock.SecondaryOffset(length);
    image.Write(super);
    image.Flush();
  }

  private static uint U32(ReadOnlySpan<byte> bytes, int at) => BinaryPrimitives.ReadUInt32LittleEndian(bytes[at..]);
  private static ulong U64(ReadOnlySpan<byte> bytes, int at) => BinaryPrimitives.ReadUInt64LittleEndian(bytes[at..]);
}
