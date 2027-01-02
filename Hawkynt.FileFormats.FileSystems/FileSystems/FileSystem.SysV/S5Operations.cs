using System.Security.Cryptography;
using Compression.Core.Layout;
using Compression.Registry;
using Compression.Registry.Streaming;

namespace FileSystem.SysV;

/// <summary>What the descriptors of System V, Xenix, Coherent and the Seventh Edition have in common.</summary>
internal static class S5Operations {
  public static List<ArchiveEntryInfo> List(Stream image, S5Family family) {
    using var tree = new S5Tree(image, family);
    return [.. tree.Entries.Select((e, i) => {
      var size = tree.LengthOf(e.Node);
      var time = e.Node.Inode.ModifyTime;
      return new ArchiveEntryInfo(i, e.Path, size, size, "Stored", e.Node.IsFolder, false, time == 0 ? null : DateTimeOffset.FromUnixTimeSeconds(time).UtcDateTime);
    })];
  }

  /// <summary>
  /// Writes every file and folder that is known to be whole, then names what is damaged. A link
  /// is written as a file that holds its target, a device as an empty one.
  /// </summary>
  public static void Extract(Stream image, S5Family family, string outputDir, string[]? files) {
    using var tree = new S5Tree(image, family);
    IReadOnlyList<S5Entry> selected = files == null ? tree.Entries : [.. tree.Entries.Where(e => FormatHelpers.MatchesFilter(e.Path, files))];
    InvalidDataException? damaged = null;
    var damagedCount = 0;
    foreach (var (path, node) in selected) {
      if (node.IsFolder) {
        FormatHelpers.CreateEntryDirectory(outputDir, path);
        continue;
      }
      try {
        tree.RequireSound(path, node);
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
      throw new InvalidDataException($"{tree.Geometry.Name}: the volume is damaged: {damage}. {missing} not written.", damaged);
    if (damaged != null)
      throw new InvalidDataException($"{damaged.Message} {missing} not written.", damaged);
  }

  /// <summary>The content of an entry, in memory.</summary>
  public static byte[] Read(S5Tree tree, string path, S5Node node) {
    tree.RequireSound(path, node);
    if (tree.LengthOf(node) > int.MaxValue) throw new NotSupportedException($"{tree.Geometry.Name}: '{path}' is too long to be held in memory.");
    using var content = new MemoryStream();
    tree.CopyTo(node, content);
    return content.ToArray();
  }

  public static Stream OpenEntry(Stream image, S5Family family, string name) {
    using var tree = new S5Tree(image, family);
    var files = tree.Entries.Where(e => !e.Node.IsFolder).ToList();
    var entry = files.Find(e => e.Path == name) ?? files.Find(e => e.Path.Equals(name, StringComparison.OrdinalIgnoreCase));
    var bytes = entry == null ? [] : Read(tree, entry.Path, entry.Node);
    return new BoundedEntryStream(new MemoryStream(bytes, writable: false), bytes.Length, leaveOpen: false);
  }

  // ── changes ─────────────────────────────────────────────────────────────

  public static IReadOnlyList<DefragBlockInfo> Layout(Stream image, S5Family family, bool keepsList = true) {
    try {
      using var tree = new S5Tree(image, family);
      return tree.Layout(keepsList);
    } catch (Exception e) when (e is InvalidDataException or NotSupportedException) {
      // A volume that cannot be read claims nothing, and nothing of it is free either.
      return [];
    }
  }

  /// <summary>Clears what nobody can read any more, and returns how many bytes of it were not clear.</summary>
  public static long Wipe(Stream image, S5Family family, bool tails, bool deleted) {
    ArgumentNullException.ThrowIfNull(image);
    bool exact;
    using (var tree = new S5Tree(image, family)) {
      S5Editor.RequireChangeable(tree);
      exact = tree.IsListExact;
    }
    // Which free blocks hold the list is only known from a list that is right.
    if (!exact) S5Editor.Edit(image, family, _ => true);

    List<(long Offset, long Length)> unused;
    using (var tree = new S5Tree(image, family)) unused = [.. tree.Unused(tails, deleted)];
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
  public static void Add(Stream image, S5Family family, IReadOnlyList<ArchiveInputInfo> inputs) {
    ArgumentNullException.ThrowIfNull(image);
    ArgumentNullException.ThrowIfNull(inputs);
    var files = FormatHelpers.FilesOnly(inputs).ToList();
    try {
      S5Editor.Edit(image, family, editor => files.TrueForAll(f => editor.Add(f.Name, f.Data)), grows: true);
    } catch (IOException e) when (e is not EndOfStreamException) {
      RequireRebuildable(image, family, $"there is no room for the files ({e.Message.TrimEnd('.')})");
      var times = Times(image, family);
      foreach (var (name, _) in files) times.Remove(name);
      ModifyRebuilder.Add(image, inputs, stream => ReadFiles(stream, family), built => Build(family, built, times), StringComparer.Ordinal);
    }
  }

  public static void Remove(Stream image, S5Family family, string[] names) {
    ArgumentNullException.ThrowIfNull(image);
    ArgumentNullException.ThrowIfNull(names);
    S5Editor.Edit(image, family, editor => names.Count(editor.Remove));
  }

  /// <summary>Builds the free list anew from what nothing holds, as <c>fsck -s</c> does.</summary>
  public static void RebuildFreeList(Stream image, S5Family family) {
    bool exact;
    using (var tree = new S5Tree(image, family)) exact = tree.IsListExact;
    if (!exact) S5Editor.Edit(image, family, _ => true);
  }

  /// <summary>
  /// A volume with the files of one that an earlier version of this library wrote for Coherent, or
  /// null for any other: its pointer blocks have a form nobody else knows, and no list of free blocks.
  /// </summary>
  public static MemoryStream? LaidOutAnew(Stream image, S5Family family) {
    if (family != S5Family.Coherent) return null;
    using var tree = new S5Tree(image, family);
    if (!tree.Geometry.IsLegacy) return null;
    S5Editor.RequireChangeable(tree);
    var result = new MemoryStream();
    result.Write(Build(family, [.. ReadFiles(image, family)], []));
    return result;
  }

  private static void RequireRebuildable(Stream image, S5Family family, string why) {
    using var tree = new S5Tree(image, family);
    if ((tree.Damage ?? tree.Geometry.ReadOnly ?? tree.LostByRebuilding()) is { } reason)
      throw new NotSupportedException($"{tree.Geometry.Name}: the volume was left unchanged: {why}, and it cannot be laid out anew, because {reason}.");
  }

  private static byte[] Build(S5Family family, IReadOnlyList<(string Name, byte[] Data)> files, Dictionary<string, uint> times) {
    using var image = new MemoryStream();
    var writer = new S5Writer(S5Geometry.LayoutOfNew(family));
    foreach (var (name, data) in files) writer.AddFile(name, data, times.GetValueOrDefault(name));
    writer.WriteTo(image);
    return image.ToArray();
  }

  /// <summary>When each file was changed.</summary>
  private static Dictionary<string, uint> Times(Stream image, S5Family family) {
    using var tree = new S5Tree(image, family);
    return tree.Entries.Where(e => !e.Node.IsFolder).ToDictionary(e => e.Path, e => e.Node.Inode.ModifyTime, StringComparer.Ordinal);
  }

  /// <summary>Every file's name and bytes.</summary>
  private static IEnumerable<(string Name, byte[] Data)> ReadFiles(Stream image, S5Family family) {
    using var tree = new S5Tree(image, family);
    foreach (var (path, node) in tree.Entries)
      if (!node.IsFolder) yield return (path, Read(tree, path, node));
  }

  /// <summary>Writes the files of a volume to a new one, if the volume loses nothing by that.</summary>
  public static void Rebuild(Stream source, Stream target, S5Family family, LayoutRebuildOptions options) {
    ArgumentNullException.ThrowIfNull(source);
    ArgumentNullException.ThrowIfNull(target);
    ArgumentNullException.ThrowIfNull(options);
    RequireRebuildable(source, family, "only its files would be kept");
    var writer = new S5Writer(S5Geometry.LayoutOfNew(family)) { MakeSparse = options.MakeSparse, DeduplicateWithLinks = options.DeduplicateWithLinks };
    var times = Times(source, family);
    foreach (var (name, data) in ReadFiles(source, family)) writer.AddFile(name, data, times[name]);
    writer.WriteTo(target);
    options.OnProgress?.Invoke(target.Length, target.Length);
  }

  /// <summary>Makes a volume as small as its files allow. One that would lose something is passed on as it is.</summary>
  public static void Shrink(IArchiveShrinkable format, S5Family family, Stream input, Stream output) {
    ArgumentNullException.ThrowIfNull(input);
    ArgumentNullException.ThrowIfNull(output);
    try {
      RequireRebuildable(input, family, "only its files would be kept");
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
  public static void Defragment(Stream image, S5Family family, DefragOptions options) {
    ArgumentNullException.ThrowIfNull(image);
    ArgumentNullException.ThrowIfNull(options);
    Exception? failure = null;
    using (var tree = new S5Tree(image, family)) S5Editor.RequireChangeable(tree);

    DefragContentGuard.RunOrRebuild(image, stream => Fingerprints(stream, family),
      inPlace: () => {
        try {
          MoveBlocks(image, family, options);
        } catch (Exception e) {
          failure = e;
          throw;
        }
      },
      rebuild: () => {
        options.CancellationToken.ThrowIfCancellationRequested();
        RequireRebuildable(image, family, $"its blocks could not be arranged as asked ({failure?.Message.TrimEnd('.') ?? "the files did not read as before"})");
        var length = image.Length;
        var times = Times(image, family);
        DefragRebuilder.Rebuild(image, options, stream => ReadFiles(stream, family), files => {
          var built = Build(family, files, times);
          if (built.Length < length) Array.Resize(ref built, checked((int)length));
          return built;
        });
      });
  }

  private static void MoveBlocks(Stream image, S5Family family, DefragOptions options) {
    // A list that is right to begin with lets what comes after the moves be judged.
    RebuildFreeList(image, family);
    var mover = new S5Mover(family);
    mover.Init(image);
    long end;
    List<DefragBlockInfo> extents;
    using (var tree = new S5Tree(image, family)) (extents, end) = (tree.Layout(keepsList: false), tree.Geometry.End);
    void Progress(string phase, double fraction, IReadOnlyList<DefragBlockInfo> map, string status)
      => options.OnProgress?.Invoke(new DefragProgressEvent(phase, fraction, fraction == 0 ? 0 : -1, -1, image.Length, map, status));

    Progress("scanning", 0, extents, "Analysing layout");
    var moves = DefragPlanner.Plan([.. extents.Where(e => e.Offset < end)], mover.FirstDataByte, end, mover.BlockSize, options.Profile, options.Mode,
      holeSize: options.HoleSize, holeAt: options.HoleAt, metadataZone: options.MetadataZonePlacement);
    if (moves.Count > 0) {
      DefragPlannerExecutor.Execute(image, options, mover, moves, image.Length);
      mover.Finish(image);
      extents = [.. Layout(image, family)];
    }
    Progress("complete", 1, extents, moves.Count == 0 ? "Already defragmented" : "Defragmentation complete");
  }

  /// <summary>One hash for each name and its content; an error if the volume is damaged.</summary>
  private static List<byte[]> Fingerprints(Stream image, S5Family family) {
    using var tree = new S5Tree(image, family);
    if (tree.Damage is { } damage) throw new InvalidDataException($"{tree.Geometry.Name}: the volume is damaged: {damage}.");
    var contents = new Dictionary<S5Node, byte[]>();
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
