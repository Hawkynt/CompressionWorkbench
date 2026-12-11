using System.Buffers.Binary;
using Compression.Core.Checksums;

namespace FileFormat.LittleBit;

/// <summary>Calibration activations for one layer: <paramref name="Rows"/> input vectors of <c>d_in</c> values each, row-major.</summary>
/// <param name="Inputs">The activations, <c>Rows × d_in</c>.</param>
/// <param name="Rows">Number of input vectors.</param>
public sealed record LittleBitCalibration(float[] Inputs, int Rows);

/// <summary>Which tensors of a checkpoint <see cref="LittleBitContainer"/> quantises, and how.</summary>
public sealed record LittleBitContainerOptions {
  /// <summary>Gets the per-matrix quantiser settings.</summary>
  public LittleBitOptions Quantizer { get; init; } = new();

  /// <summary>Gets the smallest element count a tensor needs to be quantised. Default 65536 (a 256 × 256 matrix).</summary>
  public long MinElements { get; init; } = 65536;

  /// <summary>Gets the smallest dimension a quantised matrix may have. Default 16.</summary>
  public int MinDimension { get; init; } = 16;

  /// <summary>
  /// Gets name fragments (case-insensitive) of tensors kept verbatim. Default <c>embed</c> and
  /// <c>lm_head</c>: like the papers, the embedding and the output head stay at full precision.
  /// </summary>
  public IReadOnlyList<string> ExcludedNames { get; init; } = ["embed", "lm_head"];

  /// <summary>Gets optional layer-wise calibration activations, looked up by tensor name; <see langword="null"/> means weight-error fitting.</summary>
  public Func<string, LittleBitCalibration?>? Calibration { get; init; }
}

/// <summary>What a LittleBit container holds for one tensor.</summary>
/// <param name="Name">Tensor name.</param>
/// <param name="DType">Original dtype, restored on decoding.</param>
/// <param name="Shape">Original shape.</param>
/// <param name="Quantized">Whether the tensor is stored as LittleBit factors (lossy) rather than verbatim.</param>
/// <param name="Variant">The initialisation that produced the factors, when quantised.</param>
/// <param name="Rank">Latent rank per path, when quantised.</param>
/// <param name="Paths">1, or 2 with residual compensation, when quantised.</param>
/// <param name="BitsPerWeight">Effective bits per weight by the papers' accounting, when quantised; the original element width otherwise.</param>
public sealed record LittleBitTensorSummary(string Name, string DType, IReadOnlyList<long> Shape, bool Quantized,
  LittleBitVariant? Variant, int Rank, int Paths, double BitsPerWeight);

/// <summary>
/// This repository's own container for LittleBit-compressed model checkpoints. It wraps a
/// safetensors file: the original JSON header is kept verbatim, every tensor that qualifies is
/// replaced by its LittleBit factors (bit-packed signs, FP16 scales), and everything else is
/// carried byte for byte. Decoding rebuilds a safetensors file with the same header, the same
/// tensor layout, untouched tensors identical and quantised tensors reconstructed in their
/// original dtype. LOSSY for the quantised tensors, like JPEG or MP3. Layout:
/// <c>docs/LITTLEBIT-ON-DISK.md</c>.
/// </summary>
public static class LittleBitContainer {
  /// <summary>The first six bytes of a container: <c>LBIT</c>, SUB, LF.</summary>
  public static ReadOnlySpan<byte> Magic => "LBIT\x1A\n"u8;

  /// <summary>The container version written and read.</summary>
  public const byte Version = 1;

  private const byte SegmentRaw = 0;
  private const byte SegmentLittleBit = 1;
  private const int CopyBufferSize = 1 << 20;

  /// <summary>Compresses a safetensors stream into a LittleBit container.</summary>
  public static void Compress(Stream safetensors, Stream output, LittleBitContainerOptions? options = null) {
    ArgumentNullException.ThrowIfNull(safetensors);
    ArgumentNullException.ThrowIfNull(output);
    options ??= new();
    var header = SafeTensors.ReadHeader(safetensors);
    var writer = new CrcWriter(output);

    writer.Write(Magic);
    writer.Write([Version, 0]);
    writer.WriteUInt64((ulong)header.HeaderJson.Length);
    writer.Write(header.HeaderJson);
    writer.WriteUInt64((ulong)header.DataLength);

    // Everything between two quantised tensors goes out as one raw segment.
    var position = 0L;
    foreach (var tensor in header.Tensors) {
      if (!ShouldQuantize(tensor, options))
        continue;

      CopyRaw(safetensors, tensor.Begin - position, writer);
      var bytes = new byte[tensor.Length];
      safetensors.ReadExactly(bytes);
      position = tensor.End;
      var rows = (int)tensor.Shape[0];
      var cols = (int)tensor.Shape[1];
      var weights = SafeTensors.ToSingle(bytes, tensor.DType);
      var calibration = options.Calibration?.Invoke(tensor.Name);
      var layer = calibration is null
        ? LittleBitQuantizer.Quantize(weights, rows, cols, options.Quantizer)
        : LittleBitQuantizer.Quantize(weights, rows, cols, options.Quantizer, calibration.Inputs, calibration.Rows);
      WriteLayer(writer, tensor.Name, layer);
    }

    CopyRaw(safetensors, header.DataLength - position, writer);
    var crc = writer.Crc;
    Span<byte> trailer = stackalloc byte[4];
    BinaryPrimitives.WriteUInt32LittleEndian(trailer, crc);
    output.Write(trailer);
  }

  /// <summary>Decodes a LittleBit container back to a safetensors stream.</summary>
  public static void Decompress(Stream input, Stream safetensors) {
    ArgumentNullException.ThrowIfNull(input);
    ArgumentNullException.ThrowIfNull(safetensors);
    var reader = new CrcReader(input);
    var header = ReadPreamble(reader);
    Span<byte> prefix = stackalloc byte[8];
    BinaryPrimitives.WriteUInt64LittleEndian(prefix, (ulong)header.HeaderJson.Length);
    safetensors.Write(prefix);
    safetensors.Write(header.HeaderJson);

    var byName = header.Tensors.ToDictionary(t => t.Name, StringComparer.Ordinal);
    var position = 0L;
    var buffer = new byte[CopyBufferSize];
    while (position < header.DataLength) {
      var kind = reader.ReadByte();
      switch (kind) {
        case SegmentRaw: {
            var length = (long)reader.ReadUInt64();
            if (length <= 0 || length > header.DataLength - position)
              throw new InvalidDataException("LittleBit raw segment overruns the data buffer.");
            for (var left = length; left > 0;) {
              var chunk = (int)Math.Min(left, buffer.Length);
              reader.ReadExactly(buffer.AsSpan(0, chunk));
              safetensors.Write(buffer, 0, chunk);
              left -= chunk;
            }

            position += length;
            break;
          }
        case SegmentLittleBit: {
            var (tensor, layer) = ReadLayer(reader, byName, position);
            safetensors.Write(SafeTensors.FromSingle(layer.Reconstruct(), tensor.DType));
            position = tensor.End;
            break;
          }
        default:
          throw new InvalidDataException($"Unknown LittleBit segment type {kind}.");
      }
    }

    reader.VerifyTrailer();
  }

  /// <summary>Lists what a container holds without reconstructing any weights; checks the CRC.</summary>
  public static IReadOnlyList<LittleBitTensorSummary> Describe(Stream input) {
    ArgumentNullException.ThrowIfNull(input);
    var reader = new CrcReader(input);
    var header = ReadPreamble(reader);
    var byName = header.Tensors.ToDictionary(t => t.Name, StringComparer.Ordinal);
    var quantized = new Dictionary<string, LittleBitLayer>(StringComparer.Ordinal);
    var position = 0L;
    var buffer = new byte[CopyBufferSize];
    while (position < header.DataLength) {
      var kind = reader.ReadByte();
      if (kind == SegmentRaw) {
        var length = (long)reader.ReadUInt64();
        if (length <= 0 || length > header.DataLength - position)
          throw new InvalidDataException("LittleBit raw segment overruns the data buffer.");
        for (var left = length; left > 0;) {
          var chunk = (int)Math.Min(left, buffer.Length);
          reader.ReadExactly(buffer.AsSpan(0, chunk));
          left -= chunk;
        }

        position += length;
      } else if (kind == SegmentLittleBit) {
        var (tensor, layer) = ReadLayer(reader, byName, position);
        quantized[tensor.Name] = layer;
        position = tensor.End;
      } else
        throw new InvalidDataException($"Unknown LittleBit segment type {kind}.");
    }

    reader.VerifyTrailer();
    return [.. header.Tensors.Select(t => quantized.TryGetValue(t.Name, out var layer)
      ? new LittleBitTensorSummary(t.Name, t.DType, t.Shape, true, layer.Variant, layer.Rank, layer.Paths.Count, layer.BitsPerWeight)
      : new LittleBitTensorSummary(t.Name, t.DType, t.Shape, false, null, 0, 0, SafeTensors.ElementSize(t.DType) * 8.0))];
  }

  /// <summary>Whether a tensor qualifies for quantisation under <paramref name="options"/>.</summary>
  public static bool ShouldQuantize(SafeTensorInfo tensor, LittleBitContainerOptions options) {
    ArgumentNullException.ThrowIfNull(tensor);
    ArgumentNullException.ThrowIfNull(options);
    if (!tensor.IsFloatingPoint || tensor.Shape.Count != 2)
      return false;

    var rows = tensor.Shape[0];
    var cols = tensor.Shape[1];
    if (rows < options.MinDimension || cols < options.MinDimension || rows > int.MaxValue || cols > int.MaxValue
        || tensor.ElementCount < options.MinElements || tensor.ElementCount > Array.MaxLength)
      return false;
    if (options.ExcludedNames.Any(fragment => fragment.Length > 0 && tensor.Name.Contains(fragment, StringComparison.OrdinalIgnoreCase)))
      return false;

    // Only worth it when the factors are smaller than the tensor they replace.
    var q = options.Quantizer;
    var paths = q.ResidualCompensation ? 2 : 1;
    var rank = q.Rank is { } r
      ? Math.Clamp(r, 1, (int)Math.Min(rows, cols))
      : LittleBitLayer.RankForBitsPerWeight((int)rows, (int)cols, q.BitsPerWeight, paths);
    return LittleBitLayer.EffectiveBitsPerWeight((int)rows, (int)cols, rank, paths) < SafeTensors.ElementSize(tensor.DType) * 8;
  }

  // ── writing ─────────────────────────────────────────────────────────

  private static void CopyRaw(Stream input, long length, CrcWriter writer) {
    if (length <= 0)
      return;

    writer.Write([SegmentRaw]);
    writer.WriteUInt64((ulong)length);
    var buffer = new byte[(int)Math.Min(length, CopyBufferSize)];
    for (var left = length; left > 0;) {
      var chunk = (int)Math.Min(left, buffer.Length);
      input.ReadExactly(buffer.AsSpan(0, chunk));
      writer.Write(buffer.AsSpan(0, chunk));
      left -= chunk;
    }
  }

  private static void WriteLayer(CrcWriter writer, string name, LittleBitLayer layer) {
    var nameBytes = SafeTensors.Utf8.GetBytes(name);
    if (nameBytes.Length > ushort.MaxValue)
      throw new InvalidDataException($"Tensor name '{name[..32]}…' is too long for the container.");

    writer.Write([SegmentLittleBit]);
    writer.WriteUInt16((ushort)nameBytes.Length);
    writer.Write(nameBytes);
    writer.Write([(byte)layer.Variant, (byte)layer.Paths.Count]);
    writer.WriteUInt32((uint)layer.Rows);
    writer.WriteUInt32((uint)layer.Cols);
    writer.WriteUInt32((uint)layer.Rank);
    foreach (var path in layer.Paths) {
      WriteHalves(writer, path.RowScale);
      WriteHalves(writer, path.ColumnScale);
      WriteHalves(writer, path.LatentScale);
      writer.Write(path.RowSigns);
      writer.Write(path.ColumnSigns);
    }
  }

  private static void WriteHalves(CrcWriter writer, Half[] values) {
    var bytes = new byte[values.Length * 2];
    for (var i = 0; i < values.Length; ++i)
      BinaryPrimitives.WriteHalfLittleEndian(bytes.AsSpan(i * 2), values[i]);
    writer.Write(bytes);
  }

  // ── reading ─────────────────────────────────────────────────────────

  private static SafeTensorsHeader ReadPreamble(CrcReader reader) {
    Span<byte> magic = stackalloc byte[6];
    reader.ReadExactly(magic);
    if (!magic.SequenceEqual(Magic))
      throw new InvalidDataException("Not a LittleBit container (bad magic).");

    var version = reader.ReadByte();
    if (version != Version)
      throw new NotSupportedException($"LittleBit container version {version} is not supported.");
    if (reader.ReadByte() != 0)
      throw new InvalidDataException("LittleBit container flags are reserved and must be zero.");

    var headerLength = reader.ReadUInt64();
    if (headerLength is 0 or > SafeTensors.MaxHeaderLength)
      throw new InvalidDataException($"LittleBit embedded header length {headerLength} is out of range.");
    var json = new byte[(int)headerLength];
    reader.ReadExactly(json);
    var header = SafeTensors.ParseHeader(json);
    var dataLength = (long)reader.ReadUInt64();
    if (dataLength != header.DataLength)
      throw new InvalidDataException("LittleBit data length disagrees with the embedded safetensors header.");
    return header;
  }

  private static (SafeTensorInfo Tensor, LittleBitLayer Layer) ReadLayer(CrcReader reader, Dictionary<string, SafeTensorInfo> byName, long position) {
    var nameLength = reader.ReadUInt16();
    var nameBytes = new byte[nameLength];
    reader.ReadExactly(nameBytes);
    string name;
    try {
      name = SafeTensors.Utf8.GetString(nameBytes);
    } catch (ArgumentException ex) {
      throw new InvalidDataException("LittleBit tensor name is not valid UTF-8.", ex);
    }

    if (!byName.TryGetValue(name, out var tensor) || tensor.Begin != position)
      throw new InvalidDataException($"LittleBit segment names tensor '{name}', which the header does not place at offset {position}.");

    var variant = (LittleBitVariant)reader.ReadByte();
    if (variant is not (LittleBitVariant.LittleBit or LittleBitVariant.LittleBit2))
      throw new InvalidDataException($"Unknown LittleBit variant {(byte)variant} for '{name}'.");
    var pathCount = reader.ReadByte();
    var rows = reader.ReadUInt32();
    var cols = reader.ReadUInt32();
    var rank = reader.ReadUInt32();
    if (pathCount is < 1 or > 2 || tensor.Shape.Count != 2 || rows != tensor.Shape[0] || cols != tensor.Shape[1]
        || !tensor.IsFloatingPoint || rank == 0 || rank > Math.Min(rows, cols))
      throw new InvalidDataException($"LittleBit segment for '{name}' does not match its header entry.");

    var paths = new LittleBitPath[pathCount];
    for (var p = 0; p < pathCount; ++p) {
      var h = ReadHalves(reader, (int)rows);
      var g = ReadHalves(reader, (int)cols);
      var l = ReadHalves(reader, (int)rank);
      var ub = new byte[LittleBitSignPacking.PackedLength((long)rows * rank)];
      reader.ReadExactly(ub);
      var vb = new byte[LittleBitSignPacking.PackedLength((long)cols * rank)];
      reader.ReadExactly(vb);
      paths[p] = new((int)rows, (int)cols, (int)rank, h, g, l, ub, vb);
    }

    return (tensor, new((int)rows, (int)cols, variant, paths));
  }

  private static Half[] ReadHalves(CrcReader reader, int count) {
    var bytes = new byte[count * 2];
    reader.ReadExactly(bytes);
    var values = new Half[count];
    for (var i = 0; i < count; ++i)
      values[i] = BinaryPrimitives.ReadHalfLittleEndian(bytes.AsSpan(i * 2));
    return values;
  }

  /// <summary>Writes through to a stream while keeping a CRC-32 of everything written.</summary>
  private sealed class CrcWriter(Stream output) {
    private readonly Crc32 _crc = new();

    public uint Crc => this._crc.Value;

    public void Write(ReadOnlySpan<byte> data) {
      this._crc.Update(data);
      output.Write(data);
    }

    public void WriteUInt16(ushort value) {
      Span<byte> b = stackalloc byte[2];
      BinaryPrimitives.WriteUInt16LittleEndian(b, value);
      this.Write(b);
    }

    public void WriteUInt32(uint value) {
      Span<byte> b = stackalloc byte[4];
      BinaryPrimitives.WriteUInt32LittleEndian(b, value);
      this.Write(b);
    }

    public void WriteUInt64(ulong value) {
      Span<byte> b = stackalloc byte[8];
      BinaryPrimitives.WriteUInt64LittleEndian(b, value);
      this.Write(b);
    }

  }

  /// <summary>Reads from a stream while keeping a CRC-32 of everything read; truncation is an <see cref="InvalidDataException"/>.</summary>
  private sealed class CrcReader(Stream input) {
    private readonly Crc32 _crc = new();

    public void ReadExactly(Span<byte> buffer) {
      try {
        input.ReadExactly(buffer);
      } catch (EndOfStreamException ex) {
        throw new InvalidDataException("LittleBit container is truncated.", ex);
      }

      this._crc.Update(buffer);
    }

    public byte ReadByte() {
      Span<byte> b = stackalloc byte[1];
      this.ReadExactly(b);
      return b[0];
    }

    public ushort ReadUInt16() {
      Span<byte> b = stackalloc byte[2];
      this.ReadExactly(b);
      return BinaryPrimitives.ReadUInt16LittleEndian(b);
    }

    public uint ReadUInt32() {
      Span<byte> b = stackalloc byte[4];
      this.ReadExactly(b);
      return BinaryPrimitives.ReadUInt32LittleEndian(b);
    }

    public ulong ReadUInt64() {
      Span<byte> b = stackalloc byte[8];
      this.ReadExactly(b);
      return BinaryPrimitives.ReadUInt64LittleEndian(b);
    }

    public void VerifyTrailer() {
      var expected = this._crc.Value;
      Span<byte> b = stackalloc byte[4];
      try {
        input.ReadExactly(b);
      } catch (EndOfStreamException ex) {
        throw new InvalidDataException("LittleBit container is missing its CRC-32 trailer.", ex);
      }

      if (BinaryPrimitives.ReadUInt32LittleEndian(b) != expected)
        throw new InvalidDataException("LittleBit container CRC-32 mismatch.");
    }

  }
}
