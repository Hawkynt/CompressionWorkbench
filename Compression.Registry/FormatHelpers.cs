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
  /// </summary>
  public static string EntryPath(string baseDir, string entryName)
    => Path.Combine([baseDir, .. entryName.Replace('\\', '/').Split('/')
      .Where(static s => s is not ("" or "." or ".."))
      .Select(static s => HostFileName(s, OperatingSystem.IsWindows()))]);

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
  /// alternate data stream.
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
      return WindowsDeviceNames.Contains(result.Split('.')[0].TrimEnd()) ? "_" + result : result;
    }
    return new string(chars);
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
