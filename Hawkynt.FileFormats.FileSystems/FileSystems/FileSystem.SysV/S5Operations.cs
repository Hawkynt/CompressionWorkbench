using System.Security.Cryptography;
using Compression.Core.Layout;
using Compression.Registry;
using Compression.Registry.Streaming;

namespace FileSystem.SysV;

/// <summary>What the descriptors of System V and Xenix have in common.</summary>
internal static class S5Operations {
  public static List<ArchiveEntryInfo> List(Stream image, bool xenix) {
    using var tree = new S5Tree(image, xenix);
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
  public static void Extract(Stream image, bool xenix, string outputDir, string[]? files) {
    using var tree = new S5Tree(image, xenix);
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

  public static Stream OpenEntry(Stream image, bool xenix, string name) {
    using var tree = new S5Tree(image, xenix);
    var files = tree.Entries.Where(e => !e.Node.IsFolder).ToList();
    var entry = files.Find(e => e.Path == name) ?? files.Find(e => e.Path.Equals(name, StringComparison.OrdinalIgnoreCase));
    var bytes = entry == null ? [] : Read(tree, entry.Path, entry.Node);
    return new BoundedEntryStream(new MemoryStream(bytes, writable: false), bytes.Length, leaveOpen: false);
  }

  // ── changes ─────────────────────────────────────────────────────────────

  public static IReadOnlyList<DefragBlockInfo> Layout(Stream image, bool xenix, bool keepsList = true) {
    try {
      using var tree = new S5Tree(image, xenix);
      return tree.Layout(keepsList);
    } catch (Exception e) when (e is InvalidDataException or NotSupportedException) {
      // A volume that cannot be read claims nothing, and nothing of it is free either.
      return [];
    }
  }

  /// <summary>Clears what nobody can read any more, and returns how many bytes of it were not clear.</summary>
  public static long Wipe(Stream image, bool xenix, bool tails, bool deleted) {
    ArgumentNullException.ThrowIfNull(image);
    bool exact;
    using (var tree = new S5Tree(image, xenix)) {
      S5Editor.RequireChangeable(tree);
      exact = tree.IsListExact;
    }
    // Which free blocks hold the list is only known from a list that is right.
    if (!exact) S5Editor.Edit(image, xenix, _ => true);

    List<(long Offset, long Length)> unused;
    using (var tree = new S5Tree(image, xenix)) unused = [.. tree.Unused(tails, deleted)];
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
  public static void Add(Stream image, bool xenix, IReadOnlyList<ArchiveInputInfo> inputs) {
    ArgumentNullException.ThrowIfNull(image);
    ArgumentNullException.ThrowIfNull(inputs);
    var files = FormatHelpers.FilesOnly(inputs).ToList();
    try {
      S5Editor.Edit(image, xenix, editor => files.TrueForAll(f => editor.Add(f.Name, f.Data)), grows: true);
    } catch (IOException e) when (e is not EndOfStreamException) {
      RequireRebuildable(image, xenix, $"there is no room for the files ({e.Message.TrimEnd('.')})");
      ModifyRebuilder.Add(image, inputs, stream => ReadFiles(stream, xenix), built => Build(xenix, built), StringComparer.Ordinal);
    }
  }

  public static void Remove(Stream image, bool xenix, string[] names) {
    ArgumentNullException.ThrowIfNull(image);
    ArgumentNullException.ThrowIfNull(names);
    S5Editor.Edit(image, xenix, editor => names.Count(editor.Remove));
  }

  /// <summary>Builds the free list anew from what nothing holds, as <c>fsck -s</c> does.</summary>
  public static void RebuildFreeList(Stream image, bool xenix) {
    bool exact;
    using (var tree = new S5Tree(image, xenix)) exact = tree.IsListExact;
    if (!exact) S5Editor.Edit(image, xenix, _ => true);
  }

  private static void RequireRebuildable(Stream image, bool xenix, string why) {
    using var tree = new S5Tree(image, xenix);
    if ((tree.Damage ?? tree.Geometry.ReadOnly ?? tree.LostByRebuilding()) is { } reason)
      throw new NotSupportedException($"{tree.Geometry.Name}: the volume was left unchanged: {why}, and it cannot be laid out anew, because {reason}.");
  }

  private static byte[] Build(bool xenix, IReadOnlyList<(string Name, byte[] Data)> files) {
    using var image = new MemoryStream();
    var writer = new S5Writer(xenix ? S5Layout.Xenix : S5Layout.Aligned);
    foreach (var (name, data) in files) writer.AddFile(name, data);
    writer.WriteTo(image);
    return image.ToArray();
  }

  /// <summary>Every file's name and bytes.</summary>
  private static IEnumerable<(string Name, byte[] Data)> ReadFiles(Stream image, bool xenix) {
    using var tree = new S5Tree(image, xenix);
    foreach (var (path, node) in tree.Entries)
      if (!node.IsFolder) yield return (path, Read(tree, path, node));
  }

  /// <summary>Writes the files of a volume to a new one, if the volume loses nothing by that.</summary>
  public static void Rebuild(Stream source, Stream target, bool xenix, LayoutRebuildOptions options) {
    ArgumentNullException.ThrowIfNull(source);
    ArgumentNullException.ThrowIfNull(target);
    ArgumentNullException.ThrowIfNull(options);
    RequireRebuildable(source, xenix, "only its files would be kept");
    var writer = new S5Writer(xenix ? S5Layout.Xenix : S5Layout.Aligned) { MakeSparse = options.MakeSparse, DeduplicateWithLinks = options.DeduplicateWithLinks };
    foreach (var (name, data) in ReadFiles(source, xenix)) writer.AddFile(name, data);
    writer.WriteTo(target);
    options.OnProgress?.Invoke(target.Length, target.Length);
  }

  /// <summary>Makes a volume as small as its files allow. One that would lose something is passed on as it is.</summary>
  public static void Shrink(IArchiveShrinkable format, bool xenix, Stream input, Stream output) {
    ArgumentNullException.ThrowIfNull(input);
    ArgumentNullException.ThrowIfNull(output);
    try {
      RequireRebuildable(input, xenix, "only its files would be kept");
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
  public static void Defragment(Stream image, bool xenix, DefragOptions options) {
    ArgumentNullException.ThrowIfNull(image);
    ArgumentNullException.ThrowIfNull(options);
    Exception? failure = null;
    using (var tree = new S5Tree(image, xenix)) S5Editor.RequireChangeable(tree);

    DefragContentGuard.RunOrRebuild(image, stream => Fingerprints(stream, xenix),
      inPlace: () => {
        try {
          MoveBlocks(image, xenix, options);
        } catch (Exception e) {
          failure = e;
          throw;
        }
      },
      rebuild: () => {
        options.CancellationToken.ThrowIfCancellationRequested();
        RequireRebuildable(image, xenix, $"its blocks could not be arranged as asked ({failure?.Message.TrimEnd('.') ?? "the files did not read as before"})");
        var length = image.Length;
        DefragRebuilder.Rebuild(image, options, stream => ReadFiles(stream, xenix), files => {
          var built = Build(xenix, files);
          if (built.Length < length) Array.Resize(ref built, checked((int)length));
          return built;
        });
      });
  }

  private static void MoveBlocks(Stream image, bool xenix, DefragOptions options) {
    // A list that is right to begin with lets what comes after the moves be judged.
    RebuildFreeList(image, xenix);
    var mover = new S5Mover(xenix);
    mover.Init(image);
    long end;
    List<DefragBlockInfo> extents;
    using (var tree = new S5Tree(image, xenix)) (extents, end) = (tree.Layout(keepsList: false), tree.Geometry.End);
    void Progress(string phase, double fraction, IReadOnlyList<DefragBlockInfo> map, string status)
      => options.OnProgress?.Invoke(new DefragProgressEvent(phase, fraction, fraction == 0 ? 0 : -1, -1, image.Length, map, status));

    Progress("scanning", 0, extents, "Analysing layout");
    var moves = DefragPlanner.Plan([.. extents.Where(e => e.Offset < end)], mover.FirstDataByte, end, mover.BlockSize, options.Profile, options.Mode,
      holeSize: options.HoleSize, holeAt: options.HoleAt, metadataZone: options.MetadataZonePlacement);
    if (moves.Count > 0) {
      DefragPlannerExecutor.Execute(image, options, mover, moves, image.Length);
      mover.Finish(image);
      extents = [.. Layout(image, xenix)];
    }
    Progress("complete", 1, extents, moves.Count == 0 ? "Already defragmented" : "Defragmentation complete");
  }

  /// <summary>One hash for each name and its content; an error if the volume is damaged.</summary>
  private static List<byte[]> Fingerprints(Stream image, bool xenix) {
    using var tree = new S5Tree(image, xenix);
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
