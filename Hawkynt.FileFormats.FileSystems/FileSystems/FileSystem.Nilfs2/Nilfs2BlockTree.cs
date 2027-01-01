using System.Buffers.Binary;

namespace FileSystem.Nilfs2;

/// <summary>
/// The shape of the map that leads from the block numbers of a file to its blocks: pointers in the
/// inode while the numbers are small, and a tree of blocks with its root in the inode beyond that.
/// </summary>
internal sealed class Nilfs2BlockTree {
  /// <summary>Bytes of an inode that hold the map.</summary>
  internal const int MapBytes = 56;

  private const int PointersInInode = 6;
  private const int NodeHeader = 8, NodePad = 8;
  private const int ChildrenOfRoot = (MapBytes - NodeHeader) / 16;
  private const byte RootFlag = 1;

  /// <summary>A block of the tree. On the lowest level its children are blocks of the file, above it other nodes.</summary>
  internal readonly record struct Node(byte Level, long FirstKey, int FirstChild, int Count);

  /// <summary>The blocks of the tree, the lowest level first.</summary>
  public IReadOnlyList<Node> Nodes { get; }

  private readonly int _blockSize, _rootFirst;
  private readonly IReadOnlyList<long> _keys;

  /// <param name="keys">The block numbers that have a block, in order.</param>
  /// <param name="blockSize">Bytes of a block.</param>
  public Nilfs2BlockTree(IReadOnlyList<long> keys, int blockSize) {
    this._keys = keys;
    this._blockSize = blockSize;
    var nodes = new List<Node>();
    this.Nodes = nodes;
    if (keys.Count == 0 || keys[^1] < PointersInInode) return;

    void AddLevel(byte level, int first, int count, Func<int, long> keyOf) {
      var parts = LevelSize(count, blockSize);
      for (var i = 0; i < parts; ++i) {
        // Evenly filled, so that no node has fewer children than the driver would leave it.
        var (from, to) = ((int)((long)count * i / parts), (int)((long)count * (i + 1) / parts));
        nodes.Add(new(level, keyOf(first + from), first + from, to - from));
      }
    }
    AddLevel(1, 0, keys.Count, i => keys[i]);
    for (byte level = 2; nodes.Count - this._rootFirst > ChildrenOfRoot; ++level) {
      var (first, count) = (this._rootFirst, nodes.Count - this._rootFirst);
      this._rootFirst = nodes.Count;
      AddLevel(level, first, count, i => nodes[i].FirstKey);
    }
  }

  private static int ChildrenOfNode(int blockSize) => (blockSize - NodeHeader - NodePad) / 16;
  private static int LevelSize(int children, int blockSize) => (children - 1) / ChildrenOfNode(blockSize) + 1;

  /// <summary>How many blocks the tree over so many blocks has at most.</summary>
  public static int CountNodes(int keys, int blockSize) {
    var total = 0;
    for (var level = LevelSize(Math.Max(1, keys), blockSize); ; level = LevelSize(level, blockSize)) {
      total += level;
      if (level <= ChildrenOfRoot) return total;
    }
  }

  /// <summary>The content of a block of the tree.</summary>
  public void WriteNode(int index, Span<byte> block, ulong[] blockPointers, ulong[] nodePointers) {
    var node = this.Nodes[index];
    block.Clear();
    this.WriteChildren(block, NodeHeader + NodePad, ChildrenOfNode(this._blockSize), node.Level, node.FirstChild, node.Count, blockPointers, nodePointers);
  }

  /// <summary>The map as it stands in the inode.</summary>
  public void WriteMap(Span<byte> map, ulong[] blockPointers, ulong[] nodePointers) {
    map = map[..MapBytes];
    map.Clear();
    if (this.Nodes.Count == 0) {
      for (var i = 0; i < this._keys.Count; ++i) BinaryPrimitives.WriteUInt64LittleEndian(map[(8 * (1 + (int)this._keys[i]))..], blockPointers[i]);
      return;
    }
    this.WriteChildren(map, NodeHeader, ChildrenOfRoot, (byte)(this.Nodes[^1].Level + 1), this._rootFirst, this.Nodes.Count - this._rootFirst, blockPointers, nodePointers);
    map[0] = RootFlag;
  }

  private void WriteChildren(Span<byte> target, int start, int room, byte level, int first, int count, ulong[] blockPointers, ulong[] nodePointers) {
    target[1] = level;
    BinaryPrimitives.WriteUInt16LittleEndian(target[2..], (ushort)count);
    for (var i = 0; i < count; ++i) {
      BinaryPrimitives.WriteUInt64LittleEndian(target[(start + i * 8)..], (ulong)(level == 1 ? this._keys[first + i] : this.Nodes[first + i].FirstKey));
      BinaryPrimitives.WriteUInt64LittleEndian(target[(start + (room + i) * 8)..], level == 1 ? blockPointers[first + i] : nodePointers[first + i]);
    }
  }
}
