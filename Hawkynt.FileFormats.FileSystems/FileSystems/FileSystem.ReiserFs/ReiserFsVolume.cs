using System.Buffers.Binary;
using Compression.Core.DiskImage;
using Compression.Registry;

namespace FileSystem.ReiserFs;

/// <summary>One item of a leaf: its key and where its body lies in the leaf.</summary>
internal sealed record ReiserItem(ReiserKey Key, int Version, int Count, long Block, int Location, int Length);

/// <summary>One name in a folder, and the object it names.</summary>
internal readonly record struct ReiserName(string Name, uint DirId, uint ObjectId, uint Offset, bool IsDoubtful);

/// <summary>Blocks that follow one another in a file, on the volume, and in the item that points to them.</summary>
internal readonly record struct ReiserRun(long FileBlock, long Block, int Count, long Pointer);

/// <summary>A file, folder, link or device: everything the tree holds under one key.</summary>
internal sealed class ReiserObject(uint dirId, uint objectId) {
  public uint DirId { get; } = dirId;
  public uint ObjectId { get; } = objectId;
  public ReiserItem? StatItem { get; set; }
  public ReiserStat Stat { get; set; }
  public List<ReiserItem> Body { get; } = [];
  public List<ReiserItem> FolderItems { get; } = [];
  public List<ReiserName> Names { get; } = [];
  public List<ReiserRun> Runs { get; } = [];
  /// <summary>How many folders name this object.</summary>
  public uint Links { get; set; }
  /// <summary>Why the content of the object is in doubt, or null.</summary>
  public string? Problem { get; set; }

  public bool IsFolder => this.Stat.IsFolder;
  public bool IsFile => this.Stat.Kind == 0x8000;
  public bool IsLink => this.Stat.Kind == 0xA000;
}

/// <summary>A path and the object it leads to.</summary>
internal readonly record struct ReiserTreeEntry(string Path, ReiserObject Object);

/// <summary>
/// A ReiserFS volume of format 3.5 or 3.6 as Linux sees it after mounting: with the transactions of
/// the log that were not written to their places yet. ReiserFS has no checksums, so everything it
/// records twice is compared: the block maps with what the tree uses, sizes with items, names with
/// their hashes, link counts with names.
/// </summary>
/// <remarks>
/// Sources: field offsets, constants and hashes from Linux' <c>fs/reiserfs</c> (GPL, used for facts
/// only); behavior checked on volumes of <c>mkreiserfs</c> 3.6.27 that Linux 5.4 filled.
/// </remarks>
internal sealed class ReiserFsVolume : IDisposable {
  private const int MaxPathDepth = 1024;
  private static readonly byte[] DescriptorMagic = "ReIsErLB"u8.ToArray();

  private readonly ImageAccessor _image;
  private readonly Dictionary<long, long> _logged = [];
  private readonly Dictionary<(uint, uint), ReiserObject> _objects = [];
  private readonly List<ReiserTreeEntry> _entries = [];
  private readonly List<(long Block, int Level, List<ReiserItem> Items)> _nodes = [];
  private readonly List<long> _unmarked = [];
  private readonly HashSet<long> _contested = [];
  private readonly Dictionary<uint, bool> _savedLinks = [];
  private readonly byte[][] _used;
  private readonly byte[][] _claimed;
  private ReiserKey? _lastKey;

  public int BlockSize { get; }
  public long BlockCount { get; }
  public long FreeBlocks { get; }
  public long RootBlock { get; }
  public int TreeHeight { get; }
  public uint HashFunction { get; }
  /// <summary>Whether the volume has the format of Linux 2.2: 32-bit sizes, names not padded.</summary>
  public bool IsOldFormat { get; }
  public string Label { get; }
  public long JournalStart { get; }
  public long JournalLength { get; }
  public bool HasJournalDevice { get; }
  /// <summary>How many transactions of the log are not in their places yet.</summary>
  public int PendingTransactions { get; private set; }

  /// <summary>The first thing that is wrong with the volume, or null.</summary>
  public string? Damage { get; private set; }

  public IReadOnlyList<ReiserTreeEntry> Entries => this._entries;
  public IReadOnlyCollection<ReiserObject> Objects => this._objects.Values;
  /// <summary>The nodes of the tree with their level, leaves (level 1) in the order of their keys.</summary>
  public IReadOnlyList<(long Block, int Level, List<ReiserItem> Items)> Nodes => this._nodes;
  public long ImageLength => this._image.Length;
  public long VolumeLength => this.BlockCount * this.BlockSize;
  public int BlocksPerMap => this.BlockSize * 8;
  /// <summary>Superblock and first block map end here.</summary>
  private long FirstFreeBlock => ReiserFsFormat.SuperblockOffset / this.BlockSize + 2;

  /// <exception cref="InvalidDataException">There is no ReiserFS superblock, or one that cannot be.</exception>
  public ReiserFsVolume(Stream stream, bool leaveOpen = true) {
    ArgumentNullException.ThrowIfNull(stream);
    this._image = new ImageAccessor(stream, leaveOpen);
    if (this._image.Length < ReiserFsFormat.SuperblockOffset + ReiserFsFormat.SuperblockSizeV2)
      throw new InvalidDataException("ReiserFS: the image is too short to hold a superblock.");

    var super = this._image.Read(ReiserFsFormat.SuperblockOffset, ReiserFsFormat.SuperblockSizeV2);
    var magic = super.AsSpan(52, 10);
    var is35 = magic.StartsWith("ReIsErFs"u8);
    var ownJournal = magic.StartsWith("ReIsEr3Fs"u8);
    if (!is35 && !ownJournal && !magic.StartsWith("ReIsEr2Fs"u8)) throw new InvalidDataException("ReiserFS: no superblock found.");

    // The log is found with fields that it may hold a newer copy of itself.
    this.BlockSize = BinaryPrimitives.ReadUInt16LittleEndian(super.AsSpan(44));
    if (this.BlockSize is < 512 or > 32768 || !int.IsPow2(this.BlockSize))
      throw new InvalidDataException($"ReiserFS: {this.BlockSize} is no block size.");
    this.BlockCount = U32(super, 0);
    this.JournalStart = U32(super, 12);
    this.HasJournalDevice = U32(super, 16) != 0;
    this.JournalLength = U32(super, 20);
    this.ReadLog(super);
    super = this.Read(ReiserFsFormat.SuperblockOffset / this.BlockSize, ReiserFsFormat.SuperblockOffset % this.BlockSize, ReiserFsFormat.SuperblockSizeV2);

    this.BlockCount = U32(super, 0);
    this.FreeBlocks = U32(super, 4);
    this.RootBlock = U32(super, 8);
    this.HashFunction = U32(super, 64);
    this.TreeHeight = BinaryPrimitives.ReadUInt16LittleEndian(super.AsSpan(68));
    this.IsOldFormat = is35 || ownJournal && BinaryPrimitives.ReadUInt16LittleEndian(super.AsSpan(72)) == 0;
    var label = super.AsSpan(100, 16);
    this.Label = this.IsOldFormat ? "" : ReiserFsFormat.DecodeName(label.IndexOf((byte)0) is >= 0 and var end ? label[..end] : label);

    if (this._image.Length < this.VolumeLength)
      this.Report($"the image ends after {this._image.Length:N0} of {this.VolumeLength:N0} bytes");
    if (BinaryPrimitives.ReadUInt16LittleEndian(super.AsSpan(62)) is not 0 and var state)
      this.Report($"it is marked as inconsistent ({state})");
    if (this.HashFunction > ReiserFsFormat.R5Hash) this.Report($"{this.HashFunction} is no hash function for names");

    var maps = (int)((Math.Min(this.BlockCount, this._image.Length / this.BlockSize) + this.BlocksPerMap - 1) / this.BlocksPerMap);
    this._used = new byte[maps][];
    this._claimed = new byte[maps][];
    for (var i = 0; i < maps; ++i) {
      this._used[i] = this.ReadBlock(this.MapBlock(i));
      this._claimed[i] = new byte[this.BlockSize];
    }

    for (var block = 0L; block < this.FirstFreeBlock; ++block) this.Claim(block);
    for (var i = 1; i < maps; ++i) this.Claim(this.MapBlock(i));
    if (!this.HasJournalDevice)
      for (var block = 0L; block <= Math.Min(this.JournalLength, this._image.Length / this.BlockSize); ++block) this.Claim(this.JournalStart + block);
    if (this._contested.Count > 0 || this._unmarked.Count > 0) this.Report("the log or the block maps lie in places that are free or used otherwise");
    this._contested.Clear();
    this._unmarked.Clear();

    if (this.TreeHeight is < 2 or > ReiserFsFormat.MaxTreeHeight) this.Report($"the tree cannot be {this.TreeHeight} levels high");
    else this.ReadNode(this.RootBlock, this.TreeHeight - 1, null, null);
    foreach (var item in this.Objects) this.ReadObject(item);
    this.ReadFolders();
    this.CheckNumbers();
    this.CompareWithMaps();
  }

  private void Report(string what) => this.Damage ??= what;

  private void Report(ReiserObject item, string what) {
    item.Problem ??= what;
    this.Report(what);
  }

  private static uint U32(ReadOnlySpan<byte> bytes, int at) => BinaryPrimitives.ReadUInt32LittleEndian(bytes[at..]);

  // ── blocks ──────────────────────────────────────────────────────────────

  /// <summary>The block that holds block map <paramref name="index"/>.</summary>
  public long MapBlock(long index) => index == 0 ? this.FirstFreeBlock - 1 : index * this.BlocksPerMap;

  /// <summary>Where a block lies in the image: in the log as long as its newest version is only there.</summary>
  public long OffsetOf(long block) => (this._logged.TryGetValue(block, out var copy) ? copy : block) * this.BlockSize;

  public byte[] ReadBlock(long block) => this._image.Read(this.OffsetOf(block), this.BlockSize);

  private byte[] Read(long block, int at, int length) => this._image.Read(this.OffsetOf(block) + at, length);

  public byte[] ReadBody(ReiserItem item) => this.Read(item.Block, item.Location, item.Length);

  public bool IsUsed(long block) => IsSet(this._used, block, this.BlocksPerMap);

  private bool IsClaimed(long block) => IsSet(this._claimed, block, this.BlocksPerMap);

  private static bool IsSet(byte[][] maps, long block, int perMap)
    => block / perMap < maps.Length && (maps[block / perMap][block % perMap / 8] & 1 << (int)(block % 8)) != 0;

  /// <summary>Notes that a block is in use, and says whether it can be: it exists and nothing else has it.</summary>
  private bool Claim(long block) {
    if (block >= this.BlockCount || (block + 1) * this.BlockSize > this._image.Length || block / this.BlocksPerMap >= this._claimed.Length) return false;
    if (this.IsClaimed(block)) {
      this._contested.Add(block);
      return false;
    }
    this._claimed[block / this.BlocksPerMap][block % this.BlocksPerMap / 8] |= (byte)(1 << (int)(block % 8));
    if (!this.IsUsed(block)) this._unmarked.Add(block);
    return true;
  }

  // ── log ─────────────────────────────────────────────────────────────────

  /// <summary>
  /// Finds the transactions Linux would write to their places when it mounts the volume. The header
  /// behind the log names the last one that needs no replay and where the next one starts. Each is a
  /// descriptor, the new blocks, and a commit block that repeats number and length; the numbers of the
  /// blocks are in the descriptor and, where that is full, in the commit block. The log is a ring.
  /// </summary>
  private void ReadLog(ReadOnlySpan<byte> super) {
    if (this.HasJournalDevice) return;
    var size = this.JournalLength;
    if (size == 0 || this.JournalStart < this.FirstFreeBlock || this.JournalStart + size >= Math.Min(this.BlockCount, this._image.Length / this.BlockSize)) {
      this.Report("the log does not lie inside the volume");
      return;
    }
    var header = this._image.Read((this.JournalStart + size) * this.BlockSize, 44);
    if (!header.AsSpan(12, 12).SequenceEqual(super.Slice(12, 12)) || !header.AsSpan(28, 4).SequenceEqual(super.Slice(28, 4))) {
      this.Report("the log does not belong to this volume");
      return;
    }

    var longest = Math.Min(U32(super, 24), 2 * ((this.BlockSize - 24) / 4));
    var (lastDone, start, mount) = (U32(header, 0), (long)U32(header, 4), U32(header, 8));
    var next = lastDone + 1;
    if (start >= size || lastDone == 0) {
      // Never written since it was made, or not to be trusted: the oldest transaction of the last mount.
      (start, next, mount) = this.FindOldest(size, longest);
      if (start < 0) return;
    }

    var first = start;
    while (this.ReadTransaction(start, size, longest) is { } t && t.Mount == mount && t.Id >= next) {
      var half = (this.BlockSize - 24) / 4;
      for (var i = 0; i < t.Length; ++i) {
        var target = i < half ? U32(t.Descriptor, 12 + i * 4) : U32(t.Commit, 8 + (i - half) * 4);
        if (target >= this.BlockCount || target >= this.JournalStart && target <= this.JournalStart + size) {
          this.Report($"the log has a block for place {target}, which cannot be");
          return;
        }
        this._logged[target] = this.JournalStart + (start + 1 + i) % size;
      }
      ++this.PendingTransactions;
      next = t.Id + 1;
      start = (start + t.Length + 2) % size;
      if (start == first) break;
    }
  }

  private (uint Id, int Length, uint Mount, byte[] Descriptor, byte[] Commit)? ReadTransaction(long at, long size, long longest) {
    var descriptor = this._image.Read((this.JournalStart + at) * this.BlockSize, this.BlockSize);
    if (!descriptor.AsSpan(this.BlockSize - 12, 8).SequenceEqual(DescriptorMagic)) return null;
    var length = U32(descriptor, 4);
    if (length == 0 || length > longest) return null;
    var commit = this._image.Read((this.JournalStart + (at + length + 1) % size) * this.BlockSize, this.BlockSize);
    return commit.AsSpan(0, 8).SequenceEqual(descriptor.AsSpan(0, 8)) ? (U32(descriptor, 0), (int)length, U32(descriptor, 8), descriptor, commit) : null;
  }

  private (long Start, uint Id, uint Mount) FindOldest(long size, long longest) {
    var found = (Start: -1L, Id: 0u, Mount: 0u);
    for (var at = 0L; at < size;) {
      if (this.ReadTransaction(at, size, longest) is not { } t) {
        ++at;
        continue;
      }
      if (found.Start < 0 || t.Mount > found.Mount || t.Mount == found.Mount && t.Id < found.Id) found = (at, t.Id, t.Mount);
      at += t.Length + 2;
    }
    return found;
  }

  // ── tree ────────────────────────────────────────────────────────────────

  /// <summary>Reads a node and what lies below it. Its keys have to lie from <paramref name="low"/> up to, not including, <paramref name="high"/>.</summary>
  /// <returns>How many bytes of the node are in use, which its parent records too.</returns>
  private int ReadNode(long block, int level, ReiserKey? low, ReiserKey? high) {
    if (block == 0 || !this.Claim(block)) {
      this.Report($"block {block} cannot be a node of the tree");
      return -1;
    }
    var node = this.ReadBlock(block);
    var count = BinaryPrimitives.ReadUInt16LittleEndian(node.AsSpan(2));
    var free = BinaryPrimitives.ReadUInt16LittleEndian(node.AsSpan(4));
    if (BinaryPrimitives.ReadUInt16LittleEndian(node) != level) {
      this.Report($"block {block} is no node of level {level}");
      return -1;
    }
    return level == 1 ? this.ReadLeaf(block, node, count, free, low, high) : this.ReadInner(block, node, level, count, free, low, high);
  }

  private int ReadInner(long block, byte[] node, int level, int count, int free, ReiserKey? low, ReiserKey? high) {
    var used = count * ReiserKey.Size + (count + 1) * ReiserFsFormat.ChildSize;
    if (count == 0 || used > this.BlockSize - ReiserFsFormat.NodeHeadSize) {
      this.Report($"block {block} is no node of the tree");
      return -1;
    }
    this._nodes.Add((block, level, []));
    var left = low;
    for (var i = 0; i <= count; ++i) {
      ReiserKey? right = i < count ? ReiserKey.Parse(node.AsSpan(ReiserFsFormat.NodeHeadSize + i * ReiserKey.Size)) : high;
      if (left is { } l && right is { } r && l.CompareTo(r) >= 0) this.Report($"the keys in block {block} are out of order");
      var child = node.AsSpan(ReiserFsFormat.NodeHeadSize + count * ReiserKey.Size + i * ReiserFsFormat.ChildSize);
      var filled = this.ReadNode(U32(child, 0), level - 1, left, right);
      if (filled >= 0 && filled != BinaryPrimitives.ReadUInt16LittleEndian(child[4..])) this.Report($"block {block} does not say how full its nodes are");
      left = right;
    }
    return used;
  }

  private int ReadLeaf(long block, byte[] node, int count, int free, ReiserKey? low, ReiserKey? high) {
    var items = new List<ReiserItem>();
    this._nodes.Add((block, 1, items));
    var end = this.BlockSize;
    for (var i = 0; i < count; ++i) {
      var at = ReiserFsFormat.NodeHeadSize + i * ReiserFsFormat.ItemHeadSize;
      if (at + ReiserFsFormat.ItemHeadSize > end) {
        this.Report($"block {block} has more items than fit");
        return -1;
      }
      var head = node.AsSpan(at, ReiserFsFormat.ItemHeadSize);
      var length = BinaryPrimitives.ReadUInt16LittleEndian(head[18..]);
      var location = BinaryPrimitives.ReadUInt16LittleEndian(head[20..]);
      var version = BinaryPrimitives.ReadUInt16LittleEndian(head[22..]) & 0x7FFF; // the highest bit is used by reiserfsck
      if (location + length != end || location < ReiserFsFormat.NodeHeadSize + count * ReiserFsFormat.ItemHeadSize || length == 0 || version > 1) {
        // Where one item lies depends on the one before it, so the rest is in doubt too.
        this.Report($"item {i} of block {block} does not lie where it should");
        return -1;
      }
      end = location;
      var item = new ReiserItem(ReiserKey.Parse(head, version), version, BinaryPrimitives.ReadUInt16LittleEndian(head[16..]), block, location, length);
      if (low is { } l && item.Key.CompareTo(l) < 0 || high is { } h && item.Key.CompareTo(h) >= 0 || this._lastKey is { } last && item.Key.CompareTo(last) <= 0) {
        this.Report($"the keys in block {block} are out of order");
        continue;
      }
      this._lastKey = item.Key;
      items.Add(item);
      this.Sort(item);
    }
    var used = this.BlockSize - end + count * ReiserFsFormat.ItemHeadSize;
    if (used + free != this.BlockSize - ReiserFsFormat.NodeHeadSize) this.Report($"block {block} does not say how full it is");
    return used;
  }

  private void Sort(ReiserItem item) {
    var key = item.Key;
    if (key.DirId == ReiserFsFormat.SavedLinkDirId) {
      // A file that was to be deleted, or only to be cut.
      this._savedLinks[key.ObjectId] = this._savedLinks.GetValueOrDefault(key.ObjectId) | key.Type == ReiserItemType.Direct;
      return;
    }
    if (!this._objects.TryGetValue((key.DirId, key.ObjectId), out var owner)) this._objects.Add((key.DirId, key.ObjectId), owner = new(key.DirId, key.ObjectId));
    switch (key.Type) {
      case ReiserItemType.StatData: owner.StatItem = item; break;
      case ReiserItemType.Folder: owner.FolderItems.Add(item); break;
      case ReiserItemType.Direct or ReiserItemType.Indirect: owner.Body.Add(item); break;
      default: this.Report(owner, $"object {key.ObjectId} has an item of an unknown kind"); break;
    }
  }

  // ── objects ─────────────────────────────────────────────────────────────

  private void ReadObject(ReiserObject item) {
    var name = $"object {item.ObjectId}";
    if (item is { DirId: ReiserFsFormat.RootDirId, ObjectId: ReiserFsFormat.BadBlocksObjectId }) {
      this.ReadRuns(item, name);
      return;
    }
    if (item.StatItem is not { } stat || stat.Length != (stat.Version == 0 ? ReiserStat.SizeV1 : ReiserStat.SizeV2)) {
      this.ReadRuns(item, name);
      this.Report(item, $"{name} has no record of its own");
      return;
    }
    item.Stat = ReiserStat.Parse(this.ReadBody(stat));
    if (item.Stat.Kind is not (0x1000 or 0x2000 or 0x4000 or 0x6000 or 0x8000 or 0xA000 or 0xC000)) this.Report(item, $"{name} is of no known kind");
    if (item.IsFolder != item.FolderItems.Count > 0 || item.IsFolder && item.Body.Count > 0) this.Report(item, $"{name} has items that are not of its kind");
    if (item.IsFolder) this.ReadNames(item, name);

    var covered = this.ReadRuns(item, name);
    if (!item.IsFile && !item.IsLink) {
      if (item.Body.Count > 0) this.Report(item, $"{name} has items that are not of its kind");
      return;
    }
    // Only the last piece may be longer than what the file needs of it; a tail is filled up to 8 bytes.
    var slack = item.Body is [.., var tail] ? tail.Key.Type == ReiserItemType.Indirect ? this.BlockSize : 8 : 1;
    if (item.Stat.Size < 0 || item.Stat.Size > covered || item.Stat.Size <= covered - slack && !this.IsBeingCut(item))
      this.Report(item, $"{name} has {item.Stat.Size:N0} bytes, but its items hold {covered:N0}");
  }

  private bool IsBeingCut(ReiserObject item) => this._savedLinks.ContainsKey(item.ObjectId);

  /// <summary>Notes the blocks of an object, and returns how many bytes its items cover without a gap.</summary>
  private long ReadRuns(ReiserObject item, string name) {
    var covered = 0L;
    foreach (var part in item.Body) {
      if (part.Key.Offset != (ulong)covered + 1) {
        this.Report(item, $"{name} has a gap between its items");
        covered = (long)part.Key.Offset - 1;
      }
      if (part.Key.Type == ReiserItemType.Direct) {
        covered += part.Length;
        continue;
      }
      if (part.Length % 4 != 0 || covered % this.BlockSize != 0) this.Report(item, $"{name} has an item with half a pointer");
      var pointers = this.ReadBody(part);
      for (var i = 0; i + 4 <= pointers.Length; i += 4, covered += this.BlockSize) {
        var block = (long)U32(pointers, i);
        if (block == 0) continue;
        if (!this.Claim(block)) this.Report(item, $"{name} points to block {block}, which is not its own");
        if (item.Runs is [.., var run] && run.Block + run.Count == block && run.FileBlock + run.Count == covered / this.BlockSize && run.Pointer + run.Count * 4L == this.OffsetOf(part.Block) + part.Location + i)
          item.Runs[^1] = run with { Count = run.Count + 1 };
        else
          item.Runs.Add(new(covered / this.BlockSize, block, 1, this.OffsetOf(part.Block) + part.Location + i));
      }
    }
    return covered;
  }

  /// <summary>Reads the names of a folder. They are sorted by their hashes and lie backwards from the end of each item.</summary>
  private void ReadNames(ReiserObject folder, string name) {
    var (size, last) = (0L, 0u);
    foreach (var item in folder.FolderItems) {
      size += item.Length;
      var body = this.ReadBody(item);
      if (item.Count == 0 || item.Count * ReiserFsFormat.EntryHeadSize > body.Length || U32(body, 0) != item.Key.Offset) {
        this.Report(folder, $"{name} has names that cannot be read");
        continue;
      }
      var end = body.Length;
      for (var i = 0; i < item.Count; ++i) {
        var head = body.AsSpan(i * ReiserFsFormat.EntryHeadSize, ReiserFsFormat.EntryHeadSize);
        var offset = U32(head, 0);
        var location = BinaryPrimitives.ReadUInt16LittleEndian(head[12..]);
        if (location >= end || location < item.Count * ReiserFsFormat.EntryHeadSize || offset <= last) {
          this.Report(folder, $"{name} has names that cannot be read");
          break;
        }
        var bytes = body.AsSpan(location, end - location);
        if (bytes.IndexOf((byte)0) is >= 0 and var zero) bytes = bytes[..zero];
        (end, last) = (location, offset);
        var text = ReiserFsFormat.DecodeName(bytes);
        var special = offset switch { 1 => ".", 2 => "..", _ => null };
        var sound = special != null ? text == special
          : text is not ("" or "." or "..") && !bytes.Contains((byte)'/') && bytes.Length <= ReiserFsFormat.MaxNameLength
            && (this.HashFunction == 0 || ReiserFsFormat.HashOf(bytes, this.HashFunction) == (offset & 0x7FFFFF80))
            && (BinaryPrimitives.ReadUInt16LittleEndian(head[14..]) & ReiserFsFormat.EntryVisible) != 0;
        if (!sound) this.Report($"{name} has the name '{text}', which does not belong where it stands");
        folder.Names.Add(new(text, U32(head, 4), U32(head, 8), offset, !sound));
      }
    }
    if (size != folder.Stat.Size) this.Report($"{name} has {folder.Stat.Size:N0} bytes, but its items hold {size:N0}");
  }

  // ── folders ─────────────────────────────────────────────────────────────

  private void ReadFolders() {
    if (!this._objects.TryGetValue((ReiserFsFormat.RootDirId, ReiserFsFormat.RootObjectId), out var root) || root.StatItem == null) {
      this.Report("the root folder is missing");
      return;
    }
    var open = new Stack<(ReiserObject Folder, ReiserObject? Parent, string Path, bool Hidden, int Depth)>();
    var children = new Dictionary<ReiserObject, uint>();
    open.Push((root, null, "", false, 0));
    root.Links = 1;
    while (open.TryPop(out var at)) {
      children.TryAdd(at.Folder, 0);
      this.CheckOwnNames(at.Folder, at.Parent);
      var inside = new List<(ReiserObject, ReiserObject?, string, bool, int)>();
      foreach (var name in at.Folder.Names) {
        if (name.Offset is 1 or 2) continue;
        var path = at.Path.Length == 0 ? name.Name : $"{at.Path}/{name.Name}";
        if (!this._objects.TryGetValue((name.DirId, name.ObjectId), out var target) || target.StatItem == null) {
          this.Report($"'{path}' leads to nothing");
          continue;
        }
        // Linux shows neither the attributes nor the folder they are in.
        var hidden = at.Hidden || at.Parent == null && name.Name == ReiserFsFormat.AttributeFolder;
        ++target.Links;
        if (target.IsFolder) {
          ++children[at.Folder];
          if (target.Links > 1 || target == root || at.Depth >= MaxPathDepth) {
            this.Report($"the folder '{path}' has a second name");
            continue;
          }
          inside.Add((target, at.Folder, path, hidden, at.Depth + 1));
        }
        if (name.IsDoubtful) target.Problem ??= $"'{path}' has a name that does not belong where it stands";
        if (!hidden) this._entries.Add(new(path, target));
      }
      for (var i = inside.Count - 1; i >= 0; --i) open.Push(inside[i]);
    }

    foreach (var item in this._objects.Values) {
      if (item is { DirId: ReiserFsFormat.RootDirId, ObjectId: ReiserFsFormat.BadBlocksObjectId }) continue;
      if (item.Links == 0) {
        if (!this._savedLinks.GetValueOrDefault(item.ObjectId)) this.Report($"object {item.ObjectId} has no name");
      } else if (item.IsFolder) {
        // One that holds too many folders to count them has 1; mkreiserfs gives the root one too many.
        var expected = 2 + children.GetValueOrDefault(item);
        if (item.Stat.Links != 1 && item.Stat.Links != expected && !(item == root && item.Stat.Links == expected + 1))
          this.Report($"folder {item.ObjectId} counts {item.Stat.Links} links, but has {expected}");
      } else if (item.Links > item.Stat.Links) this.Report(item, $"object {item.ObjectId} has {item.Links} names, but counts {item.Stat.Links}; one may mean another object");
      else if (item.Links < item.Stat.Links) this.Report($"object {item.ObjectId} counts {item.Stat.Links} names, but has {item.Links}");
    }
  }

  private void CheckOwnNames(ReiserObject folder, ReiserObject? parent) {
    if (folder.Names is not [{ Offset: 1 } self, { Offset: 2 } up, ..] || (self.DirId, self.ObjectId) != (folder.DirId, folder.ObjectId)
        || (up.DirId, up.ObjectId) != (parent == null ? (0u, ReiserFsFormat.RootDirId) : (parent.DirId, parent.ObjectId)))
      this.Report($"folder {folder.ObjectId} does not know its place");
  }

  /// <summary>
  /// Behind the superblock stands, in turn, the first object number in use and the first one free
  /// again. One that counts as free would be given to the next new file.
  /// </summary>
  private void CheckNumbers() {
    var at = ReiserFsFormat.SuperblockOffset % this.BlockSize;
    var block = this.ReadBlock(ReiserFsFormat.SuperblockOffset / this.BlockSize).AsSpan(at);
    var count = BinaryPrimitives.ReadUInt16LittleEndian(block[48..]);
    var list = block[(this.IsOldFormat ? ReiserFsFormat.SuperblockSizeV1 : ReiserFsFormat.SuperblockSizeV2)..];
    var numbers = new uint[count * 4 <= list.Length ? count : 0];
    for (var i = 0; i < numbers.Length; ++i) numbers[i] = U32(list, i * 4);
    var sorted = numbers.Length >= 2 && numbers.Length % 2 == 0;
    for (var i = 1; i < numbers.Length; ++i) sorted &= numbers[i] > numbers[i - 1];
    if (!sorted) {
      this.Report("the list of object numbers cannot be read");
      return;
    }
    foreach (var item in this._objects.Values) {
      if (item.ObjectId == ReiserFsFormat.BadBlocksObjectId) continue;
      var index = Array.BinarySearch(numbers, item.ObjectId);
      if ((index >= 0 ? index : ~index - 1) % 2 == 0) continue;
      this.Report($"the number of object {item.ObjectId} counts as free");
      return;
    }
  }

  // ── block maps ──────────────────────────────────────────────────────────

  private void CompareWithMaps() {
    var (free, lost, behind) = (0L, 0L, false);
    var end = Math.Min(this.BlockCount, (long)this._used.Length * this.BlocksPerMap);
    for (var map = 0; map < this._used.Length; ++map) {
      var bits = (int)Math.Min(this.BlocksPerMap, end - (long)map * this.BlocksPerMap);
      for (var i = 0; i < (bits + 7) / 8; ++i) {
        var mask = i < bits / 8 ? 0xFF : (1 << bits % 8) - 1;
        free += int.PopCount(~this._used[map][i] & mask);
        lost += int.PopCount(this._used[map][i] & ~this._claimed[map][i] & mask);
      }
      for (var i = bits; i < this.BlocksPerMap; ++i) behind |= (this._used[map][i / 8] & 1 << i % 8) == 0;
    }

    // Two that have the same block: nothing tells which one is right. The same goes for a block that
    // counts as free, as long as another one counts as used that nobody has: a pointer may be wrong.
    var doubtful = lost > 0 ? this._unmarked.Concat(this._contested).ToHashSet() : this._contested;
    if (doubtful.Count > 0)
      foreach (var item in this._objects.Values)
        if (item.Runs.Exists(r => Enumerable.Range(0, r.Count).Any(i => doubtful.Contains(r.Block + i))))
          this.Report(item, $"object {item.ObjectId} has blocks that may not be its own");

    if (this._unmarked.Count > 0) this.Report($"block {this._unmarked[0]} is in use, but counts as free");
    if (lost > 0) this.Report($"{lost:N0} blocks count as used, but nothing uses them");
    if (behind) this.Report("blocks behind the end count as free");
    if (free != this.FreeBlocks) this.Report($"the superblock counts {this.FreeBlocks:N0} free blocks, the block maps {free:N0}");
  }

  // ── content ─────────────────────────────────────────────────────────────

  public static void RequireSound(string path, ReiserObject item) {
    if (item.Problem is { } problem) throw new InvalidDataException($"ReiserFS: '{path}' is damaged: {problem}.");
  }

  /// <summary>Writes a file or the target of a link; devices and pipes have no content.</summary>
  public long CopyTo(ReiserObject item, Stream destination) {
    if (!item.IsFile && !item.IsLink) return 0;
    var hole = new byte[this.BlockSize];
    var left = item.Stat.Size;
    foreach (var part in item.Body) {
      if (left <= 0) break;
      if (part.Key.Type == ReiserItemType.Direct) {
        var take = (int)Math.Min(part.Length, left);
        destination.Write(this.Read(part.Block, part.Location, take));
        left -= take;
        continue;
      }
      var pointers = this.ReadBody(part);
      for (var i = 0; i + 4 <= pointers.Length && left > 0; i += 4) {
        var take = (int)Math.Min(this.BlockSize, left);
        if (U32(pointers, i) is not 0 and var block) this._image.CopyTo(this.OffsetOf(block), destination, take);
        else destination.Write(hole, 0, take);
        left -= take;
      }
    }
    return item.Stat.Size - left;
  }

  // ── layout ──────────────────────────────────────────────────────────────

  public List<DefragBlockInfo> Layout() {
    long size = this.BlockSize;
    var result = new List<DefragBlockInfo> { new(0, this.FirstFreeBlock * size, DefragBlockKind.MetadataReserved, "boot blocks, superblock and block map") };
    for (var i = 1; i < this._used.Length; ++i) result.Add(new(this.MapBlock(i) * size, size, DefragBlockKind.MetadataReserved, "block map"));
    if (!this.HasJournalDevice) result.Add(new(this.JournalStart * size, (this.JournalLength + 1) * size, DefragBlockKind.MetadataReserved, "log"));
    foreach (var node in this._nodes) result.Add(new(node.Block * size, size, DefragBlockKind.MetadataReserved, "tree"));

    var paths = this.Paths();
    foreach (var item in this._objects.Values)
      foreach (var run in item.Runs)
        result.Add(paths.TryGetValue(item, out var path)
          ? new(run.Block * size, run.Count * size, DefragBlockKind.Used, path)
          : new(run.Block * size, run.Count * size, DefragBlockKind.MetadataReserved, $"object {item.ObjectId}"));

    var end = Math.Min(this.BlockCount, (long)this._used.Length * this.BlocksPerMap);
    for (var block = this.FirstFreeBlock; block < end;) {
      var (claimed, used) = (this.IsClaimed(block), this.IsUsed(block));
      var from = block++;
      while (block < end && this.IsClaimed(block) == claimed && this.IsUsed(block) == used) ++block;
      if (!claimed) result.Add(new(from * size, (block - from) * size, used ? DefragBlockKind.MetadataReserved : DefragBlockKind.Free));
    }

    // What lies behind the volume is not its own.
    if (this._image.Length > this.VolumeLength)
      result.Add(new(this.VolumeLength, this._image.Length - this.VolumeLength, DefragBlockKind.MetadataReserved, "behind the volume"));
    return result;
  }

  /// <summary>The first path of every object that Linux shows.</summary>
  public Dictionary<ReiserObject, string> Paths() {
    var paths = new Dictionary<ReiserObject, string>();
    foreach (var (path, item) in this._entries) paths.TryAdd(item, path);
    return paths;
  }

  /// <summary>Where the volume holds something that nobody can read any more.</summary>
  /// <param name="tails">Whether what lies between the end of a file and that of its last block counts.</param>
  /// <param name="deleted">Whether free space in the nodes of the tree and the finished transactions of the log count: both keep old names and small files.</param>
  public IEnumerable<(long Offset, long Length)> Unused(bool tails, bool deleted) {
    foreach (var extent in this.Layout())
      if (extent.Kind == DefragBlockKind.Free) yield return (extent.Offset, extent.Length);

    if (tails)
      foreach (var item in this._objects.Values)
        if (item.IsFile && item.Runs is [.., var last] && (last.FileBlock + last.Count) * this.BlockSize is var end && end > item.Stat.Size && end - item.Stat.Size < this.BlockSize)
          yield return ((last.Block + last.Count) * this.BlockSize - (end - item.Stat.Size), end - item.Stat.Size);

    if (!deleted) yield break;
    foreach (var (block, level, _) in this._nodes) {
      var node = this.ReadBlock(block);
      var count = BinaryPrimitives.ReadUInt16LittleEndian(node.AsSpan(2));
      if (level == 1) yield return (this.OffsetOf(block) + ReiserFsFormat.NodeHeadSize + count * ReiserFsFormat.ItemHeadSize, BinaryPrimitives.ReadUInt16LittleEndian(node.AsSpan(4)));
      else if (ReiserFsFormat.NodeHeadSize + count * ReiserKey.Size + (count + 1) * ReiserFsFormat.ChildSize is var used) yield return (this.OffsetOf(block) + used, this.BlockSize - used);
    }
    if (!this.HasJournalDevice) yield return (this.JournalStart * this.BlockSize, this.JournalLength * this.BlockSize);
  }

  // ── rebuilding ──────────────────────────────────────────────────────────

  /// <summary>What a volume that is laid out anew from names and contents would lose, or null.</summary>
  public string? LostByRebuilding() {
    foreach (var (path, item) in this._entries)
      if (!item.IsFile && !item.IsFolder) return $"'{path}' is a link or a device";
    foreach (var item in this._objects.Values) {
      if (item.Links == 0 || item.DirId == ReiserFsFormat.RootDirId && item.ObjectId != ReiserFsFormat.RootObjectId) return "it has objects without a name";
      if (!item.IsFolder && item.Links > 1) return "it has files with several names";
      if (item.Stat.Uid != 0 || item.Stat.Gid != 0 || item.Stat.Mode != (item.IsFolder ? ReiserStat.FolderMode : ReiserStat.FileMode)) return "its files have owners or rights";
    }
    return this._objects.GetValueOrDefault((ReiserFsFormat.RootDirId, ReiserFsFormat.RootObjectId))?.Names.Exists(n => n.Name == ReiserFsFormat.AttributeFolder) == true ? "its files have attributes" : null;
  }

  public void Dispose() => this._image.Dispose();
}
