using System.Buffers.Binary;

namespace FileFormat.AndroidSparse;

/// <summary>Parsed sparse-image file header (28 bytes, little-endian).</summary>
/// <param name="Magic">Sparse magic (<c>0x3AFF26ED</c>).</param>
/// <param name="MajorVersion">Major format version.</param>
/// <param name="MinorVersion">Minor format version.</param>
/// <param name="FileHeaderSize">Declared size of the file header (28).</param>
/// <param name="ChunkHeaderSize">Declared size of each chunk header (12).</param>
/// <param name="BlockSize">Block size in bytes (must be a multiple of 4).</param>
/// <param name="TotalBlocks">Number of output blocks in the expanded image.</param>
/// <param name="TotalChunks">Number of chunk records that follow.</param>
/// <param name="ImageChecksum">CRC32 of the expanded image (0 when unused).</param>
internal readonly record struct AndroidSparseHeader(
  uint Magic,
  ushort MajorVersion,
  ushort MinorVersion,
  ushort FileHeaderSize,
  ushort ChunkHeaderSize,
  uint BlockSize,
  uint TotalBlocks,
  uint TotalChunks,
  uint ImageChecksum) {

  /// <summary>Expanded (raw) image length in bytes.</summary>
  public long ExpandedLength => (long)this.TotalBlocks * this.BlockSize;

  /// <summary>Reads a header and refuses what libsparse refuses, except an image of no blocks, which <c>img2simg</c> writes for an empty file.</summary>
  /// <exception cref="InvalidDataException">The header is short, or not one of a sparse image.</exception>
  /// <exception cref="NotSupportedException">The major version is not 1.</exception>
  public static AndroidSparseHeader Parse(ReadOnlySpan<byte> data) {
    if (data.Length < AndroidSparseConstants.FileHeaderSize)
      throw new InvalidDataException("Android sparse: the header is cut short.");
    var header = new AndroidSparseHeader(
      BinaryPrimitives.ReadUInt32LittleEndian(data),
      BinaryPrimitives.ReadUInt16LittleEndian(data[4..]),
      BinaryPrimitives.ReadUInt16LittleEndian(data[6..]),
      BinaryPrimitives.ReadUInt16LittleEndian(data[8..]),
      BinaryPrimitives.ReadUInt16LittleEndian(data[10..]),
      BinaryPrimitives.ReadUInt32LittleEndian(data[12..]),
      BinaryPrimitives.ReadUInt32LittleEndian(data[16..]),
      BinaryPrimitives.ReadUInt32LittleEndian(data[20..]),
      BinaryPrimitives.ReadUInt32LittleEndian(data[24..]));
    if (header.Magic != AndroidSparseConstants.Magic)
      throw new InvalidDataException("Android sparse: the magic number is missing.");
    if (header.MajorVersion != AndroidSparseConstants.MajorVersion)
      throw new NotSupportedException($"Android sparse: major version {header.MajorVersion} is unknown.");
    if (header.FileHeaderSize < AndroidSparseConstants.FileHeaderSize || header.ChunkHeaderSize < AndroidSparseConstants.ChunkHeaderSize)
      throw new InvalidDataException("Android sparse: a header size is too small.");
    if (header.BlockSize == 0 || header.BlockSize % 4 != 0 || (ulong)header.TotalBlocks * header.BlockSize > long.MaxValue)
      throw new InvalidDataException($"Android sparse: a block size of {header.BlockSize} is impossible.");
    return header;
  }

  /// <summary>Writes the 28 bytes of the header.</summary>
  public void Write(Span<byte> target) {
    BinaryPrimitives.WriteUInt32LittleEndian(target, this.Magic);
    BinaryPrimitives.WriteUInt16LittleEndian(target[4..], this.MajorVersion);
    BinaryPrimitives.WriteUInt16LittleEndian(target[6..], this.MinorVersion);
    BinaryPrimitives.WriteUInt16LittleEndian(target[8..], this.FileHeaderSize);
    BinaryPrimitives.WriteUInt16LittleEndian(target[10..], this.ChunkHeaderSize);
    BinaryPrimitives.WriteUInt32LittleEndian(target[12..], this.BlockSize);
    BinaryPrimitives.WriteUInt32LittleEndian(target[16..], this.TotalBlocks);
    BinaryPrimitives.WriteUInt32LittleEndian(target[20..], this.TotalChunks);
    BinaryPrimitives.WriteUInt32LittleEndian(target[24..], this.ImageChecksum);
  }
}
