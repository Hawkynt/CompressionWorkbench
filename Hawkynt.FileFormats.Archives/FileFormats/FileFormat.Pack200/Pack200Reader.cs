using Compression.Core.Streams;
using FileFormat.Gzip;

namespace FileFormat.Pack200;

/// <summary>
/// Reads Pack200 (JSR-200) archives: raw segments or a gzip stream of them (<c>.pack.gz</c>).
/// Every class file is rebuilt byte for byte as the format prescribes, so the result equals what
/// <c>unpack200</c> writes.
/// </summary>
public sealed class Pack200Reader {

  /// <summary>The Pack200 archive magic word, 0xCAFED00D, stored big-endian.</summary>
  public static readonly byte[] Magic = [0xCA, 0xFE, 0xD0, 0x0D];

  /// <summary>Returns true if <paramref name="header"/> begins with the raw or gzip-wrapped Pack200 magic.</summary>
  public static bool LooksLikePack200(ReadOnlySpan<byte> header) {
    if (header.StartsWith(Magic))
      return true;
    // gzip-wrapped .pack.gz — the magic only appears after inflation, so we can
    // only confirm the gzip envelope here.
    return header.Length >= 2 && header[0] == 0x1F && header[1] == 0x8B;
  }

  /// <summary>Reads the first segment of an archive without keeping its files.</summary>
  /// <remarks>
  /// A header that cannot be read throws <see cref="InvalidDataException"/>; damage behind it gives a
  /// <see cref="Pack200DecodeStatus.Partial"/> result with placeholders for the class names.
  /// </remarks>
  public Pack200Segment Read(Stream stream) {
    var decoder = new Pack200SegmentDecoder(new(ReadAll(stream)));
    string? damage = null;
    try {
      decoder.ReadFiles();
    } catch (InvalidDataException e) {
      damage = e.Message;
    }

    return new() {
      MinVersion = decoder.MinVersion,
      MajVersion = decoder.MajVersion,
      Options = decoder.Options,
      DefaultClassMinVersion = decoder.DefaultClassMinVersion,
      DefaultClassMajVersion = decoder.DefaultClassMajVersion,
      Utf8Count = decoder.Utf8Count,
      ClassPoolCount = decoder.ClassPoolCount,
      ClassCount = decoder.ClassCount,
      ResourceFileCount = decoder.ResourceFileCount,
      ModTime = decoder.ModTime,
      ClassNames = damage == null ? decoder.ClassNames : [.. Enumerable.Range(0, Math.Min(decoder.ClassCount, MaxPlaceholders)).Select(static i => $"class-{i:D4}")],
      Status = damage == null ? Pack200DecodeStatus.Full : Pack200DecodeStatus.Partial,
      StatusNote = damage,
    };
  }

  /// <summary>Unpacks every file of every segment, in the order the archive gives them.</summary>
  /// <exception cref="InvalidDataException">The archive is damaged or not a Pack200 archive.</exception>
  public IReadOnlyList<Pack200File> ReadFiles(Stream stream) {
    var reader = new Pack200BandReader(ReadAll(stream));
    var files = new List<Pack200File>();
    do
      files.AddRange(new Pack200SegmentDecoder(reader).ReadFiles());
    while (reader.Position < reader.Length);
    return files;
  }

  private const int MaxPlaceholders = ushort.MaxValue;

  private static byte[] ReadAll(Stream stream) {
    ArgumentNullException.ThrowIfNull(stream);
    using var buffer = new MemoryStream();
    stream.CopyTo(buffer);
    if (buffer.Length < 2 || buffer.GetBuffer()[0] != 0x1F || buffer.GetBuffer()[1] != 0x8B)
      return buffer.ToArray();

    buffer.Position = 0;
    using var gz = new GzipStream(buffer, CompressionStreamMode.Decompress);
    using var output = new MemoryStream();
    gz.CopyTo(output);
    return output.ToArray();
  }
}
