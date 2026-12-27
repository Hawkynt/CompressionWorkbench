using System.Text;
using Compression.Registry;

namespace Compression.Core.DiskImage.Lvm;

/// <summary>
/// A volume group as an archive: each volume is a directory with the files of the filesystem in it
/// (or the partitions of the disk in it), or one <c>name.raw</c> entry when nothing is recognised.
/// <c>metadata.txt</c> is the group's metadata as stored.
/// </summary>
public static class LvmVolumeLister {
  /// <summary>Name of the entry holding the group's metadata text.</summary>
  public const string MetadataName = "metadata.txt";

  private const string RawSuffix = ".raw";

  /// <summary>
  /// Groups inside volumes of groups that are still opened. A guest disk may hold a group of its own;
  /// forged metadata may map a volume onto the very disk it is stored on.
  /// </summary>
  private const int MaxNesting = 3;

  [ThreadStatic]
  private static int _nesting;

  /// <summary>Lists the group's volumes. A volume that cannot be read says so in its method.</summary>
  public static List<ArchiveEntryInfo> List(LvmVolumeGroup group, string? password) {
    ArgumentNullException.ThrowIfNull(group);
    var size = Encoding.UTF8.GetByteCount(group.MetadataText);
    var result = new List<ArchiveEntryInfo> { new(0, MetadataName, size, size, "stored", false, false, null) };
    foreach (var volume in group.Volumes) {
      var content = volume.Unavailable is null
        ? Inside(group.OpenVolume(volume.Name), tolerant: true, (stream, inner) => inner?.List(stream, password) ?? PartitionedDiskLister.List(stream, password))
        : null;
      if (content is null)
        result.Add(new(result.Count, volume.Name + RawSuffix, volume.Length, volume.Length,
          volume.Unavailable is null ? volume.Type : $"{volume.Type} (unavailable)", false, false, null, Kind: "lvm-volume"));
      else
        result.AddRange(content.Select((e, i) => e with { Index = result.Count + i, Name = $"{volume.Name}/{e.Name}" }).ToList());
    }
    return result;
  }

  /// <summary>
  /// Extracts everything, or the entries <paramref name="files"/> name. Volumes that cannot be read
  /// do not keep the others from being extracted; they are reported afterwards.
  /// </summary>
  /// <exception cref="LvmUnavailableException">A wanted volume cannot be read.</exception>
  public static void Extract(LvmVolumeGroup group, string outputDir, string? password, string[]? files) {
    ArgumentNullException.ThrowIfNull(group);
    var all = files is not { Length: > 0 };
    if (all || FormatHelpers.MatchesFilter(MetadataName, files!))
      FormatHelpers.WriteFile(outputDir, MetadataName, Encoding.UTF8.GetBytes(group.MetadataText));

    var unread = new List<string>();
    foreach (var volume in group.Volumes) {
      var prefix = volume.Name + "/";
      var inner = files?.Where(f => f.StartsWith(prefix, StringComparison.Ordinal)).Select(f => f[prefix.Length..]).ToArray();
      var raw = all || FormatHelpers.MatchesFilter(volume.Name + RawSuffix, files!);
      if (!raw && inner is not { Length: > 0 })
        continue;
      if (volume.Unavailable is { } reason) {
        unread.Add($"volume '{volume.Name}': {reason}");
        continue;
      }

      var target = Path.Combine(outputDir, volume.Name);
      if ((all || inner is { Length: > 0 }) && Inside(group.OpenVolume(volume.Name), tolerant: all, (stream, filesystem) => {
        if (filesystem is null)
          return PartitionedDiskLister.Extract(stream, target, password, all ? null : inner) ? target : null;
        filesystem.Extract(stream, target, password, all ? null : inner);
        return target;
      }) is not null)
        continue;

      if (!raw)
        continue;
      using var source = group.OpenVolume(volume.Name);
      using var output = FormatHelpers.CreateEntryFile(outputDir, volume.Name + RawSuffix);
      source.CopyTo(output, 1 << 20);
    }
    if (unread.Count > 0)
      throw new LvmUnavailableException(string.Join("; ", unread));
  }

  /// <summary>Opens a listed entry without extracting the volume around it; null when it needs extraction.</summary>
  /// <exception cref="LvmUnavailableException">The entry's volume cannot be read.</exception>
  public static Stream? OpenEntry(LvmVolumeGroup group, string entryName, string? password) {
    ArgumentNullException.ThrowIfNull(group);
    ArgumentException.ThrowIfNullOrWhiteSpace(entryName);
    var name = entryName.Replace('\\', '/').Trim('/');
    if (name == MetadataName)
      return new MemoryStream(Encoding.UTF8.GetBytes(group.MetadataText), writable: false);
    foreach (var volume in group.Volumes) {
      if (name == volume.Name + RawSuffix)
        return group.OpenVolume(volume.Name);
      if (name.StartsWith(volume.Name + "/", StringComparison.Ordinal))
        return Inside(group.OpenVolume(volume.Name), tolerant: false, (stream, inner) => inner?.OpenEntry(stream, name[(volume.Name.Length + 1)..], password));
    }
    return null;
  }

  /// <summary>
  /// Runs <paramref name="action"/> on a volume and the filesystem found in it, null when there is
  /// none. When <paramref name="tolerant"/>, a filesystem that is recognised but not readable
  /// counts as not recognised; otherwise its error is the caller's.
  /// </summary>
  private static T? Inside<T>(Stream volume, bool tolerant, Func<Stream, IArchiveFormatOperations?, T?> action) where T : class {
    if (_nesting >= MaxNesting)
      return null;
    ++_nesting;
    try {
      var inner = InnerFsDetector.Detect(volume) as IArchiveFormatOperations;
      volume.Position = 0;
      return action(volume, inner);
    } catch (Exception e) when (tolerant && e is IOException or InvalidDataException or NotSupportedException or ArgumentException or InvalidOperationException) {
      return null;
    } finally {
      --_nesting;
    }
  }
}
