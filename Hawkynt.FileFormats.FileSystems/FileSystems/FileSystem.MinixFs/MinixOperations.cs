using System.Security.Cryptography;
using Compression.Core.Layout;
using Compression.Registry;
using Compression.Registry.Streaming;

namespace FileSystem.MinixFs;

/// <summary>What the descriptors of the MINIX versions have in common: everything but creating a volume.</summary>
internal static class MinixOperations {
  private const int MaxListedSize = int.MaxValue;

  public static MinixTree Open(Stream image, params MinixMountedVersion[] versions) {
    var tree = new MinixTree(image);
    if (versions.Length == 0 || versions.Contains(tree.Geometry.Version)) return tree;
    var version = tree.Geometry.VersionName;
    tree.Dispose();
    throw new InvalidDataException($"MINIX: the volume is {version}.");
  }

  public static List<ArchiveEntryInfo> List(MinixTree tree) {
    using (tree)
      return [.. tree.Entries.Select((e, i) => {
        var size = tree.LengthOf(e.Node);
        var time = e.Node.Inode.ModifyTime;
        return new ArchiveEntryInfo(i, e.Path, size, size, "Stored", e.Node.IsDirectory, false, time == 0 ? null : DateTimeOffset.FromUnixTimeSeconds(time).UtcDateTime);
      })];
  }

  /// <summary>
  /// Writes every file and folder that is known to be whole, then names what is damaged. A link
  /// is written as a file that holds its target, a device as an empty one.
  /// </summary>
  public static void Extract(MinixTree tree, string outputDir, string[]? files) {
    using (tree) {
      IReadOnlyList<MinixTreeEntry> selected = files == null ? tree.Entries : [.. tree.Entries.Where(e => FormatHelpers.MatchesFilter(e.Path, files))];
      InvalidDataException? damaged = null;
      var damagedCount = 0;
      foreach (var (path, node) in selected) {
        if (node.IsDirectory) {
          FormatHelpers.CreateEntryDirectory(outputDir, path);
          continue;
        }
        try {
          MinixTree.RequireSound(path, node);
        } catch (InvalidDataException e) {
          damaged ??= e;
          ++damagedCount;
          continue;
        }
        using var output = FormatHelpers.CreateEntryFile(outputDir, path);
        tree.CopyTo(node, output);
      }

      // Somebody who asked for some files only hears of the rest of the volume when it may be
      // the reason that one of them was not found.
      var missing = damagedCount == 1 ? "1 listed file was" : $"{damagedCount} listed files were";
      if ((files == null || selected.Count == 0) && tree.Damage is { } damage)
        throw new InvalidDataException($"MINIX: the volume is damaged: {damage}. {missing} not written.", damaged);
      if (damaged != null)
        throw new InvalidDataException($"{damaged.Message} {missing} not written.", damaged);
    }
  }

  /// <summary>The content of an entry, in memory.</summary>
  public static byte[] Read(MinixTree tree, string path, MinixNode node) {
    MinixTree.RequireSound(path, node);
    if (tree.LengthOf(node) > MaxListedSize) throw new NotSupportedException($"MINIX: '{path}' is too long to be held in memory.");
    using var content = new MemoryStream();
    tree.CopyTo(node, content);
    return content.ToArray();
  }

  public static Stream OpenEntry(MinixTree tree, string name) {
    using (tree) {
      var files = tree.Entries.Where(e => !e.Node.IsDirectory).ToList();
      var entry = files.Find(e => e.Path == name) ?? files.Find(e => e.Path.Equals(name, StringComparison.OrdinalIgnoreCase));
      var bytes = entry == null ? [] : Read(tree, entry.Path, entry.Node);
      return new BoundedEntryStream(new MemoryStream(bytes, writable: false), bytes.Length, leaveOpen: false);
    }
  }

  /// <summary>How many bytes the names of a volume have.</summary>
  public static int NameLength(Stream image) => MinixMountedGeometry.Parse(image, requireWhole: false).NameLength;

  // ── changes ─────────────────────────────────────────────────────────────

  public static IReadOnlyList<DefragBlockInfo> Layout(Stream image, params MinixMountedVersion[] versions) {
    try {
      using var tree = Open(image, versions);
      return tree.Layout();
    } catch (Exception e) when (e is InvalidDataException or NotSupportedException) {
      // A volume that cannot be read claims nothing, and nothing of it is free either.
      return [];
    }
  }

  /// <summary>Clears what nobody can read any more, and returns how many bytes of it were not clear.</summary>
  public static long Wipe(Stream image, bool tails, bool deleted) {
    ArgumentNullException.ThrowIfNull(image);
    List<(long Offset, long Length)> unused;
    using (var tree = new MinixTree(image)) {
      if (tree.Damage is { } damage) throw new NotSupportedException($"MINIX: the volume was left unchanged, because it is damaged: {damage}.");
      unused = [.. tree.Unused(tails, deleted)];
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

  /// <summary>Adds files where the volume lies, and lays it out anew only when it is full and loses nothing by that.</summary>
  public static void Add(Stream image, IReadOnlyList<ArchiveInputInfo> inputs, Func<IReadOnlyList<(string Name, byte[] Data)>, byte[]> build) {
    ArgumentNullException.ThrowIfNull(image);
    ArgumentNullException.ThrowIfNull(inputs);
    var files = FormatHelpers.FilesOnly(inputs).ToList();
    try {
      MinixEditor.Edit(image, editor => files.TrueForAll(f => editor.Add(f.Name, f.Data)), grows: true);
    } catch (IOException e) {
      RequireRebuildable(image, $"there is no room for the files ({e.Message.TrimEnd('.')})");
      ModifyRebuilder.Add(image, inputs, ReadFiles, build, StringComparer.Ordinal);
    }
  }

  public static void Remove(Stream image, string[] names) {
    ArgumentNullException.ThrowIfNull(image);
    ArgumentNullException.ThrowIfNull(names);
    MinixEditor.Edit(image, editor => names.Count(editor.Remove));
  }

  private static void RequireRebuildable(Stream image, string why) {
    using var tree = new MinixTree(image);
    if ((tree.Damage ?? tree.LostByRebuilding()) is { } reason)
      throw new NotSupportedException($"MINIX: the volume was left unchanged: {why}, and it cannot be laid out anew, because {reason}.");
  }

  /// <summary>Every file's name and bytes.</summary>
  public static IEnumerable<(string Name, byte[] Data)> ReadFiles(Stream image) {
    using var tree = new MinixTree(image);
    foreach (var (path, node) in tree.Entries)
      if (!node.IsDirectory) yield return (path, Read(tree, path, node));
  }

  /// <summary>Hands the files of a volume to a writer, if the volume loses nothing by that.</summary>
  public static void Rebuild(Stream source, Stream target, LayoutRebuildOptions options, Action<string, byte[]> add, Action finish) {
    ArgumentNullException.ThrowIfNull(source);
    ArgumentNullException.ThrowIfNull(target);
    ArgumentNullException.ThrowIfNull(options);
    RequireRebuildable(source, "only its files would be kept");
    foreach (var (name, data) in ReadFiles(source)) add(name, data);
    finish();
    options.OnProgress?.Invoke(target.Length, target.Length);
  }

  /// <summary>Makes a volume as small as its files allow. One that would lose something is passed on as it is.</summary>
  public static void Shrink(IArchiveShrinkable format, Stream input, Stream output) {
    ArgumentNullException.ThrowIfNull(input);
    ArgumentNullException.ThrowIfNull(output);
    try {
      RequireRebuildable(input, "only its files would be kept");
    } catch (Exception e) when (e is InvalidDataException or NotSupportedException) {
      input.Position = 0;
      output.Position = 0;
      output.SetLength(0);
      input.CopyTo(output);
      return;
    }
    format.ShrinkDefault(input, output);
  }

  // ── defragmentation ─────────────────────────────────────────────────────

  /// <summary>Moves the blocks of files where the volume lies. The result is kept only if every file reads as before.</summary>
  public static void Defragment(Stream image, DefragOptions options, Func<IReadOnlyList<(string Name, byte[] Data)>, byte[]> build) {
    ArgumentNullException.ThrowIfNull(image);
    ArgumentNullException.ThrowIfNull(options);
    Exception? failure = null;
    using (var tree = new MinixTree(image))
      if (tree.Damage is { } damage) throw new NotSupportedException($"MINIX: the volume was left unchanged, because it is damaged: {damage}.");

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
        var length = image.Length;
        DefragRebuilder.Rebuild(image, options, ReadFiles, files => {
          var built = build(files);
          if (built.Length < length) Array.Resize(ref built, checked((int)length));
          return built;
        });
      });
  }

  private static void MoveBlocks(Stream image, DefragOptions options) {
    var mover = new MinixFsBlockMover();
    mover.Init(image);
    long end;
    List<DefragBlockInfo> extents;
    using (var tree = new MinixTree(image)) (extents, end) = (tree.Layout(), tree.Geometry.VolumeLength);
    void Progress(string phase, double fraction, IReadOnlyList<DefragBlockInfo> map, string status)
      => options.OnProgress?.Invoke(new DefragProgressEvent(phase, fraction, fraction == 0 ? 0 : -1, -1, image.Length, map, status));

    Progress("scanning", 0, extents, "Analysing layout");
    var moves = DefragPlanner.Plan([.. extents.Where(e => e.Offset < end)], mover.FirstDataByte, end, mover.BlockSize, options.Profile, options.Mode,
      holeSize: options.HoleSize, holeAt: options.HoleAt, metadataZone: options.MetadataZonePlacement);
    if (moves.Count > 0) {
      DefragPlannerExecutor.Execute(image, options, mover, moves, image.Length);
      extents = [.. Layout(image)];
    }
    Progress("complete", 1, extents, moves.Count == 0 ? "Already defragmented" : "Defragmentation complete");
  }

  /// <summary>One hash for each name and its content; an error if the volume is damaged.</summary>
  private static List<byte[]> Fingerprints(Stream image) {
    using var tree = new MinixTree(image);
    if (tree.Damage is { } damage) throw new InvalidDataException($"MINIX: the volume is damaged: {damage}.");
    var contents = new Dictionary<MinixNode, byte[]>();
    var result = new List<byte[]>();
    foreach (var (path, node) in tree.Entries) {
      if (!contents.TryGetValue(node, out var hash)) {
        using var sha = SHA256.Create();
        using (var sink = new CryptoStream(Stream.Null, sha, CryptoStreamMode.Write)) tree.CopyTo(node, sink);
        contents.Add(node, hash = sha.Hash!);
      }
      result.Add([.. hash, .. System.Text.Encoding.UTF8.GetBytes(path)]);
    }
    return result;
  }
}
