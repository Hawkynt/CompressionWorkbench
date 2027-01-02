using System.Security.Cryptography;
using Compression.Core.Layout;
using Compression.Registry;
using Compression.Registry.Streaming;
using static FileSystem.Qnx4.Qnx4Layout;

namespace FileSystem.Qnx4;

/// <summary>What can be done with a whole QNX4 volume.</summary>
internal static class Qnx4Operations {
  public static List<ArchiveEntryInfo> List(Stream image) {
    using var tree = new Qnx4Tree(image);
    return [.. tree.Entries.Select((e, i) => {
      var size = Qnx4Tree.LengthOf(e.Node);
      var time = e.Node.Inode.ModifyTime;
      return new ArchiveEntryInfo(i, e.Path, size, size, "Stored", e.Node.IsFolder, false, time == 0 ? null : DateTimeOffset.FromUnixTimeSeconds(time).UtcDateTime);
    })];
  }

  /// <summary>
  /// Writes every file and folder that is known to be whole, then names what is damaged. A link
  /// is written as a file that holds its target, a device as an empty one.
  /// </summary>
  public static void Extract(Stream image, string outputDir, string[]? files) {
    using var tree = new Qnx4Tree(image);
    IReadOnlyList<Qnx4Name> selected = files == null ? tree.Entries : [.. tree.Entries.Where(e => FormatHelpers.MatchesFilter(e.Path, files))];
    InvalidDataException? damaged = null;
    var damagedCount = 0;
    foreach (var (path, node) in selected) {
      try {
        Qnx4Tree.RequireSound(path, node);
      } catch (InvalidDataException e) {
        damaged ??= e;
        ++damagedCount;
        continue;
      }
      if (node.IsFolder) {
        FormatHelpers.CreateEntryDirectory(outputDir, path);
        continue;
      }
      using var output = FormatHelpers.CreateEntryFile(outputDir, path);
      tree.CopyTo(node, output);
    }

    // Somebody who asked for some files only hears of the rest of the volume when it may be
    // the reason that one of them was not found.
    var missing = damagedCount == 1 ? "1 listed entry was" : $"{damagedCount} listed entries were";
    if ((files == null || selected.Count == 0) && tree.Damage is { } damage)
      throw new InvalidDataException($"QNX4: the volume is damaged: {damage}. {missing} not written.", damaged);
    if (damaged != null) throw new InvalidDataException($"{damaged.Message} {missing} not written.", damaged);
  }

  /// <summary>The content of an entry, in memory.</summary>
  public static byte[] Read(Qnx4Tree tree, string path, Qnx4Node node) {
    Qnx4Tree.RequireSound(path, node);
    using var content = new MemoryStream();
    tree.CopyTo(node, content);
    return content.ToArray();
  }

  public static Stream OpenEntry(Stream image, string name) {
    using var tree = new Qnx4Tree(image);
    var files = tree.Entries.Where(e => !e.Node.IsFolder).ToList();
    var entry = files.Find(e => e.Path == name) ?? files.Find(e => e.Path.Equals(name, StringComparison.OrdinalIgnoreCase));
    var bytes = entry == null ? [] : Read(tree, entry.Path, entry.Node);
    return new BoundedEntryStream(new MemoryStream(bytes, writable: false), bytes.Length, leaveOpen: false);
  }

  // ── changes ─────────────────────────────────────────────────────────────

  public static IReadOnlyList<DefragBlockInfo> Layout(Stream image) {
    try {
      using var tree = new Qnx4Tree(image);
      return tree.Layout();
    } catch (InvalidDataException) {
      // A volume that cannot be read claims nothing, and nothing of it is free either.
      return [];
    }
  }

  /// <summary>Clears what nobody can read any more, and returns how many bytes of it were not clear.</summary>
  public static long Wipe(Stream image, bool tails, bool deleted) {
    ArgumentNullException.ThrowIfNull(image);
    // The bitmap has to name every block of a file before free ones are cleared by it.
    var wiped = Qnx4Editor.Edit(image, editor => deleted ? editor.ClearRemovedRecords() : 0);
    List<(long Offset, long Length)> unused;
    using (var tree = new Qnx4Tree(image)) unused = [.. tree.Unused(tails, deleted)];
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

  /// <summary>
  /// Adds files where the volume lies, all or none. A full volume grows; where its bitmap cannot, it
  /// is laid out anew if it loses nothing by that.
  /// </summary>
  public static void Add(Stream image, IReadOnlyList<(string Name, byte[] Data)> files) {
    ArgumentNullException.ThrowIfNull(image);
    try {
      Qnx4Editor.Edit(image, editor => files.All(f => editor.Add(f.Name, f.Data)), grows: true);
    } catch (IOException e) when (e is not EndOfStreamException) {
      using var tree = new Qnx4Tree(image);
      RequireRebuildable(tree, $"there is no room for the files ({e.Message.TrimEnd('.')})");
      using var built = Build(tree, files);
      image.Position = 0;
      built.WriteTo(image);
      image.SetLength(built.Length);
    }
  }

  public static void Remove(Stream image, string[] names) {
    ArgumentNullException.ThrowIfNull(image);
    ArgumentNullException.ThrowIfNull(names);
    Qnx4Editor.Edit(image, editor => names.Count(editor.Remove));
  }

  /// <summary>
  /// A volume with the files of one that an earlier version of this library wrote, or null for any
  /// other: QNX refuses those.
  /// </summary>
  public static MemoryStream? LaidOutAnew(Stream image) {
    using var tree = new Qnx4Tree(image);
    if (!tree.IsLegacy) return null;
    Qnx4Editor.RequireChangeable(tree);
    return Build(tree);
  }

  private static MemoryStream Build(Qnx4Tree tree, IReadOnlyList<(string Name, byte[] Data)>? more = null) {
    var writer = new Qnx4Writer();
    foreach (var (path, node) in tree.Entries)
      if (!node.IsFolder) writer.AddFile(path, Read(tree, path, node), node.Inode.ModifyTime);
    foreach (var (name, data) in more ?? []) writer.AddFile(name, data);
    var result = new MemoryStream();
    writer.WriteTo(result);
    return result;
  }

  private static void RequireRebuildable(Qnx4Tree tree, string why) {
    if ((tree.Damage ?? tree.LostByRebuilding()) is { } reason)
      throw new NotSupportedException($"QNX4: the volume was left unchanged: {why}, and it cannot be laid out anew, because {reason}.");
  }

  /// <summary>Writes the files of a volume to a new one, if the volume loses nothing by that.</summary>
  public static void Rebuild(Stream source, Stream target, LayoutRebuildOptions options) {
    ArgumentNullException.ThrowIfNull(source);
    ArgumentNullException.ThrowIfNull(target);
    ArgumentNullException.ThrowIfNull(options);
    using var tree = new Qnx4Tree(source);
    RequireRebuildable(tree, "only its files would be kept");
    using var built = Build(tree);
    built.WriteTo(target);
    options.OnProgress?.Invoke(target.Length, target.Length);
  }

  /// <summary>Makes a volume as small as its files allow. One that would lose something is passed on as it is.</summary>
  public static void Shrink(Stream input, Stream output) {
    ArgumentNullException.ThrowIfNull(input);
    ArgumentNullException.ThrowIfNull(output);
    var source = input;
    try {
      using var tree = new Qnx4Tree(input);
      RequireRebuildable(tree, "only its files would be kept");
      var small = Build(tree);
      if (small.Length < input.Length || tree.IsLegacy) source = small;
    } catch (Exception e) when (e is InvalidDataException or NotSupportedException) {
      // Passed on as it is.
    }
    source.Position = 0;
    output.Position = 0;
    output.SetLength(0);
    source.CopyTo(output);
  }

  // ── defragmentation ─────────────────────────────────────────────────────

  /// <summary>Moves the blocks of files where the volume lies. The result is kept only if every file reads as before.</summary>
  public static void Defragment(Stream image, DefragOptions options) {
    ArgumentNullException.ThrowIfNull(image);
    ArgumentNullException.ThrowIfNull(options);
    Exception? failure = null;
    using (var tree = new Qnx4Tree(image)) Qnx4Editor.RequireChangeable(tree);

    DefragContentGuard.RunOrRebuild(image, Fingerprints,
      inPlace: () => {
        try {
          Qnx4Editor.Edit(image, _ => true);
          MoveBlocks(image, options);
        } catch (Exception e) {
          failure = e;
          throw;
        }
      },
      rebuild: () => {
        options.CancellationToken.ThrowIfCancellationRequested();
        MemoryStream built;
        using (var tree = new Qnx4Tree(image)) {
          RequireRebuildable(tree, $"its blocks could not be arranged as asked ({failure?.Message.TrimEnd('.') ?? "the files did not read as before"})");
          built = Build(tree);
        }
        image.Position = 0;
        built.WriteTo(image);
        image.SetLength(built.Length);
      });
  }

  private static void MoveBlocks(Stream image, DefragOptions options) {
    var mover = new Qnx4BlockMover();
    mover.Init(image);
    var extents = Layout(image);
    long end;
    using (var tree = new Qnx4Tree(image)) end = Math.Min((long)tree.BlockCount * BlockSize, image.Length / BlockSize * BlockSize);
    void Progress(string phase, double fraction, IReadOnlyList<DefragBlockInfo> map, string status)
      => options.OnProgress?.Invoke(new DefragProgressEvent(phase, fraction, fraction == 0 ? 0 : -1, -1, image.Length, map, status));

    Progress("scanning", 0, extents, "Analysing layout");
    var moves = DefragPlanner.Plan([.. extents.Where(e => e.Offset < end)], mover.FirstDataByte, end, mover.BlockSize, options.Profile, options.Mode,
      holeSize: options.HoleSize, holeAt: options.HoleAt, metadataZone: options.MetadataZonePlacement);
    if (moves.Count > 0) {
      DefragPlannerExecutor.Execute(image, options, mover, moves, image.Length);
      mover.Finish(image);
      extents = Layout(image);
    }
    Progress("complete", 1, extents, moves.Count == 0 ? "Already defragmented" : "Defragmentation complete");
  }

  /// <summary>One hash for each name and its content; an error if the volume is damaged.</summary>
  private static List<byte[]> Fingerprints(Stream image) {
    using var tree = new Qnx4Tree(image);
    if (tree.Damage is { } damage) throw new InvalidDataException($"QNX4: the volume is damaged: {damage}.");
    var result = new List<byte[]>();
    foreach (var (path, node) in tree.Entries) {
      using var sha = SHA256.Create();
      using (var sink = new CryptoStream(Stream.Null, sha, CryptoStreamMode.Write)) tree.CopyTo(node, sink);
      result.Add([.. sha.Hash!, .. System.Text.Encoding.UTF8.GetBytes(path)]);
    }
    return result;
  }
}
