using System.Buffers.Binary;
using System.Text;
using System.Text.Json;

namespace FileFormat.LittleBit;

/// <summary>One tensor entry of a safetensors header.</summary>
/// <param name="Name">The tensor's name (the header key).</param>
/// <param name="DType">The dtype string as written (<c>F32</c>, <c>F16</c>, <c>BF16</c>, <c>I64</c>, …).</param>
/// <param name="Shape">The dimensions, outermost first.</param>
/// <param name="Begin">Start of the tensor's bytes, relative to the data buffer.</param>
/// <param name="End">End (exclusive) of the tensor's bytes, relative to the data buffer.</param>
public sealed record SafeTensorInfo(string Name, string DType, IReadOnlyList<long> Shape, long Begin, long End) {
  /// <summary>Gets the byte length of the tensor.</summary>
  public long Length => this.End - this.Begin;

  /// <summary>Gets the number of elements (1 for a scalar, the product of the dimensions otherwise).</summary>
  public long ElementCount => this.Shape.Aggregate(1L, (a, b) => checked(a * b));

  /// <summary>Gets whether the dtype is a floating-point type LittleBit can quantise (<c>F32</c>, <c>F16</c>, <c>BF16</c>, <c>F64</c>).</summary>
  public bool IsFloatingPoint => SafeTensors.FloatElementSize(this.DType) > 0;
}

/// <summary>
/// The parsed header of a safetensors file: an 8-byte little-endian header length, a UTF-8 JSON
/// object mapping each tensor name to its <c>dtype</c>, <c>shape</c> and <c>data_offsets</c>
/// (relative to the data buffer that follows), and an optional <c>__metadata__</c> string map.
/// </summary>
/// <param name="HeaderJson">The JSON header bytes exactly as stored, padding included.</param>
/// <param name="Tensors">The tensors, ordered by their position in the data buffer.</param>
/// <param name="Metadata">The <c>__metadata__</c> map, empty when absent.</param>
/// <param name="DataLength">The data buffer length implied by the furthest tensor end.</param>
public sealed record SafeTensorsHeader(byte[] HeaderJson, IReadOnlyList<SafeTensorInfo> Tensors, IReadOnlyDictionary<string, string> Metadata, long DataLength);

/// <summary>
/// Reads and writes safetensors files (Hugging Face's tensor serialisation: header length, JSON
/// header, raw little-endian row-major tensor bytes) and converts floating-point tensor data.
/// Layout from the format description at https://github.com/huggingface/safetensors.
/// </summary>
public static class SafeTensors {
  /// <summary>The largest JSON header accepted, 100 MB as the reference implementation limits it.</summary>
  public const long MaxHeaderLength = 100_000_000;

  private const string MetadataKey = "__metadata__";

  /// <summary>Reads the header from the current position of <paramref name="input"/>, leaving it at the start of the data buffer.</summary>
  public static SafeTensorsHeader ReadHeader(Stream input) {
    ArgumentNullException.ThrowIfNull(input);
    Span<byte> prefix = stackalloc byte[8];
    input.ReadExactly(prefix);
    var length = BinaryPrimitives.ReadUInt64LittleEndian(prefix);
    if (length is 0 or > MaxHeaderLength)
      throw new InvalidDataException($"safetensors header length {length} is out of range.");

    var json = new byte[(int)length];
    input.ReadExactly(json);
    return ParseHeader(json);
  }

  /// <summary>Parses a JSON header and validates every tensor's offsets against its dtype and shape.</summary>
  public static SafeTensorsHeader ParseHeader(byte[] headerJson) {
    ArgumentNullException.ThrowIfNull(headerJson);
    JsonDocument document;
    try {
      document = JsonDocument.Parse(headerJson);
    } catch (JsonException ex) {
      throw new InvalidDataException("safetensors header is not valid JSON: " + ex.Message, ex);
    }

    using (document) {
      if (document.RootElement.ValueKind != JsonValueKind.Object)
        throw new InvalidDataException("safetensors header is not a JSON object.");

      var tensors = new List<SafeTensorInfo>();
      var metadata = new Dictionary<string, string>(StringComparer.Ordinal);
      var names = new HashSet<string>(StringComparer.Ordinal);
      foreach (var property in document.RootElement.EnumerateObject()) {
        if (property.Name == MetadataKey) {
          if (property.Value.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("safetensors __metadata__ is not an object.");
          foreach (var entry in property.Value.EnumerateObject())
            metadata[entry.Name] = entry.Value.ValueKind == JsonValueKind.String
              ? entry.Value.GetString()!
              : throw new InvalidDataException($"safetensors metadata value '{entry.Name}' is not a string.");
          continue;
        }

        if (!names.Add(property.Name))
          throw new InvalidDataException($"safetensors header names tensor '{property.Name}' twice.");
        tensors.Add(ParseTensor(property.Name, property.Value));
      }

      tensors.Sort((a, b) => a.Begin != b.Begin ? a.Begin.CompareTo(b.Begin) : a.End.CompareTo(b.End));
      var dataLength = 0L;
      for (var i = 0; i < tensors.Count; ++i) {
        if (i > 0 && tensors[i].Begin < tensors[i - 1].End)
          throw new InvalidDataException($"safetensors tensors '{tensors[i - 1].Name}' and '{tensors[i].Name}' overlap.");
        dataLength = Math.Max(dataLength, tensors[i].End);
      }

      return new(headerJson, tensors, metadata, dataLength);
    }
  }

  /// <summary>
  /// Writes a safetensors file. The header lists the tensors in the order given and lays their
  /// data out in that order; it is padded with spaces to a multiple of 8 bytes, as the reference
  /// writer does, so the data buffer starts aligned.
  /// </summary>
  public static void Write(Stream output, IEnumerable<(string Name, string DType, long[] Shape, byte[] Data)> tensors,
      IReadOnlyDictionary<string, string>? metadata = null) {
    ArgumentNullException.ThrowIfNull(output);
    ArgumentNullException.ThrowIfNull(tensors);
    var list = tensors.ToList();
    using var json = new MemoryStream();
    using (var writer = new Utf8JsonWriter(json)) {
      writer.WriteStartObject();
      if (metadata is { Count: > 0 }) {
        writer.WriteStartObject(MetadataKey);
        foreach (var (key, value) in metadata)
          writer.WriteString(key, value);
        writer.WriteEndObject();
      }

      var offset = 0L;
      foreach (var (name, dtype, shape, data) in list) {
        var elementSize = ElementSize(dtype);
        if (elementSize > 0 && shape.Aggregate(1L, (a, b) => a * b) * elementSize != data.Length)
          throw new ArgumentException($"Tensor '{name}' has {data.Length} bytes, which does not match {dtype}{FormatShape(shape)}.");

        writer.WriteStartObject(name);
        writer.WriteString("dtype", dtype);
        writer.WriteStartArray("shape");
        foreach (var dim in shape)
          writer.WriteNumberValue(dim);
        writer.WriteEndArray();
        writer.WriteStartArray("data_offsets");
        writer.WriteNumberValue(offset);
        writer.WriteNumberValue(offset + data.Length);
        writer.WriteEndArray();
        writer.WriteEndObject();
        offset += data.Length;
      }

      writer.WriteEndObject();
    }

    while (json.Length % 8 != 0)
      json.WriteByte((byte)' ');

    Span<byte> prefix = stackalloc byte[8];
    BinaryPrimitives.WriteUInt64LittleEndian(prefix, (ulong)json.Length);
    output.Write(prefix);
    output.Write(json.GetBuffer(), 0, (int)json.Length);
    foreach (var tensor in list)
      output.Write(tensor.Data);
  }

  /// <summary>Bytes per element of a dtype, or 0 when it has no whole-byte element (or is unknown).</summary>
  public static int ElementSize(string dtype) => dtype switch {
    "BOOL" or "U8" or "I8" or "F8_E4M3" or "F8_E5M2" or "F8_E8M0" => 1,
    "I16" or "U16" or "F16" or "BF16" => 2,
    "I32" or "U32" or "F32" => 4,
    "I64" or "U64" or "F64" or "C64" => 8,
    _ => 0,
  };

  /// <summary>Bytes per element of a floating-point dtype LittleBit handles, or 0 for anything else.</summary>
  public static int FloatElementSize(string dtype) => dtype switch {
    "F16" or "BF16" => 2,
    "F32" => 4,
    "F64" => 8,
    _ => 0,
  };

  /// <summary>Decodes little-endian <c>F32</c>, <c>F16</c>, <c>BF16</c> or <c>F64</c> data to single precision.</summary>
  public static float[] ToSingle(ReadOnlySpan<byte> data, string dtype) {
    var size = FloatElementSize(dtype);
    if (size == 0)
      throw new NotSupportedException($"dtype {dtype} is not a supported floating-point type.");
    if (data.Length % size != 0)
      throw new InvalidDataException($"{data.Length} bytes are not a whole number of {dtype} elements.");

    var result = new float[data.Length / size];
    for (var i = 0; i < result.Length; ++i) {
      var element = data.Slice(i * size, size);
      result[i] = dtype switch {
        "F32" => BinaryPrimitives.ReadSingleLittleEndian(element),
        "F16" => (float)BinaryPrimitives.ReadHalfLittleEndian(element),
        "BF16" => BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadUInt16LittleEndian(element) << 16),
        _ => (float)BinaryPrimitives.ReadDoubleLittleEndian(element),
      };
    }

    return result;
  }

  /// <summary>
  /// Encodes single-precision values as little-endian <c>F32</c>, <c>F16</c>, <c>BF16</c> or
  /// <c>F64</c>; narrowing rounds to nearest, ties to even.
  /// </summary>
  public static byte[] FromSingle(ReadOnlySpan<float> values, string dtype) {
    var size = FloatElementSize(dtype);
    if (size == 0)
      throw new NotSupportedException($"dtype {dtype} is not a supported floating-point type.");

    var result = new byte[values.Length * size];
    for (var i = 0; i < values.Length; ++i) {
      var element = result.AsSpan(i * size, size);
      switch (dtype) {
        case "F32": BinaryPrimitives.WriteSingleLittleEndian(element, values[i]); break;
        case "F16": BinaryPrimitives.WriteHalfLittleEndian(element, (Half)values[i]); break;
        case "BF16": BinaryPrimitives.WriteUInt16LittleEndian(element, ToBFloat16(values[i])); break;
        default: BinaryPrimitives.WriteDoubleLittleEndian(element, values[i]); break;
      }
    }

    return result;
  }

  /// <summary>Rounds a single to bfloat16 (its upper 16 bits), nearest-even; NaN stays a quiet NaN.</summary>
  public static ushort ToBFloat16(float value) {
    var bits = (uint)BitConverter.SingleToInt32Bits(value);
    if (float.IsNaN(value))
      return (ushort)((bits >> 16) | 0x0040);

    var rounding = 0x7FFFu + ((bits >> 16) & 1);
    return (ushort)((bits + rounding) >> 16);
  }

  private static SafeTensorInfo ParseTensor(string name, JsonElement value) {
    if (value.ValueKind != JsonValueKind.Object
        || !value.TryGetProperty("dtype", out var dtypeElement) || dtypeElement.ValueKind != JsonValueKind.String
        || !value.TryGetProperty("shape", out var shapeElement) || shapeElement.ValueKind != JsonValueKind.Array
        || !value.TryGetProperty("data_offsets", out var offsetsElement) || offsetsElement.ValueKind != JsonValueKind.Array
        || offsetsElement.GetArrayLength() != 2)
      throw new InvalidDataException($"safetensors entry '{name}' lacks a dtype, shape or data_offsets pair.");

    var dtype = dtypeElement.GetString()!;
    var shape = new List<long>();
    foreach (var dim in shapeElement.EnumerateArray())
      shape.Add(dim.ValueKind == JsonValueKind.Number && dim.TryGetInt64(out var d) && d >= 0
        ? d
        : throw new InvalidDataException($"safetensors entry '{name}' has an invalid dimension."));

    var begin = ReadOffset(offsetsElement[0], name);
    var end = ReadOffset(offsetsElement[1], name);
    if (end < begin)
      throw new InvalidDataException($"safetensors entry '{name}' ends before it begins.");

    var info = new SafeTensorInfo(name, dtype, shape, begin, end);
    var size = ElementSize(dtype);
    long expected;
    try {
      expected = checked(info.ElementCount * size);
    } catch (OverflowException) {
      throw new InvalidDataException($"safetensors entry '{name}' has an impossibly large shape.");
    }

    if (size > 0 && expected != info.Length)
      throw new InvalidDataException($"safetensors entry '{name}' spans {info.Length} bytes but {dtype}{FormatShape(shape)} needs {expected}.");
    return info;
  }

  private static long ReadOffset(JsonElement element, string name)
    => element.ValueKind == JsonValueKind.Number && element.TryGetInt64(out var value) && value >= 0
      ? value
      : throw new InvalidDataException($"safetensors entry '{name}' has an invalid data offset.");

  private static string FormatShape(IEnumerable<long> shape) => "[" + string.Join(", ", shape) + "]";

  /// <summary>Gets the UTF-8 encoding without byte-order mark used for names.</summary>
  internal static Encoding Utf8 { get; } = new UTF8Encoding(false, true);
}
