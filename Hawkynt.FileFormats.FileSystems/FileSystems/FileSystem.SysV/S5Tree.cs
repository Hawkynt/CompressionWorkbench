using System.Collections;
using Compression.Core.DiskImage;
using Compression.Registry;
using FileSystem.MinixFs;

namespace FileSystem.SysV;

/// <summary>
/// Blocks that lie one behind the other, both on the volume and in the file, and whose pointers
/// do too. Pointers have 3 bytes in an inode and 4 in a pointer block.
/// </summary>
internal readonly record struct S5Run(uint Block, int Count, long Pointer, int PointerSize, long At);

/// <summary>An inode with the blocks it names, and why its content cannot be trusted.</summary>
internal sealed class S5Node(S5Inode inode) {
  public S5Inode Inode { get; } = inode;
  public List<S5Run> Runs { get; } = [];
  public List<uint> PointerBlocks { get; } = [];
  public bool HasGaps { get; set; }
  public int Names { get; set; }
  public string? Problem { get; set; }
  public bool IsFolder => this.Inode.Kind == S5Kind.Folder;
}

/// <summary>A name in the tree.</summary>
internal sealed record S5Entry(string Path, S5Node Node);

/// <summary>
/// The files, folders and blocks of a volume, checked against each other by the
/// rules in <c>docs/SYSV-ON-DISK.md</c>.
/// </summary>
internal sealed class S5Tree : IDisposable {
  private const uint BadBlocksInode = 1;
  private const int LongestLink = 1024;

  private readonly ImageAccessor _image;
  private readonly Dictionary<uint, S5Node> _nodes = [];
  private readonly List<S5Entry> _entries = [];
  private readonly BitArray _claimed;
  private readonly BitArray _listed;
  private readonly HashSet<uint> _contested = [];
  private readonly List<uint> _chunks = [];
  private readonly List<uint> _freeInodes = [];
  private readonly uint _freeBlocks;

  /// <exception cref="InvalidDataException">There is no volume, or nothing of it can be read.</exception>
  public S5Tree(Stream image, S5Family family) {
    ArgumentNullException.ThrowIfNull(image);
    if (!image.CanSeek) {
      var copy = new MemoryStream();
      image.CopyTo(copy);
      image = copy;
    }

    var g = this.Geometry = S5Geometry.Parse(image, family);
    this._image = new ImageAccessor(image);
    this.Damage = g.Damage;
    this._claimed = new BitArray((int)(g.BlockCount - g.FirstDataBlock));
    this._listed = new BitArray(this._claimed.Length);
    this._freeBlocks = g.Read32(this._image.Read(g.Start + g.Fields.At + g.Fields.FreeBlocks, 4));
    this.ReadTree();
    this.ReadNamelessInodes();
    this.IsListSound = !g.IsLegacy && g.ReadOnly == null && this.ReadFreeList();
    this.Judge();
  }

  public S5Geometry Geometry { get; }

  /// <summary>Every name but the root, a folder before what it holds.</summary>
  public IReadOnlyList<S5Entry> Entries => this._entries;

  /// <summary>The first thing that is wrong with the volume, or null.</summary>
  public string? Damage { get; private set; }

  /// <summary>Whether the list of free blocks can be followed to its end.</summary>
  private bool IsListSound { get; }

  /// <summary>Whether the free list names just the blocks nothing else has.</summary>
  public bool IsListExact { get; private set; }

  /// <summary>Blocks that nothing has, whether the list knows them or not.</summary>
  public uint UnusedBlocks { get; private set; }

  public IReadOnlyList<uint> FreeInodes => this._freeInodes;

  /// <summary>The name of the volume in its superblock.</summary>
  public string Label {
    get {
      var bytes = this._image.Read(this.Geometry.Start + this.Geometry.Fields.At + this.Geometry.Fields.Label, 6);
      return System.Text.Encoding.Latin1.GetString(bytes).TrimEnd('\0', ' ');
    }
  }

  private S5Node Root => this._nodes[S5Geometry.RootInode];

  private void Report(string damage) => this.Damage ??= damage;

  /// <summary>Whether no file, folder or pointer block has a block.</summary>
  public bool IsUnused(uint block) => !this._claimed[(int)(block - this.Geometry.FirstDataBlock)];

  // ── folders ─────────────────────────────────────────────────────────────

  private void ReadTree() {
    var root = this.ReadNode(S5Geometry.RootInode);
    if (!root.IsFolder) throw new InvalidDataException($"{this.Geometry.Name}: the root inode is not a folder.");

    var pending = new Stack<(string Prefix, uint Inode, IReadOnlyList<(uint Inode, string Name)> Names, int Next)>();
    pending.Push(("", S5Geometry.RootInode, this.ReadFolder(root, S5Geometry.RootInode, "the root folder"), 0));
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
        if (node.IsFolder && known) {
          this.Report($"the folder '{path}' has more than one place in the tree");
          continue;
        }
        this._entries.Add(new S5Entry(path, node));
        if (!node.IsFolder) continue;

        pending.Push(folder with { Next = i + 1 });
        pending.Push((path + "/", number, this.ReadFolder(node, folder.Inode, $"the folder '{path}'"), 0));
        break;
      }
    }
  }

  /// <summary>The names in a folder but its own two, which are checked here. Without a parent any is right.</summary>
  private List<(uint Inode, string Name)> ReadFolder(S5Node folder, uint? parent, string what) {
    var names = new List<(uint, string)>();
    var g = this.Geometry;
    var held = folder.Runs.Sum(r => (long)r.Count) * g.BlockSize;
    if (folder.Problem != null || folder.HasGaps || folder.Inode.Size > held || folder.Inode.Size % S5Geometry.EntrySize != 0)
      folder.Problem ??= "it has gaps or an impossible length";

    // No more entries than inodes with many names each can fill; more is a damaged length.
    var content = new byte[Math.Min(Math.Min(held, folder.Inode.Size), 1 << 26)];
    this.Read(folder, 0, content);
    var seen = new HashSet<string>(StringComparer.Ordinal);
    for (var at = 0; at + S5Geometry.EntrySize <= content.Length; at += S5Geometry.EntrySize) {
      var record = content.AsSpan(at, S5Geometry.EntrySize);
      uint inode = g.Read16(record);
      var name = MinixName.Decode(record[2..]);
      if (at < 2 * S5Geometry.EntrySize) {
        var (wantedName, wantedInode) = at == 0 ? (".", folder.Inode.Number) : ("..", parent ?? inode);
        if (name != wantedName || inode != wantedInode || inode == 0 || inode > g.InodeCount) {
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
    if (content.Length < 2 * S5Geometry.EntrySize) folder.Problem ??= "it is too short";
    if (folder.Problem != null) this.Report($"{what}: {folder.Problem}");
    return names;
  }

  // ── inodes and blocks ───────────────────────────────────────────────────

  private S5Node ReadNode(uint number) {
    if (this._nodes.TryGetValue(number, out var known)) return known;
    var g = this.Geometry;
    var at = g.InodeOffset(number);
    var inode = new S5Inode(number, g, this._image.Read(at, S5Geometry.InodeSize));
    var node = new S5Node(inode);
    this._nodes.Add(number, node);
    if (inode.Kind is S5Kind.Free or S5Kind.Unknown) {
      node.Problem = inode.Kind == S5Kind.Free ? $"its inode {number} is free" : $"its inode {number} has no known type";
      return node;
    }
    if (!inode.HasBlocks) {
      if (inode.Size != 0) node.Problem = "it is no file, but has a length";
      return node;
    }

    var block = 0L;
    for (var slot = 0; slot < S5Geometry.PointerSlots; ++slot)
      this.Follow(node, inode.GetPointer(slot), Math.Max(0, slot - S5Geometry.DirectBlocks + 1), ref block, at + S5Geometry.PointersAt + slot * 3, 3);
    if (this.BlocksOf(inode) > block) node.Problem ??= "it is longer than its pointers reach";
    this.CheckContent(node);
    return node;
  }

  private long BlocksOf(S5Inode inode) => ((long)inode.Size + this.Geometry.BlockSize - 1) / this.Geometry.BlockSize;

  /// <summary>What the bytes say about the type: a link is a short text, and only a folder begins with itself.</summary>
  private void CheckContent(S5Node node) {
    var inode = node.Inode;
    if (node.Problem != null) return;
    if (inode.Kind == S5Kind.Link) {
      if (inode.Size is 0 or > LongestLink) { node.Problem = "a link with an impossible length"; return; }
      var target = new byte[inode.Size];
      this.Read(node, 0, target);
      if (target.AsSpan(0, target.Length - 1).Contains((byte)0)) node.Problem = "a link with an impossible target";
    } else if (inode.Kind == S5Kind.File && inode.Size >= 2 * S5Geometry.EntrySize) {
      var start = new byte[2 * S5Geometry.EntrySize];
      this.Read(node, 0, start);
      if (this.Geometry.Read16(start) == inode.Number && MinixName.Decode(start.AsSpan(2, S5Geometry.NameLength)) == "."
          && MinixName.Decode(start.AsSpan(S5Geometry.EntrySize + 2, S5Geometry.NameLength)) == "..")
        node.Problem = "it is marked as a file, but is a folder";
    }
  }

  /// <summary>Takes in what a pointer names: a block of the file, or below depth 0 a block of pointers.</summary>
  private void Follow(S5Node node, uint block, int depth, ref long at, long pointer, int pointerSize) {
    var g = this.Geometry;
    var reach = 1L;
    for (var i = 0; i < depth; ++i) reach *= g.PointersPerBlock;
    if (block == 0) {
      if (at < this.BlocksOf(node.Inode)) node.HasGaps = true;
      at += reach;
      return;
    }
    if (block < g.FirstDataBlock || block >= g.BlockCount) {
      node.Problem ??= $"it names block {block}, which is not one for files";
      at += reach;
      return;
    }

    var bit = (int)(block - g.FirstDataBlock);
    if (this._claimed[bit]) {
      this._contested.Add(block);
      node.Problem ??= $"it names block {block}, which is in use already";
      at += reach;
      return;
    }
    this._claimed[bit] = true;
    if (g.OffsetOf(block + 1L) > this._image.Length) node.Problem ??= "a part of it lies behind the end of the image";
    if (at >= this.BlocksOf(node.Inode)) node.Problem ??= "it has blocks behind its end";

    if (depth > 0) {
      node.PointerBlocks.Add(block);
      var pointers = this._image.Read(g.OffsetOf(block), g.BlockSize);
      for (var i = 0; i < g.PointersPerBlock; ++i) this.Follow(node, g.ReadPointer(pointers.AsSpan(i * g.PointerSize)), depth - 1, ref at, g.OffsetOf(block) + i * g.PointerSize, g.PointerSize);
      return;
    }

    if (node.Runs is [.., var last] && last.Block + last.Count == block && last.At + last.Count == at && last.PointerSize == pointerSize && last.Pointer + (long)last.Count * pointerSize == pointer)
      node.Runs[^1] = last with { Count = last.Count + 1 };
    else
      node.Runs.Add(new S5Run(block, 1, pointer, pointerSize, at));
    ++at;
  }

  /// <summary>Inodes that are in use but have no name, as a crash leaves them behind; their blocks are in use too.</summary>
  private void ReadNamelessInodes() {
    var table = this._image.Read(this.Geometry.InodeTable, (int)(this.Geometry.InodeCount * (long)S5Geometry.InodeSize));
    for (uint number = 1; number <= this.Geometry.InodeCount; ++number) {
      if (this._nodes.ContainsKey(number)) continue;
      if (this.Geometry.Read32(table.AsSpan((int)(number - 1) * S5Geometry.InodeSize)) == 0) {
        if (number > S5Geometry.RootInode) this._freeInodes.Add(number);
        continue;
      }
      var node = this.ReadNode(number);
      if (number == BadBlocksInode) {
        node.Names = node.Inode.Names;
        if (node.Problem != null) this.Report($"the list of bad blocks: {node.Problem}");
        continue;
      }
      this.Report($"inode {number} is in use, but has no name");
      if (!node.IsFolder) continue;
      // The names in there count as well, or a file could seem to have all of its own elsewhere.
      foreach (var (inode, _) in this.ReadFolder(node, null, $"the folder in inode {number}"))
        if (inode <= this.Geometry.InodeCount) ++this.ReadNode(inode).Names;
    }
  }

  // ── free blocks ─────────────────────────────────────────────────────────

  /// <summary>Follows the list of free blocks. False if it leads out of the volume, in a circle, or nowhere.</summary>
  private bool ReadFreeList() {
    var (g, f) = (this.Geometry, this.Geometry.Fields);
    var at = g.Start + f.At;
    var count = g.Read16(this._image.Read(at + f.FreeCount, 2));
    var numbers = this._image.Read(at + f.Free, f.FreeSlots * 4);
    while (true) {
      // Coherent ends the list with an empty part. The Seventh Edition has none in the superblock once all is taken.
      if (count == 0) return g.Layout == S5Layout.Coherent || g.Layout == S5Layout.V7 && this._chunks.Count == 0;
      if (count > f.FreeSlots) return false;
      for (var i = 0; i < count; ++i) {
        var block = g.Read32(numbers.AsSpan(i * 4));
        if (i == 0 && block == 0) continue;
        if (block < g.FirstDataBlock || block >= g.BlockCount || this._listed[(int)(block - g.FirstDataBlock)]) return false;
        this._listed[(int)(block - g.FirstDataBlock)] = true;
      }
      var next = g.Read32(numbers);
      if (next == 0) return true;
      if (g.OffsetOf(next + 1L) > this._image.Length) return false;
      this._chunks.Add(next);
      var chunk = this._image.Read(g.OffsetOf(next), f.ChunkNumbers + f.FreeSlots * 4);
      count = g.Read16(chunk);
      numbers = chunk[f.ChunkNumbers..];
    }
  }

  // ── judgement ───────────────────────────────────────────────────────────

  /// <summary>Compares the blocks and names that were found with what the volume says about them.</summary>
  private void Judge() {
    var (unused, lost, both) = (0L, 0L, new HashSet<uint>());
    for (var i = 0; i < this._claimed.Length; ++i) {
      if (!this._claimed[i]) ++unused;
      if (!this._claimed[i] && !this._listed[i]) ++lost;
      if (this._claimed[i] && this._listed[i]) both.Add(this.Geometry.FirstDataBlock + (uint)i);
    }
    this.UnusedBlocks = (uint)unused;
    var isCounted = this.Geometry.CountsFreeBlocks && unused == this._freeBlocks;
    this.IsListExact = this.IsListSound && lost == 0 && both.Count == 0 && (isCounted || !this.Geometry.CountsFreeBlocks);

    // Blocks the superblock counts as free are not lost, even where the list does not lead to them.
    var mayMissBlocks = !this.Geometry.IsLegacy && this.Geometry.ReadOnly == null && lost > 0 && !isCounted && (this.IsListSound || this.Geometry.CountsFreeBlocks);
    var folderIsDamaged = this._nodes.Values.Any(n => n is { IsFolder: true, Problem: not null });
    foreach (var node in this._nodes.Values) {
      if (this._contested.Count > 0 && FirstBlockIn(node, this._contested) is { } twice) node.Problem ??= $"block {twice} is named twice";
      if (this.IsListSound && both.Count > 0 && FirstBlockIn(node, both) is { } free) node.Problem ??= $"its block {free} is listed as free";
      if (mayMissBlocks && node.HasGaps) node.Problem ??= "one of its gaps may be a lost block";
      // Names in a folder that cannot be read are missing here, which is no fault of the file.
      // The root of a Coherent volume counts once more than it has names; mkfs does that, and fsck wants it.
      if (this.Geometry.Layout == S5Layout.Coherent && node == this.Root && node.Names + 1 == node.Inode.Names) continue;
      if (this.Geometry.CountsNames && (node.Names > node.Inode.Names || (node.Names < node.Inode.Names && !folderIsDamaged))) node.Problem ??= $"it has {node.Names} names, but its inode says {node.Inode.Names}";
    }

    if (this.Root.Problem is { } root) this.Report($"the root folder: {root}");
    foreach (var (path, node) in this._entries)
      if (node.Problem != null) this.Report($"'{path}': {node.Problem}");
  }

  private static uint? FirstBlockIn(S5Node node, HashSet<uint> blocks) {
    foreach (var run in node.Runs)
      for (var i = 0u; i < run.Count; ++i)
        if (blocks.Contains(run.Block + i)) return run.Block + i;
    foreach (var block in node.PointerBlocks)
      if (blocks.Contains(block)) return block;
    return null;
  }

  // ── content ─────────────────────────────────────────────────────────────

  /// <summary>Throws when the content of an entry is not known to be right.</summary>
  public void RequireSound(string path, S5Node node) {
    if (node.Problem is { } problem) throw new InvalidDataException($"{this.Geometry.Name}: '{path}' is damaged: {problem}.");
  }

  /// <summary>The length of the content; that of a link is the length of its target.</summary>
  public long LengthOf(S5Node node) {
    if (node.Inode.Kind != S5Kind.Link || node.Inode.Size == 0) return node.Inode.HasBlocks ? node.Inode.Size : 0;
    Span<byte> last = stackalloc byte[1];
    this.Read(node, node.Inode.Size - 1, last);
    return last[0] == 0 ? node.Inode.Size - 1 : node.Inode.Size;
  }

  /// <summary>Writes a file to where the output stands. Gaps are left as such where the output can be longer than what was written to it.</summary>
  public void CopyTo(S5Node node, Stream output) {
    if (!node.Inode.HasBlocks) return;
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
      var from = run.At * this.Geometry.BlockSize;
      if (from >= size) break;
      Gap(from);
      var length = Math.Min((long)run.Count * this.Geometry.BlockSize, size - from);
      this._image.CopyTo(this.Geometry.OffsetOf(run.Block), output, length);
      done = from + length;
    }
    Gap(size);
    if (skips && output.Length < start + size) output.SetLength(start + size);
  }

  /// <summary>Reads from a file; gaps read as zeros.</summary>
  private void Read(S5Node node, long offset, Span<byte> destination) {
    destination.Clear();
    foreach (var run in node.Runs) {
      var from = run.At * this.Geometry.BlockSize;
      var to = from + (long)run.Count * this.Geometry.BlockSize;
      var first = Math.Max(from, offset);
      var last = Math.Min(to, offset + destination.Length);
      if (first < last) this._image.Read(this.Geometry.OffsetOf(run.Block) + first - from, destination[(int)(first - offset)..(int)(last - offset)]);
    }
  }

  // ── layout ──────────────────────────────────────────────────────────────

  /// <summary>Everything on the image: the structures, the runs of each file under its first name, and what is free.</summary>
  /// <param name="keepsList">Whether the blocks that hold the free list count as structure. They do not where the list is built anew.</param>
  public List<DefragBlockInfo> Layout(bool keepsList) {
    var g = this.Geometry;
    long size = g.BlockSize;
    var result = new List<DefragBlockInfo>();
    if (g.Start > 0) result.Add(new(0, g.Start, DefragBlockKind.MetadataReserved, "boot track"));
    result.Add(new(g.Start, g.FirstDataBlock * size, DefragBlockKind.MetadataReserved, "boot block, superblock and inode table"));
    var names = new Dictionary<S5Node, string>();
    foreach (var (path, node) in this._entries) names.TryAdd(node, path);
    foreach (var node in names.Keys.Concat(this._nodes.Values.Where(n => !names.ContainsKey(n)))) {
      var movable = !node.IsFolder && names.ContainsKey(node);
      foreach (var block in node.PointerBlocks) result.Add(new(g.OffsetOf(block), size, DefragBlockKind.MetadataReserved, "indirect:" + node.Inode.Number));
      foreach (var run in node.Runs)
        result.Add(new(g.OffsetOf(run.Block), run.Count * size, movable ? DefragBlockKind.Used : DefragBlockKind.MetadataReserved, movable ? names[node] : "inode:" + node.Inode.Number));
    }

    // Free is what nothing has, whether the list knows it or not, but for the blocks that hold the list.
    var chunks = keepsList && this.IsListSound ? this._chunks.ToHashSet() : [];
    foreach (var chunk in chunks) result.Add(new(g.OffsetOf(chunk), size, DefragBlockKind.MetadataReserved, "free list"));
    for (var block = g.FirstDataBlock; block < g.BlockCount;) {
      var from = block++;
      if (!this.IsUnused(from) || chunks.Contains(from)) continue;
      while (block < g.BlockCount && this.IsUnused(block) && !chunks.Contains(block)) ++block;
      result.Add(new(g.OffsetOf(from), (block - from) * size, DefragBlockKind.Free));
    }

    // What lies behind the volume is not its own.
    if (this._image.Length > g.End) result.Add(new(g.End, this._image.Length - g.End, DefragBlockKind.MetadataReserved, "behind the volume"));
    return result;
  }

  /// <summary>Where the volume holds something that nobody can read any more.</summary>
  /// <param name="tails">Whether what lies between the end of a file and that of its last block counts.</param>
  /// <param name="deleted">Whether inodes and names that are free count.</param>
  public IEnumerable<(long Offset, long Length)> Unused(bool tails, bool deleted) {
    var g = this.Geometry;
    foreach (var extent in this.Layout(keepsList: true))
      if (extent.Kind == DefragBlockKind.Free) yield return (extent.Offset, extent.Length);
    foreach (var chunk in this.IsListSound ? this._chunks : []) {
      // Behind the last number of a chunk lies what the block held before.
      var count = g.Read16(this._image.Read(g.OffsetOf(chunk), 2));
      var end = g.Fields.ChunkNumbers + count * 4;
      yield return (g.OffsetOf(chunk) + end, g.BlockSize - end);
    }

    foreach (var node in this._nodes.Values) {
      if (tails && node.Runs is [.., var last] && (last.At + last.Count) * g.BlockSize is var end && end > node.Inode.Size)
        yield return (g.OffsetOf(last.Block + (long)last.Count) - (end - node.Inode.Size), end - node.Inode.Size);
      if (!deleted || !node.IsFolder) continue;
      foreach (var run in node.Runs)
        for (var at = 0L; at < (long)run.Count * g.BlockSize; at += S5Geometry.EntrySize) {
          if (run.At * g.BlockSize + at >= node.Inode.Size) break;
          var offset = g.OffsetOf(run.Block) + at;
          if (g.Read16(this._image.Read(offset, 2)) == 0) yield return (offset, S5Geometry.EntrySize);
        }
    }

    if (!deleted) yield break;
    foreach (var number in this._freeInodes) yield return (g.InodeOffset(number), S5Geometry.InodeSize);
  }

  // ── rebuilding ──────────────────────────────────────────────────────────

  /// <summary>What a volume that is laid out anew from names and contents would lose, or null.</summary>
  public string? LostByRebuilding() {
    var fullFolders = this._entries.Select(e => e.Path.LastIndexOf('/') is var slash and >= 0 ? e.Path[..slash] : "").ToHashSet(StringComparer.Ordinal);
    foreach (var (path, node) in this._entries) {
      if (node.Inode.Kind is not (S5Kind.File or S5Kind.Folder)) return $"'{path}' is a link or a device";
      if (node.IsFolder && !fullFolders.Contains(path)) return $"the folder '{path}' is empty";
    }
    foreach (var (path, node) in this._entries) {
      var inode = node.Inode;
      // This library gives a file one time only, and another system changes at least one of the three.
      if (inode.Owner != 0 || inode.Group != 0 || inode.Mode != (node.IsFolder ? 0x41ED : 0x81A4)
          || !node.IsFolder && (inode.ModifyTime != inode.ChangeTime || inode.ModifyTime != inode.AccessTime))
        return $"'{path}' has an owner, rights or times of its own";
    }
    return null;
  }

  public void Dispose() => this._image.Dispose();
}
