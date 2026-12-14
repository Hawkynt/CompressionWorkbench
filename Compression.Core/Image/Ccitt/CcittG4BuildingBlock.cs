using System.Buffers.Binary;
using Compression.Registry;

namespace Compression.Core.Image.Ccitt;

/// <summary>
/// Exposes CCITT Group 4 (ITU-T T.6) as a benchmarkable building block, reading the input as a
/// bilevel raster of <see cref="RowBits"/>-pixel rows.
/// </summary>
/// <remarks>
/// T.6 codes pictures, not byte streams, so the block frames its input: a 4-byte little-endian
/// length, then the Group 4 coding of the bytes laid out as rows of <see cref="RowBytes"/> bytes,
/// the last row padded with white. It pays off where neighbouring rows repeat each other.
/// </remarks>
public sealed class CcittG4BuildingBlock : IBuildingBlock {
  /// <summary>Pixels per row of the raster the input is read as.</summary>
  public const int RowBits = 1024;

  /// <summary>Bytes per row of the raster the input is read as.</summary>
  public const int RowBytes = RowBits / 8;

  /// <inheritdoc/>
  public string Id => "BB_CcittG4";
  /// <inheritdoc/>
  public string DisplayName => "CCITT Group 4";
  /// <inheritdoc/>
  public string Description => "ITU-T T.6 bilevel image coding (fax Group 4, TIFF compression 4) over 1024-pixel rows";
  /// <inheritdoc/>
  public AlgorithmFamily Family => AlgorithmFamily.Entropy;

  /// <inheritdoc/>
  public byte[] Compress(ReadOnlySpan<byte> data) {
    var rows = (data.Length + RowBytes - 1) / RowBytes;
    var raster = new byte[rows * RowBytes];
    data.CopyTo(raster);

    var coded = CcittG4Encoder.Encode(raster, RowBits, rows);
    var result = new byte[4 + coded.Length];
    BinaryPrimitives.WriteInt32LittleEndian(result, data.Length);
    coded.CopyTo(result, 4);
    return result;
  }

  /// <inheritdoc/>
  public byte[] Decompress(ReadOnlySpan<byte> data) {
    if (data.Length < 4)
      throw new InvalidDataException("CCITT Group 4 block: missing length header.");

    var length = BinaryPrimitives.ReadInt32LittleEndian(data);
    if (length < 0)
      throw new InvalidDataException("CCITT Group 4 block: negative length.");

    var rows = (int)(((long)length + RowBytes - 1) / RowBytes);
    var raster = CcittG4Decoder.Decode(data[4..].ToArray(), RowBits, rows, out var decodedRows);
    if ((long)decodedRows * RowBytes < length)
      throw new InvalidDataException($"CCITT Group 4 block: coding ends after {decodedRows} of {rows} rows.");

    return raster.AsSpan(0, length).ToArray();
  }
}
