using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using FileSystem.MinixFs;

namespace FileSystem.SysV;

/// <summary>Lays out a new volume, with blocks of 1024 bytes, or 512 where the system knows no others.</summary>
internal sealed class S5Writer(S5Layout layout) {
  private int BlockSize { get; } = layout is S5Layout.Coherent or S5Layout.V7 ? 512 : 1024;
  private int PointersPerBlock => this.BlockSize / 4;

  /// <summary>Blocks left for additions.</summary>
  private const int SpareBlocks = 49;

  private sealed class Node {
    public uint Inode;
    public bool IsFolder;
    public byte[] Data = [];
    public uint Time;
    public int Names = 1;
    public Node? Parent;
    public readonly List<KeyValuePair<string, Node>> Children = [];
    public readonly Dictionary<string, Node> Index = new(StringComparer.Ordinal);
  }

  private readonly List<(string Name, byte[] Data, uint Time)> _files = [];

  public string Label { get; set; } = "";

  /// <summary>Whether blocks of zeros are left out. A pointer of 0 stands for one.</summary>
  public bool MakeSparse { get; init; }

  /// <summary>Whether files of the same content are stored once, under several names.</summary>
  public bool DeduplicateWithLinks { get; init; }

  /// <param name="time">When the file was changed, or 0 for now.</param>
  public void AddFile(string path, byte[] data, uint time = 0) => this._files.Add((path, data, time));

  public void WriteTo(Stream output) {
    var name = this.Shape(0, 0).Name;
    var (folders, files) = this.BuildTree(name);

    // Folders first, then files: the root is inode 2, and 1 belongs to bad blocks.
    var next = S5Geometry.RootInode;
    foreach (var folder in folders) folder.Inode = next++;
    var stored = new List<Node>(files.Count);
    var contents = new Dictionary<string, Node>(StringComparer.Ordinal);
    foreach (var file in files) {
      var key = this.DeduplicateWithLinks ? file.Data.Length.ToString(CultureInfo.InvariantCulture) + ":" + Convert.ToHexString(SHA256.HashData(file.Data)) : "";
      if (this.DeduplicateWithLinks && contents.TryGetValue(key, out var first) && first.Names < S5Geometry.MaxNames) {
        file.Inode = first.Inode;
        ++first.Names;
        continue;
      }
      file.Inode = next++;
      contents[key] = file;
      stored.Add(file);
    }
    if (next - 1 > ushort.MaxValue) throw new InvalidOperationException($"{name}: a volume holds at most {ushort.MaxValue - 1:N0} files and folders.");

    var inodesPerBlock = (uint)this.BlockSize / S5Geometry.InodeSize;
    var firstDataBlock = S5Geometry.FirstInodeBlock + (next - 1 + inodesPerBlock - 1) / inodesPerBlock;
    var nodes = folders.Concat(stored).ToList();
    var geometry = this.Shape(firstDataBlock, firstDataBlock + 1);
    foreach (var folder in folders) folder.Data = Records(folder, geometry);

    // What the files take is counted by laying them out with nowhere to write to.
    var end = firstDataBlock;
    foreach (var node in nodes) this.Place(node, null, geometry, ref end);
    geometry = this.Shape(firstDataBlock, end + SpareBlocks);
    if (geometry.End > Array.MaxLength || geometry.BlockCount > S5Geometry.MaxBlocks) throw new InvalidOperationException($"{name}: the files are too large for a volume.");

    var bytes = new byte[geometry.End];
    var now = (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    var block = firstDataBlock;
    foreach (var node in nodes) {
      var inode = S5Inode.Create(node.Inode, geometry, (ushort)(node.IsFolder ? 0x41ED : 0x81A4), node.Time == 0 ? now : node.Time);
      inode.Names = checked((ushort)(node.IsFolder ? (layout == S5Layout.Coherent && node.Parent == null ? 3 : 2) + node.Children.Count(c => c.Value.IsFolder) : node.Names));
      inode.Size = (uint)node.Data.Length;
      var slots = this.Place(node, bytes, geometry, ref block);
      for (var i = 0; i < slots.Length; ++i) inode.SetPointer(i, slots[i]);
      inode.Bytes.CopyTo(bytes.AsSpan((int)geometry.InodeOffset(node.Inode)));
    }

    using var image = new MemoryStream(bytes);
    var superblock = S5Superblock.Create(image, geometry, layout == S5Layout.Coherent ? S5Geometry.CoherentLabel : this.Label.Length == 0 ? [] : S5Geometry.LabelBytes(this.Label), now);
    superblock.Rebuild(b => b >= end);
    superblock.ListInodes([.. Enumerable.Range((int)next, (int)(geometry.InodeCount + 1 - next)).Select(i => (uint)i)]);
    superblock.Write();
    output.Write(bytes);
  }

  private S5Geometry Shape(uint firstDataBlock, long blocks) => new() {
    Layout = layout, Order = layout is S5Layout.Coherent or S5Layout.V7 ? S5Order.Pdp : S5Order.Little, Start = 0, BlockSize = this.BlockSize, FirstDataBlock = firstDataBlock, BlockCount = blocks,
  };

  private (List<Node> Folders, List<Node> Files) BuildTree(string format) {
    var root = new Node { IsFolder = true };
    var (folders, files) = (new List<Node> { root }, new List<Node>());
    foreach (var (path, data, time) in this._files) {
      var parts = MinixName.Split(path, S5Geometry.NameLength);
      if (parts.Count == 0) continue;
      var folder = root;
      foreach (var part in parts[..^1]) {
        if (!folder.Index.TryGetValue(part, out var inner)) folders.Add(inner = AddChild(folder, part, new Node { IsFolder = true }));
        else if (!inner.IsFolder) throw new InvalidOperationException($"{format}: '{part}' in '{path}' is both a file and a folder.");
        folder = inner;
      }
      if (folder.Index.ContainsKey(parts[^1])) throw new InvalidOperationException($"{format}: duplicate entry '{path}': names have at most {S5Geometry.NameLength} bytes.");
      files.Add(AddChild(folder, parts[^1], new Node { Data = data, Time = time }));
    }
    return (folders, files);
  }

  private static Node AddChild(Node folder, string name, Node child) {
    child.Parent = folder;
    folder.Children.Add(new(name, child));
    folder.Index.Add(name, child);
    return child;
  }

  private static byte[] Records(Node folder, S5Geometry geometry) {
    var records = new byte[(folder.Children.Count + 2) * S5Geometry.EntrySize];
    var at = 0;
    void Add(uint inode, string name) {
      geometry.Write16(records.AsSpan(at), (ushort)inode);
      Encoding.UTF8.GetBytes(name).CopyTo(records.AsSpan(at + 2));
      at += S5Geometry.EntrySize;
    }
    Add(folder.Inode, ".");
    Add((folder.Parent ?? folder).Inode, "..");
    foreach (var (name, child) in folder.Children) Add(child.Inode, name);
    return records;
  }

  /// <summary>Gives a file its blocks, and returns the pointers of its inode. Without an image the blocks are only counted.</summary>
  private uint[] Place(Node node, byte[]? image, S5Geometry geometry, ref uint next) {
    var data = node.Data;
    var blocks = new uint[(data.Length + this.BlockSize - 1) / this.BlockSize];
    for (var i = 0; i < blocks.Length; ++i) {
      var content = data.AsSpan(i * this.BlockSize, Math.Min(this.BlockSize, data.Length - i * this.BlockSize));
      if (this.MakeSparse && !node.IsFolder && !content.ContainsAnyExcept((byte)0)) continue;
      blocks[i] = next++;
      if (image != null) content.CopyTo(image.AsSpan((int)geometry.OffsetOf(blocks[i])));
    }

    var slots = new uint[S5Geometry.PointerSlots];
    blocks.AsSpan(0, Math.Min(blocks.Length, S5Geometry.DirectBlocks)).CopyTo(slots);
    var at = S5Geometry.DirectBlocks;
    for (var depth = 1; depth <= 3 && at < blocks.Length; ++depth) slots[S5Geometry.DirectBlocks + depth - 1] = this.PlacePointers(blocks, ref at, depth, image, geometry, ref next);
    return slots;
  }

  private uint PlacePointers(uint[] blocks, ref int at, int depth, byte[]? image, S5Geometry geometry, ref uint next) {
    var reach = 1L;
    for (var i = 0; i < depth; ++i) reach *= this.PointersPerBlock;
    var end = (int)Math.Min(blocks.Length, at + reach);
    // A block of pointers that would name nothing is left out as well.
    if (!blocks.AsSpan(at, end - at).ContainsAnyExcept(0u)) {
      at = end;
      return 0;
    }

    var own = next++;
    for (var i = 0; i < this.PointersPerBlock && at < end; ++i) {
      var pointer = depth == 1 ? blocks[at++] : this.PlacePointers(blocks, ref at, depth - 1, image, geometry, ref next);
      if (image != null) geometry.Write32(image.AsSpan((int)geometry.OffsetOf(own) + i * 4), pointer);
    }
    return own;
  }
}
