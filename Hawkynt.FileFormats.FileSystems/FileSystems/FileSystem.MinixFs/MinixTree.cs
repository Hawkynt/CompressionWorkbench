using System.Buffers.Binary;
using System.Collections;
using Compression.Core.DiskImage;
using Compression.Registry;

namespace FileSystem.MinixFs;

/// <summary>Zones that lie one behind the other, both on the volume and in the file, and whose pointers do too.</summary>
internal readonly record struct MinixRun(uint Zone, int Count, long Pointer, long Block);

/// <summary>An inode with the zones it names, and why its content cannot be trusted.</summary>
internal sealed class MinixNode(MinixMountedInode inode) {
  public MinixMountedInode Inode { get; } = inode;
  public List<MinixRun> Runs { get; } = [];
  public List<uint> PointerZones { get; } = [];
  public bool HasHoles { get; set; }
  public int Names { get; set; }
  public string? Problem { get; set; }
  public bool IsDirectory => this.Inode.Kind == FilesystemNodeKind.Directory;
}

/// <summary>A name in the tree.</summary>
internal sealed record MinixTreeEntry(string Path, MinixNode Node);

/// <summary>
/// The files, folders and zones of a MINIX volume of any version, checked against each other.
/// </summary>
/// <remarks>
/// MINIX has no checksums. What it has is said twice: the zones of a file also in the zone bitmap,
/// its inode also in the inode bitmap, the number of its names also in the inode. The rules are
/// those of <c>fsck.minix</c>. A file that does not agree is not given out, because nothing tells
/// which of the two is wrong.
/// </remarks>
internal sealed class MinixTree : IDisposable {
  private const uint RootInode = 1;

  private readonly ImageAccessor _image;
  private readonly Dictionary<uint, MinixNode> _nodes = [];
  private readonly List<MinixTreeEntry> _entries = [];
  private readonly BitArray _claimed;
  private readonly HashSet<uint> _contested = [];
  private readonly HashSet<uint> _unmarked = [];
  private readonly byte[] _zoneBitmap;
  private readonly byte[] _inodeBitmap;

  public MinixTree(Stream image) {
    ArgumentNullException.ThrowIfNull(image);
    if (!image.CanSeek) {
      var copy = new MemoryStream();
      image.CopyTo(copy);
      image = copy;
    }

    this.Geometry = MinixMountedGeometry.Parse(image, requireWhole: false);
    this._image = new ImageAccessor(image);
    if (this._image.Length < this.Geometry.VolumeLength)
      this.Report($"the image ends after {this._image.Length:N0} of {this.Geometry.VolumeLength:N0} bytes");
    if (this._image.Length < (long)this.Geometry.FirstDataZone * this.Geometry.BlockSize)
      throw new InvalidDataException("MINIX: the image ends before the first file.");

    this._inodeBitmap = this._image.Read(this.Geometry.InodeBitmapOffset, this.Geometry.InodeBitmapBlocks * this.Geometry.BlockSize);
    this._zoneBitmap = this._image.Read(this.Geometry.ZoneBitmapOffset, this.Geometry.ZoneBitmapBlocks * this.Geometry.BlockSize);
    if (this.Geometry.ZoneCount > int.MaxValue) throw new NotSupportedException($"MINIX: volumes of {this.Geometry.ZoneCount:N0} blocks are not supported.");
    this._claimed = new BitArray((int)(this.Geometry.ZoneCount - this.Geometry.FirstDataZone));
    this.ReadTree();
    this.ReadNamelessInodes();
    this.Judge();
  }

  public MinixMountedGeometry Geometry { get; }

  /// <summary>Every name but the root, a folder before what it holds.</summary>
  public IReadOnlyList<MinixTreeEntry> Entries => this._entries;

  /// <summary>The first thing that is wrong with the volume, or null.</summary>
  public string? Damage { get; private set; }

  private MinixNode Root => this._nodes[RootInode];

  private void Report(string damage) => this.Damage ??= damage;

  private static bool IsSet(byte[] bitmap, uint bit) => (bitmap[bit / 8] & (1 << (int)(bit % 8))) != 0;

  private bool IsMarked(uint zone) => IsSet(this._zoneBitmap, zone - this.Geometry.FirstDataZone + 1);

  // ── folders ─────────────────────────────────────────────────────────────

  private void ReadTree() {
    var root = this.ReadNode(RootInode);
    if (!root.IsDirectory) throw new InvalidDataException("MINIX: the root inode is not a folder.");

    var pending = new Stack<(string Prefix, uint Inode, IReadOnlyList<(uint Inode, string Name)> Names, int Next)>();
    pending.Push(("", RootInode, this.ReadFolder(root, RootInode, "the root folder"), 0));
    while (pending.TryPop(out var folder)) {
      for (var i = folder.Next; i < folder.Names.Count; ++i) {
        var (number, name) = folder.Names[i];
        var path = folder.Prefix + name;
        if (number > this.Geometry.InodeCount) {
          this.Report($"'{path}' names inode {number}, which does not exist");
          continue;
        }
        var known = this._nodes.ContainsKey(number);
        var node = this.ReadNode(number);
        ++node.Names;
        if (node.IsDirectory && known) {
          this.Report($"the folder '{path}' has more than one place in the tree");
          continue;
        }
        this._entries.Add(new MinixTreeEntry(path, node));
        if (!node.IsDirectory) continue;

        pending.Push(folder with { Next = i + 1 });
        pending.Push((path + "/", number, this.ReadFolder(node, folder.Inode, $"the folder '{path}'"), 0));
        break;
      }
    }
  }

  /// <summary>The names in a folder but its own two, which are checked here. Without a parent any is right.</summary>
  private List<(uint Inode, string Name)> ReadFolder(MinixNode folder, uint? parent, string what) {
    var names = new List<(uint, string)>();
    var entrySize = this.Geometry.DirectoryEntrySize;
    var held = folder.Runs.Sum(r => (long)r.Count) * this.Geometry.BlockSize;
    if (folder.Problem != null || folder.HasHoles || folder.Inode.Size > held || folder.Inode.Size % entrySize != 0 || held > int.MaxValue) {
      folder.Problem ??= "it has gaps or an impossible length";
      if (held > int.MaxValue) return names;
    }

    var content = new byte[Math.Min(held, folder.Inode.Size)];
    this.Read(folder, 0, content);
    var seen = new HashSet<string>(StringComparer.Ordinal);
    for (var at = 0; at + entrySize <= content.Length; at += entrySize) {
      var record = content.AsSpan(at, entrySize);
      var inode = this.Geometry.DirectoryInodeSize == 2 ? BinaryPrimitives.ReadUInt16LittleEndian(record) : BinaryPrimitives.ReadUInt32LittleEndian(record);
      var name = MinixName.Decode(record[this.Geometry.DirectoryInodeSize..]);
      if (at < 2 * entrySize) {
        var (wantedName, wantedInode) = at == 0 ? (".", folder.Inode.Number) : ("..", parent ?? inode);
        if (name != wantedName || inode != wantedInode || inode == 0 || inode > this.Geometry.InodeCount) {
          folder.Problem ??= $"its entry '{wantedName}' is missing or wrong";
          // The names of another folder do not belong here.
          if (at == 0 && name == ".") break;
        } else {
          ++this.ReadNode(inode).Names;
          continue;
        }
      }
      if (inode == 0) continue;
      if (name is "" or "." or ".." || name.Contains('/')) folder.Problem ??= "it holds an impossible name";
      else if (!seen.Add(name)) folder.Problem ??= $"it holds '{name}' twice";
      else names.Add((inode, name));
    }
    if (content.Length < 2 * entrySize) folder.Problem ??= "it is too short";
    if (folder.Problem != null) this.Report($"{what}: {folder.Problem}");
    return names;
  }

  // ── inodes and zones ────────────────────────────────────────────────────

  private MinixNode ReadNode(uint number) {
    if (this._nodes.TryGetValue(number, out var known)) return known;
    var at = this.Geometry.InodeTableOffset + (long)(number - 1) * this.Geometry.InodeSize;
    var node = new MinixNode(new MinixMountedInode(number, this.Geometry, this._image.Read(at, this.Geometry.InodeSize)));
    this._nodes.Add(number, node);
    if (!IsSet(this._inodeBitmap, number)) node.Problem = $"its inode {number} is marked as free";

    var inode = node.Inode;
    if (inode.Kind == FilesystemNodeKind.Unknown) {
      node.Problem ??= $"its inode {number} has no known type";
      return node;
    }

    var fieldsAt = at + (this.Geometry.Version == MinixMountedVersion.V1 ? 14 : 24);
    if (!inode.HasZones) {
      // A device keeps its number in the first pointer; nothing else of it is in use.
      var first = inode.Kind is FilesystemNodeKind.CharacterDevice or FilesystemNodeKind.BlockDevice ? 1 : 0;
      for (var slot = first; slot < this.Geometry.PointerSlots; ++slot)
        if (inode.GetZone(slot) != 0) node.Problem ??= "it is no file, but names blocks";
      if (inode.Size != 0) node.Problem ??= "it is no file, but has a length";
      return node;
    }

    var block = 0L;
    for (var slot = 0; slot < this.Geometry.PointerSlots; ++slot)
      this.Follow(node, inode.GetZone(slot), Math.Max(0, slot - MinixMountedGeometry.DirectZoneCount + 1), ref block, fieldsAt + slot * this.Geometry.PointerSize);
    if (this.BlocksOf(inode) > block) node.Problem ??= "it is longer than its pointers reach";
    this.CheckContent(node);
    return node;
  }

  private long BlocksOf(MinixMountedInode inode) => ((long)inode.Size + this.Geometry.BlockSize - 1) / this.Geometry.BlockSize;

  /// <summary>What the bytes say about the type: a link is a short text, and only a folder begins with itself.</summary>
  private void CheckContent(MinixNode node) {
    var inode = node.Inode;
    if (node.Problem != null || inode.Size == 0) {
      if (inode.Kind == FilesystemNodeKind.SymbolicLink) node.Problem ??= "a link without a target";
      return;
    }
    if (inode.Kind == FilesystemNodeKind.SymbolicLink) {
      if (inode.Size > this.Geometry.BlockSize) { node.Problem = "a link with an impossible length"; return; }
      var target = new byte[inode.Size];
      this.Read(node, 0, target);
      if (target.AsSpan(0, target.Length - 1).Contains((byte)0)) node.Problem = "a link with an impossible target";
    } else if (inode.Kind == FilesystemNodeKind.RegularFile && inode.Size >= 2 * this.Geometry.DirectoryEntrySize) {
      var start = new byte[2 * this.Geometry.DirectoryEntrySize];
      this.Read(node, 0, start);
      var self = this.Geometry.DirectoryInodeSize == 2 ? BinaryPrimitives.ReadUInt16LittleEndian(start) : BinaryPrimitives.ReadUInt32LittleEndian(start);
      if (self == inode.Number && MinixName.Decode(start.AsSpan(this.Geometry.DirectoryInodeSize, this.Geometry.NameLength)) == "."
          && MinixName.Decode(start.AsSpan(this.Geometry.DirectoryEntrySize + this.Geometry.DirectoryInodeSize, this.Geometry.NameLength)) == "..")
        node.Problem = "it is marked as a file, but is a folder";
    }
  }

  /// <summary>Takes in what a pointer names: a zone of the file, or below depth 0 a zone of pointers.</summary>
  private void Follow(MinixNode node, uint zone, int depth, ref long block, long pointer) {
    var reach = 1L;
    for (var i = 0; i < depth; ++i) reach *= this.Geometry.PointersPerBlock;
    if (zone == 0) {
      if (block < this.BlocksOf(node.Inode)) node.HasHoles = true;
      block += reach;
      return;
    }
    if (zone < this.Geometry.FirstDataZone || zone >= this.Geometry.ZoneCount) {
      node.Problem ??= $"it names block {zone}, which is not one for files";
      block += reach;
      return;
    }

    var bit = (int)(zone - this.Geometry.FirstDataZone);
    if (this._claimed[bit]) {
      this._contested.Add(zone);
      node.Problem ??= $"it names block {zone}, which is in use already";
      block += reach;
      return;
    }
    this._claimed[bit] = true;
    if (!this.IsMarked(zone)) this._unmarked.Add(zone);
    if (((long)zone + 1) * this.Geometry.BlockSize > this._image.Length) node.Problem ??= "a part of it lies behind the end of the image";
    if (block >= this.BlocksOf(node.Inode)) node.Problem ??= "it has blocks behind its end";

    if (depth > 0) {
      node.PointerZones.Add(zone);
      var offset = (long)zone * this.Geometry.BlockSize;
      var pointers = this._image.Read(offset, this.Geometry.BlockSize);
      for (var i = 0; i < this.Geometry.PointersPerBlock; ++i) {
        var at = i * this.Geometry.PointerSize;
        this.Follow(node, this.Geometry.PointerSize == 2
          ? BinaryPrimitives.ReadUInt16LittleEndian(pointers.AsSpan(at))
          : BinaryPrimitives.ReadUInt32LittleEndian(pointers.AsSpan(at)), depth - 1, ref block, offset + at);
      }
      return;
    }

    if (node.Runs is [.., var last] && last.Zone + last.Count == zone && last.Block + last.Count == block && last.Pointer + (long)last.Count * this.Geometry.PointerSize == pointer)
      node.Runs[^1] = last with { Count = last.Count + 1 };
    else
      node.Runs.Add(new MinixRun(zone, 1, pointer, block));
    ++block;
  }

  /// <summary>Inodes that are in use but have no name, as a crash leaves them behind; their zones are in use too.</summary>
  private void ReadNamelessInodes() {
    for (uint number = 1; number <= this.Geometry.InodeCount; ++number) {
      if (!IsSet(this._inodeBitmap, number) || this._nodes.ContainsKey(number)) continue;
      var node = this.ReadNode(number);
      this.Report($"inode {number} is in use, but has no name");
      if (!node.IsDirectory) continue;
      // The names in there count as well, or a file could seem to have all of its own elsewhere.
      foreach (var (inode, _) in this.ReadFolder(node, null, $"the folder in inode {number}"))
        if (inode <= this.Geometry.InodeCount) ++this.ReadNode(inode).Names;
    }
  }

  // ── judgement ───────────────────────────────────────────────────────────

  /// <summary>Compares the zones and names that were found with what the volume says about them.</summary>
  private void Judge() {
    var lost = 0L;
    var firstLost = 0u;
    for (var zone = this.Geometry.FirstDataZone; zone < this.Geometry.ZoneCount; ++zone) {
      if (this._claimed[(int)(zone - this.Geometry.FirstDataZone)] || !this.IsMarked(zone)) continue;
      if (lost++ == 0) firstLost = zone;
    }

    // A wrong pointer leaves the zone behind that it should name. Where none was left behind and
    // several zones are not marked, the bitmap is what is wrong, and the files are whole.
    var folderIsDamaged = this._nodes.Values.Any(n => n is { IsDirectory: true, Problem: not null });
    var bitmapIsWrong = lost == 0 && this._unmarked.Count > 1;
    foreach (var node in this._nodes.Values) {
      if (this._contested.Count > 0 && FirstZoneIn(node, this._contested) is { } twice) node.Problem ??= $"block {twice} is named twice";
      if (!bitmapIsWrong && this._unmarked.Count > 0 && FirstZoneIn(node, this._unmarked) is { } free) node.Problem ??= $"its block {free} is marked as free";
      if (lost > 0 && node.HasHoles) node.Problem ??= "one of its gaps may be a lost block";
      // Names in a folder that cannot be read are missing here, which is no fault of the file.
      if (node.Names > node.Inode.Links || (node.Names < node.Inode.Links && !folderIsDamaged)) node.Problem ??= $"it has {node.Names} names, but its inode says {node.Inode.Links}";
    }

    if (this.Root.Problem is { } root) this.Report($"the root folder: {root}");
    foreach (var (path, node) in this._entries)
      if (node.Problem != null) this.Report($"'{path}': {node.Problem}");
    if (this._unmarked.Count > 0) this.Report($"{this._unmarked.Count} blocks in use are marked as free");
    if (lost > 0) this.Report($"{lost} blocks are marked as in use, but belong to nothing, the first is {firstLost}");
  }

  private static uint? FirstZoneIn(MinixNode node, HashSet<uint> zones) {
    foreach (var run in node.Runs)
      for (var i = 0u; i < run.Count; ++i)
        if (zones.Contains(run.Zone + i)) return run.Zone + i;
    foreach (var zone in node.PointerZones)
      if (zones.Contains(zone)) return zone;
    return null;
  }

  // ── content ─────────────────────────────────────────────────────────────

  /// <summary>Throws when the content of an entry is not known to be right.</summary>
  public static void RequireSound(string path, MinixNode node) {
    if (node.Problem is { } problem) throw new InvalidDataException($"MINIX: '{path}' is damaged: {problem}.");
  }

  /// <summary>The length of the content. Some drivers count the zero byte behind the target of a link.</summary>
  public long LengthOf(MinixNode node) {
    if (node.Inode.Kind != FilesystemNodeKind.SymbolicLink || node.Inode.Size == 0) return node.Inode.HasZones ? node.Inode.Size : 0;
    Span<byte> last = stackalloc byte[1];
    this.Read(node, node.Inode.Size - 1, last);
    return last[0] == 0 ? node.Inode.Size - 1 : node.Inode.Size;
  }

  /// <summary>Writes a file to where the output stands. Gaps are left as such where the output can be longer than what was written to it.</summary>
  public void CopyTo(MinixNode node, Stream output) {
    if (!node.Inode.HasZones) return;
    var skips = output is FileStream { CanSeek: true };
    var start = skips ? output.Position : 0;
    var done = 0L;
    void Gap(long until) {
      if (until <= done) return;
      if (skips) {
        output.Position = start + until;
      } else {
        var zeros = new byte[(int)Math.Min(64 * 1024, until - done)];
        for (var left = until - done; left > 0; left -= zeros.Length) output.Write(zeros, 0, (int)Math.Min(zeros.Length, left));
      }
      done = until;
    }

    var size = this.LengthOf(node);
    foreach (var run in node.Runs) {
      var from = run.Block * this.Geometry.BlockSize;
      if (from >= size) break;
      Gap(from);
      var length = Math.Min((long)run.Count * this.Geometry.BlockSize, size - from);
      this._image.CopyTo((long)run.Zone * this.Geometry.BlockSize, output, length);
      done = from + length;
    }
    Gap(size);
    if (skips && output.Length < start + size) output.SetLength(start + size);
  }

  /// <summary>Reads from a file; gaps read as zeros.</summary>
  private void Read(MinixNode node, long offset, Span<byte> destination) {
    destination.Clear();
    foreach (var run in node.Runs) {
      var from = run.Block * this.Geometry.BlockSize;
      var to = from + (long)run.Count * this.Geometry.BlockSize;
      var first = Math.Max(from, offset);
      var last = Math.Min(to, offset + destination.Length);
      if (first < last)
        this._image.Read((long)run.Zone * this.Geometry.BlockSize + first - from, destination[(int)(first - offset)..(int)(last - offset)]);
    }
  }

  // ── layout ──────────────────────────────────────────────────────────────

  /// <summary>Everything on the image: the structures, the runs of each file under its first name, and what is free.</summary>
  public List<DefragBlockInfo> Layout() {
    long size = this.Geometry.BlockSize;
    var result = new List<DefragBlockInfo> { new(0, this.Geometry.FirstDataZone * size, DefragBlockKind.MetadataReserved, "boot block, superblock, bitmaps and inode table") };
    var names = new Dictionary<MinixNode, string>();
    foreach (var (path, node) in this._entries) names.TryAdd(node, path);
    foreach (var node in names.Keys.Concat(this._nodes.Values.Where(n => !names.ContainsKey(n)))) {
      var movable = !node.IsDirectory && names.ContainsKey(node);
      foreach (var zone in node.PointerZones) result.Add(new(zone * size, size, DefragBlockKind.MetadataReserved, "indirect:" + node.Inode.Number));
      foreach (var run in node.Runs)
        result.Add(new(run.Zone * size, run.Count * size, movable ? DefragBlockKind.Used : DefragBlockKind.MetadataReserved, movable ? names[node] : "inode:" + node.Inode.Number));
    }

    for (var zone = this.Geometry.FirstDataZone; zone < this.Geometry.ZoneCount;) {
      var (claimed, marked) = (this._claimed[(int)(zone - this.Geometry.FirstDataZone)], this.IsMarked(zone));
      var from = zone++;
      while (zone < this.Geometry.ZoneCount && this._claimed[(int)(zone - this.Geometry.FirstDataZone)] == claimed && this.IsMarked(zone) == marked) ++zone;
      if (!claimed) result.Add(new(from * size, (zone - from) * size, marked ? DefragBlockKind.MetadataReserved : DefragBlockKind.Free));
    }

    // What lies behind the volume is not its own.
    if (this._image.Length > this.Geometry.VolumeLength)
      result.Add(new(this.Geometry.VolumeLength, this._image.Length - this.Geometry.VolumeLength, DefragBlockKind.MetadataReserved, "behind the volume"));
    return result;
  }

  /// <summary>Where the volume holds something that nobody can read any more.</summary>
  /// <param name="tails">Whether what lies between the end of a file and that of its last block counts.</param>
  /// <param name="deleted">Whether inodes and names that are free count.</param>
  public IEnumerable<(long Offset, long Length)> Unused(bool tails, bool deleted) {
    foreach (var extent in this.Layout())
      if (extent.Kind == DefragBlockKind.Free) yield return (extent.Offset, extent.Length);

    foreach (var node in this._nodes.Values) {
      if (tails && node.Runs is [.., var last] && (last.Block + last.Count) * this.Geometry.BlockSize is var end && end > node.Inode.Size)
        yield return ((long)(last.Zone + last.Count) * this.Geometry.BlockSize - (end - node.Inode.Size), end - node.Inode.Size);
      if (!deleted || !node.IsDirectory) continue;
      foreach (var run in node.Runs)
        for (var at = 0L; at < (long)run.Count * this.Geometry.BlockSize; at += this.Geometry.DirectoryEntrySize) {
          if (run.Block * this.Geometry.BlockSize + at >= node.Inode.Size) break;
          var offset = (long)run.Zone * this.Geometry.BlockSize + at;
          if (!this._image.Read(offset, this.Geometry.DirectoryInodeSize).AsSpan().ContainsAnyExcept((byte)0)) yield return (offset, this.Geometry.DirectoryEntrySize);
        }
    }

    if (!deleted) yield break;
    for (uint number = 1; number <= this.Geometry.InodeCount; ++number)
      if (!IsSet(this._inodeBitmap, number) && !this._nodes.ContainsKey(number))
        yield return (this.Geometry.InodeTableOffset + (long)(number - 1) * this.Geometry.InodeSize, this.Geometry.InodeSize);
  }

  // ── rebuilding ──────────────────────────────────────────────────────────

  /// <summary>Whether the volume has times, which those of this library do not have until another driver writes to them.</summary>
  public bool HasTimes => this._nodes.Values.Any(n => n.Inode.ModifyTime != 0);

  /// <summary>What a volume that is laid out anew from names and contents would lose, or null.</summary>
  public string? LostByRebuilding() {
    var fullFolders = this._entries.Select(e => e.Path.LastIndexOf('/')).Zip(this._entries, (slash, e) => slash < 0 ? "" : e.Path[..slash]).ToHashSet(StringComparer.Ordinal);
    foreach (var (path, node) in this._entries) {
      if (node.Inode.Kind is not (FilesystemNodeKind.RegularFile or FilesystemNodeKind.Directory)) return $"'{path}' is a link or a device";
      if (node.IsDirectory && !fullFolders.Contains(path)) return $"the folder '{path}' is empty";
    }
    foreach (var node in this._nodes.Values) {
      var v1 = this.Geometry.Version == MinixMountedVersion.V1;
      var owner = v1 ? BinaryPrimitives.ReadUInt16LittleEndian(node.Inode.Bytes.AsSpan(2)) | node.Inode.Bytes[12] : BinaryPrimitives.ReadInt32LittleEndian(node.Inode.Bytes.AsSpan(4));
      if (owner != 0 || node.Inode.ModifyTime != 0 || node.Inode.Mode != (node.IsDirectory ? 0x41ED : 0x81A4)) return "its files have owners, rights or times";
    }
    return null;
  }

  public void Dispose() => this._image.Dispose();
}
