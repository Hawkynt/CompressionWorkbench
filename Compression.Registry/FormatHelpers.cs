using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Compression.Registry;

/// <summary>
/// Shared utility methods for format descriptors (path sanitization, filtering, etc.).
/// </summary>
public static class FormatHelpers {

  /// <summary>
  /// Sanitizes an entry name and writes its data to disk under <paramref name="baseDir"/>.
  /// Prevents path traversal attacks.
  /// </summary>
  public static void WriteFile(string baseDir, string entryName, byte[] data) {
    using var target = CreateEntryFile(baseDir, entryName);
    target.Write(data, 0, data.Length);
  }

  /// <summary>
  /// Gives an extracted file or folder the time its entry carries. A missing time, a Unix
  /// epoch or DOS "no date" placeholder (1970 / 1980-01-01 00:00:00) or one the host cannot
  /// represent is left alone; the file then keeps its extraction time. A time of unspecified
  /// kind is taken as local, as the DOS-dated formats store it.
  /// </summary>
  public static void ApplyEntryTime(string path, DateTime? lastModified) {
    if (lastModified is not { } t || t.Year < 1971 || t is { Year: 1980, Month: 1, Day: 1, TimeOfDay.Ticks: 0 }) return;
    try {
      if (Directory.Exists(path)) {
        if (t.Kind == DateTimeKind.Utc) Directory.SetLastWriteTimeUtc(path, t);
        else Directory.SetLastWriteTime(path, t);
      } else if (t.Kind == DateTimeKind.Utc) {
        File.SetLastWriteTimeUtc(path, t);
      } else {
        File.SetLastWriteTime(path, t);
      }
    } catch (IOException) {
    } catch (UnauthorizedAccessException) {
    } catch (ArgumentOutOfRangeException) {
    }
  }

  /// <summary>
  /// Opens the destination file for <paramref name="entryName"/> under
  /// <paramref name="baseDir"/>, applying the same traversal sanitising as
  /// <see cref="WriteFile" />. Lets a caller stream an entry straight to disk
  /// instead of materialising it, which an entry larger than a byte[] requires.
  /// </summary>
  public static FileStream CreateEntryFile(string baseDir, string entryName) {
    var fullPath = EntryPath(baseDir, entryName);
    if (fullPath == baseDir) fullPath = Path.Combine(baseDir, "_");
    var dir = Path.GetDirectoryName(fullPath);
    if (dir != null) Directory.CreateDirectory(dir);
    return File.Create(fullPath);
  }

  /// <summary>
  /// Creates the folder an entry names under <paramref name="baseDir"/>, with the same
  /// traversal sanitising as <see cref="CreateEntryFile" />, and returns its path; an empty
  /// folder of an archive then survives extraction.
  /// </summary>
  public static string CreateEntryDirectory(string baseDir, string entryName) {
    var fullPath = EntryPath(baseDir, entryName);
    Directory.CreateDirectory(fullPath);
    return fullPath;
  }

  /// <summary>
  /// The host path of the entry <paramref name="entryName"/>, always at or below
  /// <paramref name="baseDir"/>: a path component that is empty, <c>.</c> or <c>..</c> is left
  /// out, every other one is kept under its host name. Two dots inside a name
  /// (<c>refer..c</c>) are part of it. A name without any other component gives
  /// <paramref name="baseDir"/> itself. An extractor asks here instead of combining the name itself.
  /// A component longer than the host allows is shortened, see <see cref="WatchShortenedNames"/>.
  /// </summary>
  public static string EntryPath(string baseDir, string entryName)
    => Path.Combine([baseDir, .. entryName.Replace('\\', '/').Split('/')
      .Where(static s => s is not ("" or "." or ".."))
      .Select(static s => {
        var host = HostFileName(s, OperatingSystem.IsWindows());
        if (IsTooLong(s, OperatingSystem.IsWindows())) ShortenedName.Value?.Invoke(s, host);
        return host;
      })]);

  /// <summary>The longest path component: UTF-16 units on Windows, bytes of UTF-8 elsewhere.</summary>
  private const int LongestHostName = 255;

  private static readonly AsyncLocal<Action<string, string>?> ShortenedName = new();

  /// <summary>
  /// Calls <paramref name="onShortened"/> with the original and the shortened form of every path
  /// component that <see cref="EntryPath"/> has to shorten until the result is disposed, in this
  /// call flow only. A component is reported each time it is met, so a folder once per file in it.
  /// An exception of the callback ends the extraction.
  /// </summary>
  public static IDisposable WatchShortenedNames(Action<string, string> onShortened) {
    ArgumentNullException.ThrowIfNull(onShortened);
    var outer = ShortenedName.Value;
    ShortenedName.Value = onShortened;
    return new ShortenedNameScope(outer);
  }

  /// <summary>
  /// Refuses, until the result is disposed, every entry whose name the host could only hold
  /// shortened. For a rebuild that extracts to disk and takes the names back from there: it
  /// would otherwise rename the entries of the archive.
  /// </summary>
  /// <remarks>The extraction throws <see cref="PathTooLongException"/> at such an entry.</remarks>
  public static IDisposable RequireFullNames() => WatchShortenedNames(static (name, _)
    => throw new PathTooLongException($"This system cannot hold the name '{name}', which the archive would lose by being rebuilt."));

  private sealed class ShortenedNameScope(Action<string, string>? outer) : IDisposable {
    public void Dispose() => ShortenedName.Value = outer;
  }

  private static readonly HashSet<string> WindowsDeviceNames = new(StringComparer.OrdinalIgnoreCase) {
    "CON", "PRN", "AUX", "NUL",
    "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
    "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
  };

  /// <summary>
  /// <paramref name="name"/> as one path component the host can create: every character it
  /// cannot hold becomes '_'. Everywhere that is U+0000; on Windows also the control
  /// characters and <c>&lt; &gt; : " | ? *</c>, a trailing dot or blank (which Windows would
  /// silently drop) and a device name such as <c>CON</c> (which it would open instead). An
  /// entry name that is legal in its own file system — HFS+'s <c>forward:slash</c>, a
  /// metadata name with U+0000 or a carriage return in it — therefore extracts under a
  /// recognisable name instead of failing the extraction or, for ':' on NTFS, landing in an
  /// alternate data stream. A name that is still too long is cut, see <see cref="Shorten"/>.
  /// </summary>
  internal static string HostFileName(string name, bool windows) {
    if (name is "" or "." or "..") return name;
    var chars = name.ToCharArray();
    for (var i = 0; i < chars.Length; ++i)
      if (chars[i] == '\0' || (windows && (chars[i] < ' ' || chars[i] is '<' or '>' or ':' or '"' or '|' or '?' or '*')))
        chars[i] = '_';
    if (windows) {
      for (var i = chars.Length - 1; i >= 0 && chars[i] is '.' or ' '; --i)
        chars[i] = '_';
      var result = new string(chars);
      if (WindowsDeviceNames.Contains(result.Split('.')[0].TrimEnd())) result = "_" + result;
      return IsTooLong(result, windows) ? Shorten(name, result, windows) : result;
    }
    var posix = new string(chars);
    return IsTooLong(posix, windows) ? Shorten(name, posix, windows) : posix;
  }

  private static int HostLength(ReadOnlySpan<char> name, bool windows) => windows ? name.Length : Encoding.UTF8.GetByteCount(name);

  // No UTF-16 unit takes more than three bytes of UTF-8, so ordinary names are not counted.
  private static bool IsTooLong(string name, bool windows) => name.Length > LongestHostName / 3 && HostLength(name, windows) > LongestHostName;

  /// <summary>
  /// <paramref name="host"/> cut to what the host can hold: its beginning, <c>~</c>, twelve hex
  /// digits of the SHA-256 of the full <paramref name="name"/>, and its extension. The digits keep
  /// names apart that differ only behind the cut, and give the same entry the same file each time.
  /// </summary>
  private static string Shorten(string name, string host, bool windows) {
    const int LongestExtension = 32;
    var dot = host.LastIndexOf('.');
    var extension = dot > 0 && HostLength(host.AsSpan(dot), windows) <= LongestExtension ? host[dot..] : "";
    var tail = "~" + System.Convert.ToHexString(SHA256.HashData(MemoryMarshal.AsBytes(name.AsSpan())).AsSpan(0, 6)).ToLowerInvariant() + extension;
    var room = LongestHostName - HostLength(tail, windows);
    var end = 0;
    foreach (var rune in host.EnumerateRunes()) {
      room -= windows ? rune.Utf16SequenceLength : rune.Utf8SequenceLength;
      if (room < 0) break;
      end += rune.Utf16SequenceLength;
    }
    return host[..end] + tail;
  }

  /// <summary>
  /// Returns true if <paramref name="name"/> matches any of the <paramref name="filters"/>
  /// by exact name, trailing path segment, or filename-only comparison.
  /// </summary>
  public static bool MatchesFilter(string name, string[] filters)
    => filters.Any(f => name.Equals(f, StringComparison.OrdinalIgnoreCase) ||
                        name.EndsWith("/" + f, StringComparison.OrdinalIgnoreCase) ||
                        Path.GetFileName(name).Equals(f, StringComparison.OrdinalIgnoreCase));

  /// <summary>
  /// Returns only file entries (non-directories) with their data, preserving paths.
  /// </summary>
  public static IEnumerable<(string Name, byte[] Data)> FilesOnly(IReadOnlyList<ArchiveInputInfo> inputs)
    => inputs.Where(i => !i.IsDirectory).Select(i => (i.ArchiveName, i.ReadContent()));

  /// <summary>
  /// Flattens all entries to root level (filename only) with their data.
  /// For formats without path support.
  /// </summary>
  public static IEnumerable<(string Name, byte[] Data)> FlatFiles(IReadOnlyList<ArchiveInputInfo> inputs)
    => inputs.Where(i => !i.IsDirectory).Select(i => (Path.GetFileName(i.ArchiveName), i.ReadContent()));

  /// <summary>
  /// A volume size as the <see cref="FormatOptionKeys.VolumeSize"/> option carries it: bytes, or a
  /// number with a k/m/g/t suffix (powers of 1024); empty means 0, one file.
  /// </summary>
  /// <exception cref="ArgumentException">The text is not a size.</exception>
  public static long ParseVolumeSize(string? text) {
    if (string.IsNullOrWhiteSpace(text)) return 0;
    var t = text.Trim();
    var shift = char.ToLowerInvariant(t[^1]) switch { 'k' => 10, 'm' => 20, 'g' => 30, 't' => 40, 'b' => 0, _ => -1 };
    if (shift >= 0) t = t[..^1];
    else shift = 0;
    if (!long.TryParse(t, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var v) || v > long.MaxValue >> shift)
      throw new ArgumentException($"Volume size '{text}' is not a size.");
    return v << shift;
  }

  /// <summary>
  /// The path an archive is being written to, when <paramref name="output"/> is a file: the
  /// target behind an atomic-write temp name (<c>name.tmp.xxxxxxxx</c>) is what further volumes
  /// are named after. Null for any other stream.
  /// </summary>
  public static string? OutputFilePath(Stream output) {
    if (output is not FileStream { Name: { Length: > 0 } name }) return null;
    var m = System.Text.RegularExpressions.Regex.Match(name, @"^(?<t>.+)\.tmp\.[0-9a-fA-F]{8}$");
    return m.Success ? m.Groups["t"].Value : name;
  }

  /// <summary>
  /// The method name to hand a writer that reads its own effort tier out of the
  /// name, with the "+" run the caller asked for restored.
  /// </summary>
  /// <remarks>
  /// <see cref="FormatCreateOptions.MethodName"/> carries the base name because
  /// that is what a writer switching on a codec name needs to match, and the "+"
  /// run travels beside it in <see cref="FormatCreateOptions.OptimizeLevel"/>. A
  /// writer that parses the name with <see cref="MethodNameParser"/> instead wants
  /// them back together, and putting them back together here is what keeps the two
  /// conventions from disagreeing about the same request.
  /// </remarks>
  public static string? MethodWithEffort(FormatCreateOptions options, string? method = null) {
    ArgumentNullException.ThrowIfNull(options);
    var requested = method ?? options.MethodName;
    if (string.IsNullOrWhiteSpace(requested)) return requested;
    var (baseMethod, plus) = MethodNameParser.Parse(requested);
    var level = Math.Max(plus, options.OptimizeLevel);
    return level > 0 ? baseMethod + new string('+', level) : baseMethod;
  }
}
