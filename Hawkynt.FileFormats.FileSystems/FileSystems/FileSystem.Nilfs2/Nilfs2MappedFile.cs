using System.Buffers.Binary;

namespace FileSystem.Nilfs2;

/// <summary>Sizes that hold for a whole volume.</summary>
internal sealed record Nilfs2Geometry(int BlockSize, long FirstBlock, long BlocksPerSegment, int InodeSize, int AddressSize, int CheckpointSize, int UsageSize, uint Seed) {
  /// <summary>The geometry <c>mkfs.nilfs2</c> gives a volume, whose first 4 KiB belong to no segment.</summary>
  public static Nilfs2Geometry ForNewVolume(int blockSize, long blocksPerSegment, uint seed)
    => new(blockSize, Math.Max(1, 4096 / blockSize), blocksPerSegment, 128, 32, 192, 16, seed);

  public long StartOf(long segment) => segment == 0 ? this.FirstBlock : segment * this.BlocksPerSegment;
  public long EndOf(long segment) => (segment + 1) * this.BlocksPerSegment;
}

/// <summary>A file of a volume, one of its tables or one a user sees, with the blocks that a change gives it.</summary>
internal sealed class Nilfs2MappedFile {
  private readonly Nilfs2Volume? _volume;
  private readonly Nilfs2Inode? _source;
  private readonly int _blockSize;

  public ulong Number { get; }

  /// <summary>The pointers the file has in the checkpoint before.</summary>
  public SortedDictionary<long, ulong> Pointers { get; } = [];

  /// <summary>The pointers to the blocks of its map before.</summary>
  public List<ulong> Nodes { get; } = [];

  /// <summary>Blocks with new content.</summary>
  public SortedDictionary<long, byte[]> Changed { get; } = [];

  /// <summary>New content for the whole file, in place of everything it had.</summary>
  public (string Name, long Size, Func<Stream> Open)? Content { get; set; }

  /// <summary>A file that is not on the volume yet, when <paramref name="source"/> is null.</summary>
  public Nilfs2MappedFile(ulong number, Nilfs2Volume? volume, Nilfs2Inode? source, int blockSize) {
    (this.Number, this._volume, this._source, this._blockSize) = (number, volume, source, blockSize);
    if (volume == null || source == null) return;
    (this.Pointers, this.Nodes) = volume.MapOf(source);
  }

  /// <summary>A block to read from, or null where there is none.</summary>
  public byte[]? Peek(long block)
    => this.Changed.TryGetValue(block, out var bytes) ? bytes
      : this.Pointers.TryGetValue(block, out var pointer) ? this._volume!.ReadPointer(this._source!, pointer) : null;

  /// <summary>A block to write to. One that was not there is empty.</summary>
  public byte[] Open(long block) {
    if (this.Changed.TryGetValue(block, out var bytes)) return bytes;
    bytes = this.Peek(block)?.AsSpan().ToArray() ?? new byte[this._blockSize];
    this.Changed.Add(block, bytes);
    return bytes;
  }
}

/// <summary>
/// A file of numbered entries that are taken and given back, cut into groups: a block counts the
/// free entries of many groups; each group is a block that marks the entries taken, and the entries.
/// </summary>
internal sealed class Nilfs2Pool(Nilfs2MappedFile file, int blockSize, int entrySize, ulong first) {
  private readonly ulong _perBlock = (ulong)(blockSize / entrySize), _perGroup = (ulong)blockSize * 8, _groupsPerDescription = (ulong)blockSize / 4;
  private readonly ulong _first = first;
  private ulong _next = first;

  private ulong BlocksPerGroup => (this._perGroup - 1) / this._perBlock + 2;
  private ulong DescriptionOf(ulong group) => group / this._groupsPerDescription * (this._groupsPerDescription * this.BlocksPerGroup + 1);
  private ulong MarksOf(ulong group) => this.DescriptionOf(group) + 1 + group % this._groupsPerDescription * this.BlocksPerGroup;

  private (long Block, int At) PlaceOf(ulong index) {
    var (group, inGroup) = (index / this._perGroup, index % this._perGroup);
    return ((long)(this.MarksOf(group) + 1 + inGroup / this._perBlock), (int)(inGroup % this._perBlock) * entrySize);
  }

  /// <summary>An entry, to be read.</summary>
  public ReadOnlySpan<byte> Peek(ulong index) {
    var (block, at) = this.PlaceOf(index);
    return (file.Peek(block) ?? throw new InvalidDataException($"entry {index} is missing")).AsSpan(at, entrySize);
  }

  /// <summary>An entry, to be changed.</summary>
  public Span<byte> Open(ulong index) {
    var (block, at) = this.PlaceOf(index);
    return file.Open(block).AsSpan(at, entrySize);
  }

  /// <summary>Takes the next free entry and clears it.</summary>
  public ulong Take() {
    for (var (group, from) = (this._next / this._perGroup, (int)(this._next % this._perGroup)); ; ++group, from = 0) {
      var marks = file.Peek((long)this.MarksOf(group));
      while (marks != null && from < (int)this._perGroup && (marks[from >> 3] >> (from & 7) & 1) != 0) ++from;
      if (from == (int)this._perGroup) continue;

      var index = group * this._perGroup + (ulong)from;
      // Entries before the first one that may be given out count as taken.
      if (marks == null && group == 0)
        for (var reserved = 0ul; reserved < this._first; ++reserved) this.Mark(reserved, true);
      this.Mark(index, true);
      this.Open(index).Clear();
      this._next = index + 1;
      return index;
    }
  }

  /// <summary>Marks an entry that has a fixed number as taken.</summary>
  public void Take(ulong index) => this.Mark(index, true);

  /// <summary>Gives an entry back.</summary>
  public void Free(ulong index) {
    this.Open(index).Clear();
    this.Mark(index, false);
  }

  private void Mark(ulong index, bool isTaken) {
    var (group, inGroup) = (index / this._perGroup, (int)(index % this._perGroup));
    var isNewGroup = file.Peek((long)this.MarksOf(group)) == null;
    var isNewDescription = file.Peek((long)this.DescriptionOf(group)) == null;
    var marks = file.Open((long)this.MarksOf(group));
    var counts = file.Open((long)this.DescriptionOf(group));
    if (isNewDescription)
      for (var at = 0; at < counts.Length; at += 4) BinaryPrimitives.WriteUInt32LittleEndian(counts.AsSpan(at), (uint)this._perGroup);
    var free = counts.AsSpan((int)(group % this._groupsPerDescription) * 4);
    // This library once counted no free entries in groups it did not use.
    if (isNewGroup) BinaryPrimitives.WriteUInt32LittleEndian(free, (uint)this._perGroup);

    var bit = (byte)(1 << (inGroup & 7));
    if ((marks[inGroup >> 3] & bit) != 0 == isTaken) return;
    marks[inGroup >> 3] ^= bit;
    BinaryPrimitives.WriteUInt32LittleEndian(free, BinaryPrimitives.ReadUInt32LittleEndian(free) + (isTaken ? uint.MaxValue : 1));
  }
}
