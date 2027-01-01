using System.Text;

namespace FileSystem.MinixFs;

/// <summary>
/// Names as MINIX volumes hold them: bytes without an encoding. Linux writes UTF-8; whatever is
/// not valid as such is taken for Latin-1, which gives every byte a character.
/// </summary>
internal static class MinixName {
  private static readonly UTF8Encoding Strict = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

  /// <summary>Reads a name up to its first zero byte; one that fills its field has none.</summary>
  public static string Decode(ReadOnlySpan<byte> field) {
    var end = field.IndexOf((byte)0);
    var bytes = end < 0 ? field : field[..end];
    try {
      return Strict.GetString(bytes);
    } catch (DecoderFallbackException) {
      return Encoding.Latin1.GetString(bytes);
    }
  }

  /// <summary>Cuts a name to the bytes a field has, without splitting a character.</summary>
  public static string Fit(string name, int bytes) {
    if (Encoding.UTF8.GetByteCount(name) <= bytes) return name;
    var length = 0;
    var used = 0;
    foreach (var rune in name.EnumerateRunes()) {
      if (used + rune.Utf8SequenceLength > bytes) break;
      used += rune.Utf8SequenceLength;
      length += rune.Utf16SequenceLength;
    }
    return name[..length];
  }

  /// <summary>The folders and the file a path names, each cut to what a field holds.</summary>
  public static List<string> Split(string path, int nameLength)
    => [.. path.Replace('\\', '/').Split('/').Where(p => p is not ("" or "." or "..")).Select(p => Fit(p, nameLength))];
}
