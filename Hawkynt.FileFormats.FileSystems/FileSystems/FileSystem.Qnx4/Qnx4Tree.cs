using System.Buffers.Binary;
using System.Collections;
using Compression.Core.DiskImage;
using Compression.Registry;
using FileSystem.MinixFs;
using static FileSystem.Qnx4.Qnx4Layout;

namespace FileSystem.Qnx4;

/// <summary>An inode with the blocks it names, and why its content cannot be trusted.</summary>
internal sealed class Qnx4Node(Qnx4Inode inode) {
  public Qnx4Inode Inode { get; } = inode;
  public List<Qnx4Run> Runs { get; set; } = [];
  public List<uint> Chain { get; set; } = [];
  public int Names { get; set; }
  public string? Problem { get; set; }
  public bool IsFolder => this.Inode.Kind == Qnx4Kind.Folder;
}

/// <summary>A name in the tree.</summary>
internal sealed record Qnx4Name(string Path, Qnx4Node Node);

/// <summary>
/// The files, folders and blocks of a volume, checked against each other by the rules in
/// <c>docs/QNX4-ON-DISK.md</c>.
/// </summary>
internal sealed class Qnx4Tree : IDisposable {
  private const string Format = "QNX4";

  private readonly ImageAccessor _image;
  private readonly Dictionary<long, Qnx4Node> _nodes = [];
  private readonly List<Qnx4Name> _entries = [];
  private readonly BitArray _claimed;
  private readonly BitArray _marked;
  private readonly HashSet<uint> _contested = [];
  private readonly Dictionary<uint, (long Entry, string Name)> _longNames = [];
  private readonly uint _readable;

  /// <exception cref="InvalidDataException">There is no volume, or nothing of it can be read.</exception>
  public Qnx4Tree(Stream image) {
    ArgumentNullException.ThrowIfNull(image);
    if (!image.CanSeek) {
      var copy = new MemoryStream();
      image.CopyTo(copy);
      image = copy;
    }

    image.Position = 0;
    this._image = new ImageAccessor(image);
    this._readable = (uint)Math.Min(int.MaxValue, this._image.Length / BlockSize);
    if (this._readable < 4) throw new InvalidDataException($"{Format}: the image is too small.");
    this.Root = this.ReadNode(RootAt);
    if (MinixName.Decode(this.Root.Inode.Bytes.AsSpan(0, NameBytes)) != "/") throw new InvalidDataException($"{Format}: the superblock does not name a root folder.");
    if (!this.Root.IsFolder) throw new InvalidDataException($"{Format}: the root is not a folder.");
    if (this.Root.Runs.Count == 0) throw new InvalidDataException($"{Format}: the root folder has no blocks.");

    this.ReadSystemFiles();
    var size = this.Bitmap == null ? this._readable : Math.Min(int.MaxValue, this.Bitmap.Inode.Size * 8L);
    this.BlockCount = (uint)size;
    this._claimed = new BitArray((int)Math.Max(size, this._readable));
    this._marked = new BitArray(this._claimed.Length);
    this.ReadBitmap();
    this.ReadTree();
    this.ReadNamelessInodes();
    this.Judge();
  }

  /// <summary>Blocks the bitmap speaks of. The last ones may lie behind the end of the image.</summary>
  public uint BlockCount { get; }

  public Qnx4Node Root { get; }
  public Qnx4Node? Bitmap { get; private set; }
  public Qnx4Node? InodeFile { get; private set; }
  public Qnx4Node? LongNames { get; private set; }

  /// <summary>Whether an earlier version of this library wrote the volume, in a form QNX refuses.</summary>
  public bool IsLegacy { get; private set; }

  /// <summary>Every name but the root and the files of the system, a folder before what it holds.</summary>
  public IReadOnlyList<Qnx4Name> Entries => this._entries;

  /// <summary>The first thing that is wrong with the volume, or null.</summary>
  public string? Damage { get; private set; }

  private void Report(string damage) => this.Damage ??= damage;

  /// <summary>Whether nothing has a block and the bitmap does not say otherwise.</summary>
  public bool IsFree(uint block) => !this._claimed[(int)block] && !this._marked[(int)block];

  /// <summary>Whether the bitmap says that a block is used, and nothing names it.</summary>
  public bool IsReserved(uint block) => !this._claimed[(int)block] && this._marked[(int)block];

  private byte[] Read(long offset, int length) => this._image.Read(offset, length);

  // ── files of the system ─────────────────────────────────────────────────

  /// <summary>Whether a name in the root belongs to the file system itself.</summary>
  public static bool IsSystemName(string name) => name is BitmapName or InodesName or BootName or AlternateBootName or LongNamesName;

  private void ReadSystemFiles() {
    var hasSelf = false;
    foreach (var record in Records(this.Root, this.Read)) {
      if (!record.IsLive) continue;
      hasSelf |= record.Name == "." && record.IsLink;
      if (record.IsLink) continue;
      if (record.Name == BitmapName) this.Bitmap ??= this.ReadNode(record.At);
      if (record.Name == LongNamesName) this.LongNames ??= this.ReadNode(record.At);
    }

    this.IsLegacy = !hasSelf;
    if (this.IsLegacy) return;
    if (this.Bitmap == null) this.Report("the root folder has no .bitmap");
    else if (this.Bitmap.Runs.Sum(r => (long)r.Count) * BlockSize < this.Bitmap.Inode.Size) this.Report(".bitmap is cut short");
    this.InodeFile = this.ReadNode(InodeFileAt);
    if (this.InodeFile.Problem != null || this.InodeFile.Runs.Count == 0
        || !this.Read((long)this.InodeFile.Runs[0].Block * BlockSize, 16).AsSpan().SequenceEqual(InodeFileMark[..16]))
      this.Report(".inodes is missing or damaged");

    if (this.LongNames == null) return;
    foreach (var block in BlocksOf(this.LongNames)) {
      var record = this.Read((long)block * BlockSize, BlockSize);
      if (record[LongNameStatus] != 1) continue;
      var number = BinaryPrimitives.ReadUInt32LittleEndian(record);
      if (number != 0 && record[LongNameIndex] < InodesPerBlock)
        this._longNames.Add(ExtentValueFor(block), (RecordAt(number, record[LongNameIndex]), MinixName.Decode(record.AsSpan(LongNameAt))));
    }
  }

  private void ReadBitmap() {
    if (this.Bitmap == null) return;
    var index = 0L;
    foreach (var block in BlocksOf(this.Bitmap)) {
      var bytes = this.Read((long)block * BlockSize, BlockSize);
      for (var i = 0; i < bytes.Length * 8 && index < this.BlockCount; ++i, ++index)
        this._marked[(int)index] = (bytes[i >> 3] >> (i & 7) & 1) != 0;
    }
  }

  // ── folders ─────────────────────────────────────────────────────────────

  /// <summary>A record of a folder. A link leads to the inode at <see cref="Target"/>, the others are their inode.</summary>
  internal readonly record struct Record(long At, string Name, bool IsLive, bool IsLink, long Target, uint LongName);

  /// <summary>The blocks of a file that its length covers, in their order.</summary>
  internal static IEnumerable<uint> BlocksOf(Qnx4Node node) {
    var left = (node.Inode.Size + (long)BlockSize - 1) / BlockSize;
    foreach (var run in node.Runs)
      for (var i = 0u; i < run.Count && left > 0; ++i, --left) yield return run.Block + i;
  }

  /// <summary>All records of a folder, with their short names.</summary>
  internal static IEnumerable<Record> Records(Qnx4Node folder, Func<long, int, byte[]> read) {
    long left = folder.Inode.Size;
    foreach (var block in BlocksOf(folder)) {
      var bytes = read((long)block * BlockSize, BlockSize);
      for (var i = 0; i < InodesPerBlock && left >= InodeSize; ++i, left -= InodeSize) yield return Parse((long)block * BlockSize + i * InodeSize, bytes.AsSpan(i * InodeSize, InodeSize));
    }
  }

  private static Record Parse(long at, ReadOnlySpan<byte> bytes) {
    var status = bytes[InStatus];
    if ((status & FileLink) == 0) return new Record(at, MinixName.Decode(bytes[..NameBytes]), (status & FileUsed) != 0 && bytes[0] != 0, false, at, 0);
    var number = BinaryPrimitives.ReadUInt32LittleEndian(bytes[LinkBlock..]);
    var target = number == 0 || bytes[LinkIndex] >= InodesPerBlock ? -1 : RecordAt(number, bytes[LinkIndex]);
    return new Record(at, MinixName.Decode(bytes[..LinkNameBytes]), bytes[0] != 0, true, target, BinaryPrimitives.ReadUInt32LittleEndian(bytes[LinkLongName..]));
  }

  private Qnx4Node ReadNode(long at) {
    if (this._nodes.TryGetValue(at, out var known)) return known;
    var node = new Qnx4Node(new Qnx4Inode(at, this.Read(at, InodeSize)));
    this._nodes.Add(at, node);
    (node.Runs, node.Chain, node.Problem) = Qnx4Extents.Read(node.Inode, this._readable, this.Read);
    if (node.Problem == null && node.Inode.Kind == Qnx4Kind.Unknown) node.Problem = "its type is unknown";
    if (node.Problem == null && node.Runs.Sum(r => (long)r.Count) * BlockSize < node.Inode.Size) node.Problem = $"it has {node.Inode.Size} bytes, and blocks for {node.Runs.Sum(r => (long)r.Count) * BlockSize}";
    return node;
  }

  private void ReadTree() {
    foreach (var node in this._nodes.Values) this.Claim(node);
    var pending = new Stack<(string Prefix, Qnx4Node Folder, List<Record> Records, int Next)>();
    void Enter(string prefix, Qnx4Node folder) {
      List<Record> records = [.. Records(folder, this.Read)];
      pending.Push((prefix, folder, records, 0));
      if (this.IsLegacy || folder.Problem != null) return;
      if (records is not [{ Name: ".", IsLive: true }, { Name: "..", IsLive: true }, ..]) this.Report($"the folder '/{prefix.TrimEnd('/')}' does not begin with '.' and '..'");
      // QNX takes an empty record for the end: what follows would be lost to it.
      var end = records.FindIndex(r => !r.IsLive && !this.Read(r.At, InodeSize).AsSpan().ContainsAnyExcept((byte)0));
      if (end >= 0 && records.FindIndex(end, r => r.IsLive) >= 0) this.Report($"the folder '/{prefix.TrimEnd('/')}' has an empty record before its end");
    }
    Enter("", this.Root);
    while (pending.TryPop(out var folder)) {
      var names = new HashSet<string>(StringComparer.Ordinal);
      foreach (var earlier in folder.Records.Take(folder.Next).Where(r => r.IsLive)) names.Add(this.NameOf(earlier));
      for (var i = folder.Next; i < folder.Records.Count; ++i) {
        var record = folder.Records[i];
        if (!record.IsLive || record.Name == "..") continue;
        if (record.Name == ".") {
          if (record.Target != folder.Folder.Inode.At) this.Report($"'.' of '/{folder.Prefix.TrimEnd('/')}' names another folder");
          continue;
        }

        var name = this.NameOf(record);
        var path = folder.Prefix + name;
        if (!names.Add(name)) this.Report($"the name '{path}' is there twice");
        if (!this.IsInode(record)) {
          this.Report($"'{path}' names an inode that does not exist");
          continue;
        }
        if (record.LongName != 0 && name == record.Name) this.Report($"the long name of '{path}' is missing");

        var isNew = !this._nodes.ContainsKey(record.Target);
        var node = this.ReadNode(record.Target);
        if (isNew) this.Claim(node);
        if ((node.Inode.Status & FileUsed) == 0) node.Problem ??= "its inode is free";
        ++node.Names;
        // The system's own files are not for the user, but an operating system in .boot is content.
        if (folder.Prefix == "" && IsSystemName(name) && !(name is BootName or AlternateBootName && node.Inode.Size > 0)) continue;
        if (node.IsFolder && node.Names > 1 || node == this.Root) {
          this.Report($"the folder '{path}' has more than one name");
          continue;
        }

        this._entries.Add(new Qnx4Name(path, node));
        if (!node.IsFolder) continue;
        pending.Push(folder with { Next = i + 1 });
        Enter(path + "/", node);
        break;
      }
    }
  }

  private string NameOf(Record record)
    => record.LongName != 0 && this._longNames.TryGetValue(record.LongName, out var full) && full.Entry == record.At && full.Name != "" ? full.Name : record.Name;

  /// <summary>An inode is its own record in the folder, or lies in the superblock or in <c>.inodes</c>.</summary>
  private bool IsInode(Record record) {
    if (!record.IsLink) return true;
    if (record.Target is >= RootAt and < RootAt + BlockSize) return true;
    return this.InodeFile != null && this.InodeFile.Runs.Exists(r => record.Target >= (long)r.Block * BlockSize && record.Target < (long)r.End * BlockSize);
  }

  /// <summary>Inodes in use that no name leads to keep their blocks.</summary>
  private void ReadNamelessInodes() {
    for (var at = RootAt; at < RootAt + BlockSize; at += InodeSize)
      if (!this.IsLegacy && !this._nodes.ContainsKey(at) && (this._image.ReadByte(at + InStatus) & FileUsed) != 0) this.Claim(this.ReadNode(at));
    if (this.InodeFile == null) return;
    foreach (var block in BlocksOf(this.InodeFile))
      for (var i = 0; i < InodesPerBlock; ++i) {
        var at = (long)block * BlockSize + i * InodeSize;
        var isFirst = i == 0 && block == this.InodeFile.Runs[0].Block;
        if (this._nodes.ContainsKey(at) || (this._image.ReadByte(at + InStatus) & FileUsed) == 0) continue;
        this.Claim(this.ReadNode(at));
        if (!isFirst) this.Report($"the inode at {at} has no name");
      }
  }

  // ── blocks ──────────────────────────────────────────────────────────────

  private void Claim(Qnx4Node node) {
    foreach (var run in node.Runs)
      for (var block = run.Block; block < run.End; ++block) this.Claim(block);
    foreach (var block in node.Chain) this.Claim(block);
  }

  private void Claim(uint block) {
    if (this._claimed[(int)block]) this._contested.Add(block);
    else this._claimed[(int)block] = true;
  }

  private void Judge() {
    foreach (var (path, node) in this._entries.Concat(this._nodes.Values.Select(n => new Qnx4Name($"the inode at {n.Inode.At}", n)))) {
      if (node.Problem == null && this._contested.Count > 0
          && (node.Runs.Exists(r => this._contested.Any(b => b >= r.Block && b < r.End)) || node.Chain.Exists(this._contested.Contains)))
        node.Problem = "another file has one of its blocks";
      if (node.Problem != null) this.Report($"'{path}': {node.Problem}");
      else if (!this.IsLegacy && node.Runs.Exists(r => r.End > this.BlockCount)) this.Report($"'{path}' has blocks the bitmap does not reach");
      if (!node.IsFolder && (node.Inode.Status & FileInode) != 0 && node.Inode.At >= RootAt + BlockSize && node.Names > 0 && node.Names != node.Inode.Names)
        this.Report($"'{path}' has {node.Names} names, and its inode counts {node.Inode.Names}");
    }
  }

  // ── content ─────────────────────────────────────────────────────────────

  /// <exception cref="InvalidDataException">What the file holds cannot be told.</exception>
  public static void RequireSound(string path, Qnx4Node node) {
    if (node.Problem is { } problem) throw new InvalidDataException($"{Format}: '{path}' is damaged: {problem}.");
  }

  /// <summary>Bytes a user sees: those of a file or of the target of a link, none for devices.</summary>
  public static long LengthOf(Qnx4Node node) => node.Inode.Kind is Qnx4Kind.File or Qnx4Kind.Link ? node.Inode.Size : 0;

  /// <summary>Writes the content of a file block by block.</summary>
  public void CopyTo(Qnx4Node node, Stream output) {
    var left = LengthOf(node);
    foreach (var run in node.Runs) {
      var length = Math.Min((long)run.Count * BlockSize, left);
      if (length <= 0) break;
      this._image.CopyTo((long)run.Block * BlockSize, output, length);
      left -= length;
    }
  }

  // ── layout ──────────────────────────────────────────────────────────────

  /// <summary>Who has which blocks. Each run of a file is an extent of its own, in the order of the file.</summary>
  public List<DefragBlockInfo> Layout() {
    var result = new List<DefragBlockInfo> { new(0, 2 * BlockSize, DefragBlockKind.MetadataReserved, "boot block and superblock") };
    var names = new Dictionary<Qnx4Node, string>();
    foreach (var (path, node) in this._entries) names.TryAdd(node, path);
    void Put(Qnx4Run run, DefragBlockKind kind, string? owner) => result.Add(new((long)run.Block * BlockSize, (long)run.Count * BlockSize, kind, owner));
    foreach (var node in names.Keys.Concat(this._nodes.Values.Where(n => !names.ContainsKey(n)))) {
      var movable = IsMovable(node) && names.ContainsKey(node);
      foreach (var block in node.Chain) Put(new Qnx4Run(block, 1), DefragBlockKind.MetadataReserved, $"extents:{node.Inode.At}");
      foreach (var run in node.Runs) Put(run, movable ? DefragBlockKind.Used : DefragBlockKind.MetadataReserved, movable ? names[node] : $"inode:{node.Inode.At}");
    }

    var end = Math.Min(this.BlockCount, this._readable);
    for (var block = 2u; block < end;) {
      var from = block++;
      if (this._claimed[(int)from]) continue;
      var reserved = this._marked[(int)from] && !this.IsLegacy;
      while (block < end && !this._claimed[(int)block] && (this._marked[(int)block] && !this.IsLegacy) == reserved) ++block;
      Put(new Qnx4Run(from, block - from), reserved ? DefragBlockKind.MetadataReserved : DefragBlockKind.Free, reserved ? "marked as used" : null);
    }

    // What lies behind the volume is not its own.
    if (this._image.Length > (long)end * BlockSize) result.Add(new((long)end * BlockSize, this._image.Length - (long)end * BlockSize, DefragBlockKind.MetadataReserved, "behind the volume"));
    return result;
  }

  /// <summary>Whether blocks may move: the boot loader knows the place of what is in the superblock.</summary>
  public static bool IsMovable(Qnx4Node node) => !node.IsFolder && node.Inode.At >= RootAt + BlockSize;

  /// <summary>Places whose bytes nobody can read any more: free blocks, ends of files, free inodes and names.</summary>
  public IEnumerable<(long Offset, long Length)> Unused(bool tails, bool deleted) {
    foreach (var extent in this.Layout())
      if (extent.Kind == DefragBlockKind.Free) yield return (extent.Offset, extent.Length);
    foreach (var node in this._nodes.Values) {
      if (tails && node != this.Bitmap) {
        var at = 0L;
        foreach (var run in node.Runs) {
          var length = (long)run.Count * BlockSize;
          var used = Math.Clamp(node.Inode.Size - at, 0, length);
          if (used < length) yield return ((long)run.Block * BlockSize + used, length - used);
          at += length;
        }
      }
    }

    if (!deleted) yield break;
    if (this.InodeFile != null)
      foreach (var at in FreeInodes(this.InodeFile, this.Read)) yield return (at, InodeSize);
    if (this.LongNames != null)
      foreach (var block in BlocksOf(this.LongNames))
        if (!this._longNames.ContainsKey(ExtentValueFor(block))) yield return ((long)block * BlockSize, BlockSize);
  }

  /// <summary>Places in <c>.inodes</c> that hold no inode. The first one is its mark.</summary>
  public static IEnumerable<long> FreeInodes(Qnx4Node file, Func<long, int, byte[]> read) {
    var first = true;
    foreach (var block in BlocksOf(file)) {
      var bytes = read((long)block * BlockSize, BlockSize);
      for (var i = first ? 1 : 0; i < InodesPerBlock; ++i)
        if ((bytes[i * InodeSize + InStatus] & FileUsed) == 0) yield return (long)block * BlockSize + i * InodeSize;
      first = false;
    }
  }

  /// <summary>What a volume with nothing but the same files would not have, or null.</summary>
  public string? LostByRebuilding() {
    if (this.IsLegacy) return null;
    if (this.Read(0, BlockSize).AsSpan().ContainsAnyExcept((byte)0)) return "it has a boot block";
    var full = this._entries.Select(e => e.Path.LastIndexOf('/') is var slash and >= 0 ? e.Path[..slash] : "").ToHashSet(StringComparer.Ordinal);
    foreach (var (path, node) in this._entries) {
      var inode = node.Inode;
      if (inode.Kind is not (Qnx4Kind.File or Qnx4Kind.Folder) || inode.At < RootAt + BlockSize) return $"'{path}' is a link, a device or a boot file";
      if (node.IsFolder && !full.Contains(path)) return $"the folder '{path}' is empty";
      if (!node.IsFolder && inode.Names > 1) return $"'{path}' has more than one name";
      if (inode.Owner != 0 || inode.Group != 0 || inode.Mode != (node.IsFolder ? FolderMode : Qnx4Layout.FileMode)
          || !node.IsFolder && (inode.ModifyTime != inode.ChangeTime || inode.ModifyTime != inode.AccessTime || inode.ModifyTime != inode.CreateTime))
        return $"'{path}' has an owner, rights or times of its own";
    }
    return null;
  }

  public void Dispose() => this._image.Dispose();
}
