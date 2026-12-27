using System.Buffers.Binary;

namespace Compression.Core.DiskImage.Lvm;

/// <summary>
/// The metadata of a thin pool: which data block holds each block of each thin volume.
/// </summary>
/// <remarks>Layout: <c>docs/LVM2-ON-DISK.md</c>, "Thin-pool metadata".</remarks>
internal sealed class LvmThinPool {
  private const int BlockSize = 4096;
  private const int HeaderSize = 32;
  private const ulong Magic = 27022010;

  /// <summary>Far above what a 16 GiB metadata device, the largest there is, can nest.</summary>
  private const int MaxDepth = 16;

  /// <summary>4 MiB of nodes; one leaf maps 252 blocks, so sequential reading hardly misses.</summary>
  private const int MaxCachedNodes = 1024;

  private readonly Dictionary<long, byte[]> _nodes = [];
  private readonly Stream _metadata;
  private readonly long _root;

  /// <exception cref="InvalidDataException">The metadata volume has no thin-pool superblock.</exception>
  public LvmThinPool(Stream metadata, Stream data) {
    this._metadata = metadata;
    this.Data = data;
    var super = this.ReadBlock(0);
    if (BinaryPrimitives.ReadUInt64LittleEndian(super.AsSpan(32)) != Magic)
      throw new InvalidDataException("LVM2: the thin pool has no metadata superblock.");
    this._root = BinaryPrimitives.ReadInt64LittleEndian(super.AsSpan(320));
    var sectors = BinaryPrimitives.ReadUInt32LittleEndian(super.AsSpan(336));
    if (sectors is < 128 or > 1 << 21)
      throw new InvalidDataException($"LVM2: thin-pool block size of {sectors} sectors.");
    this.DataBlockSize = sectors * 512L;
  }

  /// <summary>The data volume of the pool.</summary>
  public Stream Data { get; }

  /// <summary>Bytes per block of a thin volume.</summary>
  public long DataBlockSize { get; }

  /// <summary>Where the mapping tree of a thin volume starts.</summary>
  /// <exception cref="InvalidDataException">The volume is not in the pool, or the tree is damaged.</exception>
  public long RootOf(long deviceId) => this.Find(this._root, deviceId)
    ?? throw new InvalidDataException($"LVM2: the thin pool does not know device {deviceId}.");

  /// <summary>The block of <see cref="Data"/> holding a block of a thin volume, or null when it is not mapped.</summary>
  /// <param name="root">The volume's <see cref="RootOf"/>.</param>
  /// <param name="block">The block of the thin volume.</param>
  public long? Map(long root, long block)
    => this.Find(root, block) is { } value ? (long)((ulong)value >> 24) : null; // low 24 bits: time of the mapping

  private long? Find(long root, long key) {
    var at = root;
    for (var depth = 0; depth < MaxDepth; ++depth) {
      var node = this.ReadNode(at);
      var count = (int)BinaryPrimitives.ReadUInt32LittleEndian(node.AsSpan(16));
      var slots = (int)BinaryPrimitives.ReadUInt32LittleEndian(node.AsSpan(20));

      // The last entry whose key is not above the one sought.
      int low = 0, high = count;
      while (low < high) {
        var middle = (low + high) / 2;
        if (BinaryPrimitives.ReadInt64LittleEndian(node.AsSpan(HeaderSize + middle * 8)) <= key)
          low = middle + 1;
        else
          high = middle;
      }
      if (low == 0)
        return null;

      var found = BinaryPrimitives.ReadInt64LittleEndian(node.AsSpan(HeaderSize + (low - 1) * 8));
      var value = BinaryPrimitives.ReadInt64LittleEndian(node.AsSpan(HeaderSize + (slots + low - 1) * 8));
      if ((BinaryPrimitives.ReadUInt32LittleEndian(node.AsSpan(4)) & 2) != 0)
        return found == key ? value : null;
      at = value;
    }
    throw new InvalidDataException("LVM2: the thin-pool mapping tree is damaged.");
  }

  private byte[] ReadNode(long number) {
    if (this._nodes.TryGetValue(number, out var known))
      return known;

    var node = this.ReadBlock(number);
    var slots = BinaryPrimitives.ReadUInt32LittleEndian(node.AsSpan(20));
    if (BinaryPrimitives.ReadUInt32LittleEndian(node.AsSpan(16)) > slots || slots > (BlockSize - HeaderSize) / 16
        || BinaryPrimitives.ReadUInt32LittleEndian(node.AsSpan(24)) != 8)
      throw new InvalidDataException("LVM2: a node of the thin-pool mapping tree is damaged.");
    if (this._nodes.Count >= MaxCachedNodes)
      this._nodes.Clear();
    return this._nodes[number] = node;
  }

  private byte[] ReadBlock(long number) {
    if (number < 0 || number >= this._metadata.Length / BlockSize)
      throw new InvalidDataException("LVM2: a thin-pool metadata block lies outside its volume.");
    var block = new byte[BlockSize];
    this._metadata.Position = number * BlockSize;
    this._metadata.ReadExactly(block);
    return block;
  }
}

/// <summary>A thin volume: mapped blocks from the pool, the rest zeros or the external origin.</summary>
internal sealed class LvmThinStream(LvmThinPool pool, long deviceId, Stream? externalOrigin, long length) : LvmReadOnlyStream(length) {
  private readonly long _root = pool.RootOf(deviceId);

  /// <inheritdoc/>
  protected override int ReadMapped(long offset, Span<byte> buffer) {
    var (block, inside) = Math.DivRem(offset, pool.DataBlockSize);
    var count = (int)Math.Min(buffer.Length, pool.DataBlockSize - inside);
    if (pool.Map(this._root, block) is { } mapped) {
      ReadExactly(pool.Data, checked(mapped * pool.DataBlockSize) + inside, buffer[..count]);
      return count;
    }

    // An external origin may be shorter than the volume that stands on it.
    var fromOrigin = externalOrigin is null ? 0 : (int)Math.Clamp(externalOrigin.Length - offset, 0, count);
    if (fromOrigin > 0)
      ReadExactly(externalOrigin!, offset, buffer[..fromOrigin]);
    buffer[fromOrigin..count].Clear();
    return count;
  }
}
