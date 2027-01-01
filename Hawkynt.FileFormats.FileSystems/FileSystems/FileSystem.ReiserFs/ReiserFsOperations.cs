using System.Security.Cryptography;
using System.Text;
using Compression.Core.Layout;
using Compression.Registry;
using Compression.Registry.Streaming;

namespace FileSystem.ReiserFs;

/// <summary>What can be done with a ReiserFS volume, except making one.</summary>
internal static class ReiserFsOperations {
  public static List<ArchiveEntryInfo> List(Stream image) {
    using var volume = new ReiserFsVolume(image);
    return [.. volume.Entries.Select((e, i) => {
      var size = SizeOf(e.Object);
      return new ArchiveEntryInfo(i, e.Path, size, size, "Stored", e.Object.IsFolder, false, TimeOf(e.Object));
    })];
  }

  public static long SizeOf(ReiserObject item) => item.IsFile || item.IsLink ? Math.Max(item.Stat.Size, 0) : 0;

  public static DateTime TimeOf(ReiserObject item) => DateTimeOffset.FromUnixTimeSeconds(item.Stat.ModifyTime).UtcDateTime;

  /// <summary>
  /// Writes every file and folder that is known to be whole, then names what is damaged. A link is
  /// written as a file that holds its target, a device as an empty one.
  /// </summary>
  public static void Extract(Stream image, string outputDir, string[]? files) {
    using var volume = new ReiserFsVolume(image);
    IReadOnlyList<ReiserTreeEntry> selected = files == null ? volume.Entries : [.. volume.Entries.Where(e => FormatHelpers.MatchesFilter(e.Path, files))];
    InvalidDataException? damaged = null;
    var damagedCount = 0;
    foreach (var (path, item) in selected) {
      if (item.IsFolder) {
        FormatHelpers.CreateEntryDirectory(outputDir, path);
        continue;
      }
      try {
        ReiserFsVolume.RequireSound(path, item);
      } catch (InvalidDataException e) {
        damaged ??= e;
        ++damagedCount;
        continue;
      }
      using var output = FormatHelpers.CreateEntryFile(outputDir, path);
      volume.CopyTo(item, output);
    }

    // Somebody who asked for some files only hears of the rest of the volume when it may be the
    // reason that one of them was not found.
    var missing = damagedCount == 1 ? "1 listed file was" : $"{damagedCount} listed files were";
    if ((files == null || selected.Count == 0) && volume.Damage is { } damage)
      throw new InvalidDataException($"ReiserFS: the volume is damaged: {damage}. {missing} not written.", damaged);
    if (damaged != null) throw new InvalidDataException($"{damaged.Message} {missing} not written.", damaged);
  }

  public static Stream OpenEntry(Stream image, string name) {
    using var volume = new ReiserFsVolume(image);
    var files = volume.Entries.Where(e => !e.Object.IsFolder).ToList();
    var at = files.FindIndex(e => e.Path == name);
    if (at < 0) at = files.FindIndex(e => e.Path.Equals(name, StringComparison.OrdinalIgnoreCase));
    var scratch = new FileStream(Path.GetTempFileName(), FileMode.Create, FileAccess.ReadWrite, FileShare.None, 64 * 1024, FileOptions.DeleteOnClose);
    try {
      if (at >= 0) {
        ReiserFsVolume.RequireSound(files[at].Path, files[at].Object);
        volume.CopyTo(files[at].Object, scratch);
      }
      scratch.Position = 0;
      return new BoundedEntryStream(scratch, scratch.Length, leaveOpen: false);
    } catch {
      scratch.Dispose();
      throw;
    }
  }

  // ── changes ─────────────────────────────────────────────────────────────

  /// <exception cref="NotSupportedException">A change could make things worse, or would not be seen.</exception>
  public static void RequireChangeable(ReiserFsVolume volume) {
    if (volume.Damage is { } damage) throw new NotSupportedException($"ReiserFS: the volume was left unchanged, because it is damaged: {damage}.");
    if (volume.HasJournalDevice) throw new NotSupportedException("ReiserFS: the volume was left unchanged, because its log is on another device and may hold newer data.");
    if (volume.PendingTransactions > 0) throw new NotSupportedException("ReiserFS: the volume was left unchanged, because it was not unmounted: mount and unmount it once, or run reiserfsck.");
  }

  /// <summary>Clears what nobody can read any more, and returns how many bytes of it were not clear.</summary>
  public static long Wipe(Stream image, bool tails, bool deleted) {
    ArgumentNullException.ThrowIfNull(image);
    List<(long Offset, long Length)> unused;
    using (var volume = new ReiserFsVolume(image)) {
      RequireChangeable(volume);
      unused = [.. volume.Unused(tails, deleted)];
    }

    var wiped = 0L;
    var buffer = new byte[64 * 1024];
    var zeros = new byte[buffer.Length];
    foreach (var (offset, length) in unused)
      for (var done = 0L; done < length;) {
        var chunk = (int)Math.Min(buffer.Length, length - done);
        image.Position = offset + done;
        image.ReadExactly(buffer, 0, chunk);
        if (buffer.AsSpan(0, chunk).ContainsAnyExcept((byte)0)) {
          image.Position = offset + done;
          image.Write(zeros, 0, chunk);
          wiped += chunk;
        }
        done += chunk;
      }
    image.Flush();
    return wiped;
  }

  /// <summary>Every file's name and bytes.</summary>
  public static IEnumerable<(string Name, byte[] Data)> ReadFiles(Stream image) {
    using var volume = new ReiserFsVolume(image);
    foreach (var (path, item) in volume.Entries) {
      if (item.IsFolder) continue;
      ReiserFsVolume.RequireSound(path, item);
      using var content = new MemoryStream();
      volume.CopyTo(item, content);
      yield return (path, content.ToArray());
    }
  }

  public static (string Label, List<string> Folders) LabelAndFolders(Stream image) {
    using var volume = new ReiserFsVolume(image);
    return (volume.Label, [.. volume.Entries.Where(e => e.Object.IsFolder).Select(e => e.Path)]);
  }

  /// <exception cref="NotSupportedException">Laying the volume out anew would lose more than times and free space.</exception>
  public static void RequireRebuildable(Stream image, string why) {
    using var volume = new ReiserFsVolume(image);
    if ((volume.Damage ?? volume.LostByRebuilding()) is { } reason)
      throw new NotSupportedException($"ReiserFS: the volume was left unchanged: {why}, and it cannot be laid out anew, because {reason}.");
  }

  /// <summary>Makes a volume as small as its files allow. One that would lose something, or not become smaller, is passed on as it is.</summary>
  public static void Shrink(ILayoutOptimizable format, Stream input, Stream output) {
    ArgumentNullException.ThrowIfNull(input);
    ArgumentNullException.ThrowIfNull(output);
    using var smaller = RebuildVerb.CreateScratchStream();
    var result = input;
    try {
      format.RebuildStreaming(input, smaller, new LayoutRebuildOptions());
      if (smaller.Length > 0 && smaller.Length < input.Length) result = smaller;
    } catch (Exception e) when (e is IOException or InvalidDataException or NotSupportedException or InvalidOperationException) {
      // The volume stays as it is.
    }
    result.Position = 0;
    output.Position = 0;
    output.SetLength(0);
    result.CopyTo(output);
  }

  // ── defragmentation ─────────────────────────────────────────────────────

  /// <summary>Moves the blocks of files where the volume lies. The result is kept only if every file reads as before.</summary>
  public static void Defragment(Stream image, DefragOptions options, Action<Stream, DefragOptions> rebuild) {
    ArgumentNullException.ThrowIfNull(image);
    ArgumentNullException.ThrowIfNull(options);
    Exception? failure = null;
    using (var volume = new ReiserFsVolume(image)) RequireChangeable(volume);

    DefragContentGuard.RunOrRebuild(image, Fingerprints,
      inPlace: () => {
        try {
          MoveBlocks(image, options);
        } catch (Exception e) {
          failure = e;
          throw;
        }
      },
      rebuild: () => {
        options.CancellationToken.ThrowIfCancellationRequested();
        RequireRebuildable(image, $"its blocks could not be arranged as asked ({failure?.Message.TrimEnd('.') ?? "the files did not read as before"})");
        rebuild(image, options);
      });
  }

  private static void MoveBlocks(Stream image, DefragOptions options) {
    var mover = new ReiserFsBlockMover();
    mover.Init(image);
    long end;
    List<DefragBlockInfo> extents;
    using (var volume = new ReiserFsVolume(image)) (extents, end) = (volume.Layout(), volume.VolumeLength);
    void Progress(string phase, double fraction, IReadOnlyList<DefragBlockInfo> map, string status)
      => options.OnProgress?.Invoke(new DefragProgressEvent(phase, fraction, fraction == 0 ? 0 : -1, -1, image.Length, map, status));

    Progress("scanning", 0, extents, "Analysing layout");
    var moves = DefragPlanner.Plan([.. extents.Where(e => e.Offset < end)], mover.FirstDataByte, end, mover.BlockSize, options.Profile, options.Mode,
      holeSize: options.HoleSize, holeAt: options.HoleAt, metadataZone: options.MetadataZonePlacement);
    if (moves.Count > 0) {
      DefragPlannerExecutor.Execute(image, options, mover, moves, image.Length);
      using var volume = new ReiserFsVolume(image);
      extents = volume.Layout();
    }
    Progress("complete", 1, extents, moves.Count == 0 ? "Already defragmented" : "Defragmentation complete");
  }

  /// <summary>One hash for each name and its content; an error if the volume is damaged.</summary>
  private static List<byte[]> Fingerprints(Stream image) {
    using var volume = new ReiserFsVolume(image);
    if (volume.Damage is { } damage) throw new InvalidDataException($"ReiserFS: the volume is damaged: {damage}.");
    var contents = new Dictionary<ReiserObject, byte[]>();
    var result = new List<byte[]>();
    foreach (var (path, item) in volume.Entries) {
      if (!contents.TryGetValue(item, out var hash)) {
        using var sha = SHA256.Create();
        using (var sink = new CryptoStream(Stream.Null, sha, CryptoStreamMode.Write)) volume.CopyTo(item, sink);
        contents.Add(item, hash = sha.Hash!);
      }
      result.Add([.. hash, .. Encoding.UTF8.GetBytes(path)]);
    }
    return result;
  }
}
