using Compression.Lib;
using Compression.NativeUI.Navigation;
using Compression.Registry;

namespace Compression.NativeUI.Editing;

/// <summary>A file or folder picked up for copying or moving: the folder it is in, and its name there.</summary>
/// <param name="From">The folder holding it — on disk or inside an archive.</param>
/// <param name="Name">Its name in that folder.</param>
/// <param name="IsFolder">True for a folder, which travels with everything beneath it.</param>
internal sealed record TransferItem(Location From, string Name, bool IsFolder) {
  /// <summary>The item's full entry path when <see cref="From"/> is inside an archive.</summary>
  public string EntryPath => From.ArchiveFolder + Name;

  /// <summary>The item's path on disk when <see cref="From"/> is a host folder.</summary>
  public string HostPath => Path.Combine(From.HostPath, Name);
}

/// <summary>
/// A file arriving from outside the shell with no path of its own — an attachment dragged out of a
/// mail client, say. Its content is read once, while it is written to where it is going.
/// </summary>
/// <param name="RelativePath">Its name, <c>/</c>-separated when it sits in a dropped folder.</param>
/// <param name="Open">Opens its content; null for a folder.</param>
internal sealed record IncomingFile(string RelativePath, Func<Stream>? Open) {
  public bool IsFolder => this.Open is null;
}

/// <summary>What a transfer did: the names it created in the target, in order.</summary>
internal sealed record TransferResult(IReadOnlyList<string> Created);

/// <summary>
/// Copies or moves files and folders between any two places the shell can show: host folders and
/// folders inside archives, in every combination.
/// </summary>
/// <remarks>
/// <para>
/// Nothing is ever overwritten. A name already taken in the target gets a number instead —
/// "report (2).txt" — which is also what makes pasting into the folder something came from produce
/// a copy rather than an error.
/// </para>
/// <para>
/// A move copies first and removes the sources only once every copy has landed, so a failure part
/// way leaves a duplicate rather than a loss. Two moves are cheaper than that and keep the bytes
/// where they are: within one disk volume it is a plain move, and within one archive it is a
/// <see cref="ArchiveOperations.Rename"/>.
/// </para>
/// </remarks>
internal static class Transfer {
  /// <summary>
  /// Why a transfer of <paramref name="items"/> into <paramref name="target"/> cannot happen, or null
  /// when it can. Asked before any file is touched.
  /// </summary>
  public static string? WhyNot(IReadOnlyList<TransferItem> items, Location target, bool move) {
    if (items.Count == 0) return "Nothing to paste.";

    if (target.IsInArchive) {
      if (!File.Exists(target.HostPath)) return $"No longer exists: {target.HostPath}";
      if (!IsModifiable(target.HostPath)) return $"{Path.GetFileName(target.HostPath)} cannot be modified.";
    } else if (!Directory.Exists(target.HostPath)) {
      return $"No longer exists: {target.HostPath}";
    }

    foreach (var item in items) {
      if (item.IsFolder && Contains(item, target))
        return $"{item.Name} cannot be put inside itself.";
      if (!item.IsFolder && !item.From.IsInArchive && target.IsInArchive && SamePath(item.HostPath, target.HostPath))
        return $"{item.Name} cannot be put inside itself.";
      if (move && item.From.IsInArchive && !IsModifiable(item.From.HostPath))
        return $"{item.Name} cannot be moved out of {Path.GetFileName(item.From.HostPath)}, which cannot be modified.";
    }

    return null;
  }

  /// <summary>
  /// Whether a drag of <paramref name="items"/> onto <paramref name="target"/> moves by default, as
  /// file managers decide it: within one disk volume, or within one archive, it moves; anywhere
  /// else it copies, because the source would otherwise vanish from a place the user is not looking.
  /// </summary>
  public static bool MovesByDefault(IReadOnlyList<TransferItem> items, Location target)
    => items.Count > 0 && items.All(item => item.From.IsInArchive
      ? target.IsInArchive && SamePath(item.From.HostPath, target.HostPath)
      : !target.IsInArchive && SameVolume(item.HostPath, target.HostPath));

  /// <summary>Why <paramref name="files"/> cannot be received into <paramref name="target"/>, or null when they can.</summary>
  public static string? WhyNot(IReadOnlyList<IncomingFile> files, Location target) {
    if (files.Count == 0) return "Nothing to receive.";
    if (files.FirstOrDefault(f => !IsSafeRelative(f.RelativePath)) is { } bad) return $"\"{bad.RelativePath}\" is not a name that can be written.";

    if (target.IsInArchive) {
      if (!File.Exists(target.HostPath)) return $"No longer exists: {target.HostPath}";
      if (!IsModifiable(target.HostPath)) return $"{Path.GetFileName(target.HostPath)} cannot be modified.";
    } else if (!Directory.Exists(target.HostPath)) {
      return $"No longer exists: {target.HostPath}";
    }

    return null;
  }

  /// <summary>
  /// Writes <paramref name="files"/> — content from another application — into <paramref name="target"/>,
  /// staged beside it and renamed into place. A dropped folder keeps its shape; a top-level name
  /// that is taken gets a number, as everywhere else.
  /// </summary>
  public static TransferResult Receive(IReadOnlyList<IncomingFile> files, Location target) {
    if (WhyNot(files, target) is { } refusal) throw new InvalidOperationException(refusal);

    var folder = target.IsInArchive ? Path.GetDirectoryName(Path.GetFullPath(target.HostPath))! : target.HostPath;
    var taken = new HashSet<string>(
      target.IsInArchive ? ChildNames(target.HostPath, target.ArchiveFolder ?? "") : Directory.EnumerateFileSystemEntries(folder).Select(p => Path.GetFileName(p)),
      StringComparer.OrdinalIgnoreCase);

    using var staging = new Staging(folder);
    var root = staging.NewPath();
    Directory.CreateDirectory(root);

    // One free name per top-level entry, so a dropped folder is renamed as a whole.
    var renamed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    var created = new List<string>();
    foreach (var file in files) {
      var parts = Normalize(file.RelativePath).Split('/');
      if (!renamed.TryGetValue(parts[0], out var top)) {
        top = FreeName(parts[0], taken);
        renamed[parts[0]] = top;
        created.Add(top);
      }

      var staged = Path.Combine([root, top, .. parts[1..]]);
      if (file.IsFolder) {
        Directory.CreateDirectory(staged);
        continue;
      }

      Directory.CreateDirectory(Path.GetDirectoryName(staged)!);
      using var source = file.Open!();
      using var destination = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16);
      source.CopyTo(destination);
    }

    if (target.IsInArchive) {
      var prefix = target.ArchiveFolder ?? "";
      var inputs = new List<ArchiveInput>();
      foreach (var top in created) {
        var staged = Path.Combine(root, top);
        if (Directory.Exists(staged)) CollectFolder(staged, prefix + top, inputs);
        else inputs.Add(new ArchiveInput(staged, prefix + top));
      }

      ArchiveOperations.Add(target.HostPath, inputs);
      VerifyArrived(target.HostPath, inputs);
    } else {
      foreach (var top in created) {
        var staged = Path.Combine(root, top);
        MoveOnDisk(staged, Path.Combine(folder, top), Directory.Exists(staged));
      }
    }

    return new(created);

    static string Normalize(string path) => path.Replace('\\', '/').Trim('/');
  }

  private static bool IsSafeRelative(string path) {
    var normalized = (path ?? "").Replace('\\', '/').Trim('/');
    return normalized.Length > 0
      && !Path.IsPathRooted(path)
      && normalized.Split('/').All(part => part is not ("" or "." or "..") && part.IndexOfAny(Path.GetInvalidFileNameChars()) < 0);
  }

  /// <summary>Copies, or with <paramref name="move"/> moves, <paramref name="items"/> into <paramref name="target"/>.</summary>
  /// <param name="items">What to transfer.</param>
  /// <param name="target">Where to.</param>
  /// <param name="move">Whether the sources go once every copy has landed.</param>
  /// <param name="password">The password entries are read from their archive with, when it is encrypted.</param>
  /// <exception cref="InvalidOperationException">The transfer is refused; see <see cref="WhyNot"/>.</exception>
  /// <exception cref="ArchivePasswordException">A source archive needs a (different) password; nothing was changed.</exception>
  public static TransferResult Run(IReadOnlyList<TransferItem> items, Location target, bool move, string? password = null) {
    if (WhyNot(items, target, move) is { } refusal) throw new InvalidOperationException(refusal);

    // Moving onto the folder something is already in changes nothing.
    var moving = move ? [.. items.Where(i => i.From != target)] : items;
    if (moving.Count == 0) return new([]);

    return target.IsInArchive
      ? IntoArchive(moving, target, move, password)
      : IntoFolder(moving, target.HostPath, move, password);
  }

  // ── into a host folder ──────────────────────────────────────────────────────────────────────

  private static TransferResult IntoFolder(IReadOnlyList<TransferItem> items, string folder, bool move, string? password) {
    var created = new List<string>();
    var taken = new HashSet<string>(Directory.EnumerateFileSystemEntries(folder).Select(Path.GetFileName)!, StringComparer.OrdinalIgnoreCase);

    // Everything written here is written beside its destination, under a staging name, and renamed
    // into place once complete: an interrupted transfer never leaves a truncated file under the real
    // name, and nothing is first unpacked onto some other volume only to be copied across.
    using var staging = new Staging(folder, password);
    foreach (var item in items) {
      var name = FreeName(item.Name, taken);
      var target = Path.Combine(folder, name);

      if (!item.From.IsInArchive && move && SameVolume(item.HostPath, target) && TryMoveOnDisk(item.HostPath, target, item.IsFolder)) {
        // Renamed in place.
      } else if (item.From.IsInArchive) {
        MoveOnDisk(staging.Materialize(item), target, item.IsFolder);
      } else {
        var partial = staging.NewPath();
        CopyOnDisk(item.HostPath, partial, item.IsFolder);
        MoveOnDisk(partial, target, item.IsFolder);
      }

      created.Add(name);
    }

    if (move) RemoveSources(items.Where(i => i.From.IsInArchive || Exists(i.HostPath, i.IsFolder)), password);
    return new(created);
  }

  // ── into an archive ─────────────────────────────────────────────────────────────────────────

  private static TransferResult IntoArchive(IReadOnlyList<TransferItem> items, Location target, bool move, string? password) {
    var archive = target.HostPath;
    var folder = target.ArchiveFolder ?? "";
    var created = new List<string>();
    var taken = new HashSet<string>(ChildNames(archive, folder), StringComparer.OrdinalIgnoreCase);

    // Within one archive a move is a rename: nothing is extracted and nothing re-added.
    var sameArchive = move
      ? items.Where(i => i.From.IsInArchive && SamePath(i.From.HostPath, archive)).ToList()
      : [];
    if (sameArchive.Count > 0) {
      var renames = new List<ArchiveRename>();
      foreach (var item in sameArchive) {
        var name = FreeName(item.Name, taken);
        renames.Add(new(item.EntryPath, folder + name));
        created.Add(name);
      }

      ArchiveOperations.Rename(archive, renames);
    }

    var rest = items.Except(sameArchive).ToList();
    if (rest.Count == 0) return new(created);

    // Entries on their way into the archive are staged beside it, on the volume it is written to.
    using var staging = new Staging(Path.GetDirectoryName(Path.GetFullPath(archive))!, password);
    var inputs = new List<ArchiveInput>();
    foreach (var item in rest) {
      var name = FreeName(item.Name, taken);
      var source = item.From.IsInArchive ? staging.Materialize(item) : item.HostPath;
      if (item.IsFolder) CollectFolder(source, folder + name, inputs);
      else inputs.Add(new ArchiveInput(source, folder + name));
      created.Add(name);
    }

    ArchiveOperations.Add(archive, inputs);

    // A format that keeps files but not bare folders (zip's modifier among them) accepts an empty
    // folder without complaint and stores nothing. Removing a moved source on the strength of Add
    // returning would lose it, so the archive is read back first.
    VerifyArrived(archive, inputs);
    if (move) RemoveSources(rest, password);
    return new(created);
  }

  // ── helpers ─────────────────────────────────────────────────────────────────────────────────

  /// <summary>
  /// <paramref name="name"/> if it is free, else the first free "stem (n).ext", which is then taken.
  /// </summary>
  internal static string FreeName(string name, ISet<string> taken) {
    var candidate = name;
    var extension = Path.GetExtension(name);
    var stem = extension.Length > 0 && extension.Length < name.Length ? name[..^extension.Length] : name;
    if (stem.Length == name.Length) extension = "";

    for (var n = 2; taken.Contains(candidate); ++n)
      candidate = $"{stem} ({n}){extension}";

    taken.Add(candidate);
    return candidate;
  }

  /// <summary>Whether <paramref name="target"/> is <paramref name="folder"/> itself or somewhere beneath it.</summary>
  private static bool Contains(TransferItem folder, Location target) {
    if (folder.From.IsInArchive) {
      if (!target.IsInArchive || !SamePath(folder.From.HostPath, target.HostPath))
        return false;
      // Entry names inside an archive are case-sensitive.
      return (target.ArchiveFolder ?? "").StartsWith(folder.EntryPath + "/", StringComparison.Ordinal);
    }

    var inside = Path.TrimEndingDirectorySeparator(folder.HostPath);
    var where = Path.TrimEndingDirectorySeparator(target.HostPath);
    return SamePath(where, inside) || where.StartsWith(inside + Path.DirectorySeparatorChar, PathComparison);
  }

  private static bool IsModifiable(string archivePath)
    => DeleteCapability.Evaluate(isBrowsingOsFolder: false, archivePath, selectedCount: 1) == DeleteMode.ModifiableArchive;

  /// <summary>The names directly inside <paramref name="folder"/> of an archive, implied folders included.</summary>
  private static IEnumerable<string> ChildNames(string archive, string folder) {
    var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    foreach (var entry in ArchiveOperations.List(archive, password: null)) {
      var path = entry.Name.Replace('\\', '/');
      if (!path.StartsWith(folder, StringComparison.Ordinal)) continue;

      var rest = path[folder.Length..].TrimStart('/');
      var slash = rest.IndexOf('/');
      var child = slash >= 0 ? rest[..slash] : rest;
      if (child.Length > 0) names.Add(child);
    }

    return names;
  }

  private static void CollectFolder(string source, string entryFolder, List<ArchiveInput> sink) {
    sink.Add(new ArchiveInput("", entryFolder + "/"));
    foreach (var dir in Directory.GetDirectories(source, "*", SearchOption.AllDirectories))
      sink.Add(new ArchiveInput("", entryFolder + "/" + Path.GetRelativePath(source, dir).Replace('\\', '/') + "/"));
    foreach (var file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
      sink.Add(new ArchiveInput(file, entryFolder + "/" + Path.GetRelativePath(source, file).Replace('\\', '/')));
  }

  /// <summary>
  /// Reads <paramref name="archive"/> back and throws when anything in <paramref name="inputs"/> is
  /// not in it: a file under its exact name, a folder either as a folder entry or through something
  /// stored beneath it.
  /// </summary>
  private static void VerifyArrived(string archive, IReadOnlyList<ArchiveInput> inputs) {
    var stored = ArchiveOperations.List(archive, password: null).Select(e => e.Name.Replace('\\', '/').TrimStart('/')).ToList();
    var names = new HashSet<string>(stored.Select(n => n.TrimEnd('/')), StringComparer.Ordinal);

    var missing = inputs
      .Select(i => (Name: i.EntryName.Replace('\\', '/').Trim('/'), i.IsDirectory))
      .Where(i => i.Name.Length > 0)
      .Where(i => i.IsDirectory
        ? !names.Contains(i.Name) && !stored.Any(n => n.StartsWith(i.Name + "/", StringComparison.Ordinal))
        : !names.Contains(i.Name))
      .Select(i => i.Name)
      .ToList();

    if (missing.Count > 0)
      throw new IOException(
        $"{Path.GetFileName(archive)} did not keep {string.Join(", ", missing.Take(5))}{(missing.Count > 5 ? $" and {missing.Count - 5} more" : "")}" +
        " — this format stores no empty folders. Nothing was removed from where it came from.");
  }

  private static void RemoveSources(IEnumerable<TransferItem> items, string? password = null) {
    foreach (var group in items.GroupBy(i => i.From.IsInArchive ? i.From.HostPath : null)) {
      if (group.Key is { } archive) {
        // A folder goes with everything under it; Remove takes the folder name and deletes the lot.
        ArchiveOperations.Remove(archive, [.. group.Select(i => i.IsFolder ? i.EntryPath + "/" : i.EntryPath)
          .Concat(group.Where(i => i.IsFolder).SelectMany(i => Descendants(archive, i.EntryPath, password)))]);
        continue;
      }

      foreach (var item in group)
        if (item.IsFolder) Directory.Delete(item.HostPath, recursive: true);
        else File.Delete(item.HostPath);
    }
  }

  /// <summary>Every entry beneath a folder of an archive — native removers match entry names, not folders.</summary>
  private static IEnumerable<string> Descendants(string archive, string folder, string? password = null) {
    var prefix = folder.TrimEnd('/') + "/";
    return ArchiveOperations.List(archive, password)
      .Select(e => e.Name.Replace('\\', '/'))
      .Where(n => n.StartsWith(prefix, StringComparison.Ordinal) && n.Length > prefix.Length);
  }

  private static bool Exists(string path, bool folder) => folder ? Directory.Exists(path) : File.Exists(path);

  private static bool SameVolume(string a, string b)
    => string.Equals(Path.GetPathRoot(Path.GetFullPath(a)), Path.GetPathRoot(Path.GetFullPath(b)), PathComparison);

  /// <summary>How host paths compare here: without regard to case on Windows and macOS, exactly elsewhere.</summary>
  internal static StringComparison PathComparison { get; } =
    OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

  internal static bool SamePath(string a, string b)
    => string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)), PathComparison);

  /// <summary>
  /// Moves by renaming when the file system allows it. Two folders under one root can still lie on
  /// different volumes — a mount point on Linux, a junction on Windows — and there the rename fails;
  /// returning false lets the caller copy and remove instead.
  /// </summary>
  private static bool TryMoveOnDisk(string source, string target, bool folder) {
    try {
      MoveOnDisk(source, target, folder);
      return true;
    } catch (IOException) when (!File.Exists(target) && !Directory.Exists(target) && Exists(source, folder)) {
      return false;
    }
  }

  private static void MoveOnDisk(string source, string target, bool folder) {
    if (folder) Directory.Move(source, target);
    else File.Move(source, target);
  }

  private static void CopyOnDisk(string source, string target, bool folder) {
    if (!folder) {
      File.Copy(source, target);
      return;
    }

    Directory.CreateDirectory(target);
    foreach (var dir in Directory.GetDirectories(source, "*", SearchOption.AllDirectories))
      Directory.CreateDirectory(Path.Combine(target, Path.GetRelativePath(source, dir)));
    foreach (var file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
      File.Copy(file, Path.Combine(target, Path.GetRelativePath(source, file)));
  }

  /// <summary>The prefix of the hidden staging folders a transfer creates beside its destination.</summary>
  internal const string StagingPrefix = ".cwb-transfer-";

  /// <summary>Raised with each staging folder as it is created; lets tests see where staging happens.</summary>
  internal static event Action<string>? StagingCreated;

  /// <summary>
  /// A hidden scratch folder beside a transfer's destination, on the same volume, so that what is
  /// staged there reaches its final name by a rename rather than a second copy.
  /// </summary>
  private sealed class Staging(string beside, string? password = null) : IDisposable {
    private readonly string _root = Path.Combine(beside, StagingPrefix + Guid.NewGuid().ToString("N")[..8]);

    /// <summary>A fresh, unused path inside the staging folder, created on first use.</summary>
    public string NewPath() {
      this.EnsureRoot();
      return Path.Combine(this._root, Guid.NewGuid().ToString("N")[..8]);
    }

    private void EnsureRoot() {
      if (Directory.Exists(this._root)) return;

      SweepAbandoned(Path.GetDirectoryName(this._root)!);

      var info = Directory.CreateDirectory(this._root);
      if (OperatingSystem.IsWindows()) info.Attributes |= FileAttributes.Hidden;
      StagingCreated?.Invoke(this._root);
    }

    /// <summary>Extracts <paramref name="item"/> — a folder with everything beneath it — and returns where it landed.</summary>
    public string Materialize(TransferItem item) {
      var archive = item.From.HostPath;
      var entries = item.IsFolder ? [.. Descendants(archive, item.EntryPath, password)] : new[] { item.EntryPath };
      var into = this.NewPath();
      Directory.CreateDirectory(into);
      // The target takes the names from the disk, so they have to be the archive's own.
      using (Compression.Registry.FormatHelpers.RequireFullNames())
        ArchiveOperations.Extract(archive, into, password, files: [.. entries.Where(e => !e.EndsWith('/'))]);

      var landed = Path.Combine(into, item.EntryPath.Replace('/', Path.DirectorySeparatorChar));
      if (item.IsFolder) Directory.CreateDirectory(landed);
      else if (!File.Exists(landed)) throw new IOException($"{item.Name} could not be read from {Path.GetFileName(archive)}.");
      return landed;
    }

    /// <summary>
    /// Deletes staging folders a crashed or killed transfer left behind in <paramref name="folder"/>.
    /// Only ones older than a day: a younger one may belong to a transfer still running elsewhere.
    /// </summary>
    private static void SweepAbandoned(string folder) {
      try {
        foreach (var stale in Directory.EnumerateDirectories(folder, StagingPrefix + "*"))
          if (DateTime.UtcNow - Directory.GetLastWriteTimeUtc(stale) > TimeSpan.FromDays(1))
            Directory.Delete(stale, recursive: true);
      } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
        // A sweep that cannot finish leaves the leftovers for the next one.
      }
    }

    public void Dispose() {
      try {
        if (Directory.Exists(this._root)) Directory.Delete(this._root, recursive: true);
      } catch (IOException) {
      } catch (UnauthorizedAccessException) {
      }
    }
  }
}
