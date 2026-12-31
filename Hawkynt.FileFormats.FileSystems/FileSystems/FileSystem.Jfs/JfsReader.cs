using System.Numerics;
using Compression.Registry;

namespace FileSystem.Jfs;

/// <summary>
/// Reads JFS volumes as <c>mkfs.jfs</c>, Linux and <see cref="JfsWriter"/> make them: files and
/// folders of any size, holes, links, and the format of OS/2.
/// </summary>
/// <remarks>
/// JFS has no checksums. <see cref="Verify"/> therefore compares what the volume records twice:
/// the blocks and names every inode counts, the block map and the inode map.
/// </remarks>
public sealed class JfsReader : IDisposable {
  private readonly JfsVolume _volume;
  private readonly List<JfsEntry> _entries = [];
  private readonly Dictionary<uint, List<string>> _names = [];
  private readonly Dictionary<uint, JfsFolder> _folders = [];
  private readonly Dictionary<uint, string> _problems = [];
  private bool _isVerified;
  private string? _foreignContent;

  /// <summary>Block size in bytes, as the superblock records it.</summary>
  public int BlockSize => JfsVolume.BlockSize;

  /// <summary>
  /// Gets the entries.
  /// </summary>
  public IReadOnlyList<JfsEntry> Entries => this._entries;

  /// <summary>Total size of the backing image in bytes.</summary>
  public long Length => this._volume.Length;

  /// <summary>Blocks of the volume itself; the workspace of <c>fsck</c> and the log lie behind them.</summary>
  internal long VolumeBlocks => this._volume.Blocks;

  /// <summary>The first thing found to be wrong with the volume, or null. Complete after <see cref="Verify"/>.</summary>
  internal string? Damage => this._volume.Damage;

  /// <summary>What of a sound volume cannot be judged, or null.</summary>
  internal string? Unsupported => this._volume.IsClean ? null
    : "the volume was not unmounted cleanly; its log can hold later changes, which are not replayed";

  /// <summary>
  /// Initializes a new instance of <see cref="JfsReader"/>.
  /// </summary>
  public JfsReader(Stream stream, bool leaveOpen = true) {
    ArgumentNullException.ThrowIfNull(stream);
    if (stream.CanSeek) stream.Position = 0;
    try {
      this._volume = new(stream, leaveOpen);
      this.ReadFolders();
    } catch (Exception e) when (e is InvalidDataException or NotSupportedException && !e.Message.StartsWith("JFS", StringComparison.Ordinal)) {
      this._volume?.Dispose();
      throw e is NotSupportedException ? new NotSupportedException($"JFS: {e.Message}.", e) : new InvalidDataException($"JFS: {e.Message}.", e);
    }
  }

  /// <summary>
  /// Releases resources held by this instance.
  /// </summary>
  public void Dispose() => this._volume.Dispose();

  internal static uint ReadPxdLength(ReadOnlySpan<byte> pxd) => (uint)JfsVolume.ReadRun(pxd).Count;

  internal static ulong ReadPxdAddress(ReadOnlySpan<byte> pxd) => (ulong)JfsVolume.ReadRun(pxd).Address;

  // ── the tree ───────────────────────────────────────────────────────────

  private void ReadFolders() {
    var root = this._volume.ReadInode(JfsVolume.RootInode);
    if (!root.IsDirectory) throw new InvalidDataException("JFS: the root folder is damaged.");

    var pending = new Stack<(string Path, uint Inode, uint Parent)>();
    this.Open(root, "", root.Number, pending);
    while (pending.TryPop(out var name)) {
      if (!this._names.TryGetValue(name.Inode, out var names)) this._names.Add(name.Inode, names = []);
      names.Add(name.Path);
      JfsInode inode;
      try {
        inode = this._volume.ReadInode(name.Inode);
      } catch (InvalidDataException e) {
        this._volume.Note($"'{name.Path}': {e.Message}");
        this._problems.TryAdd(name.Inode, e.Message);
        this._entries.Add(new() { Name = name.Path, InodeNumber = name.Inode });
        continue;
      }
      if (inode.IsDirectory && (name.Inode == root.Number || names.Count > 1)) {
        this._volume.Note($"the folder '{name.Path}' has more than one name");
        continue;
      }

      this._entries.Add(new() {
        Name = name.Path,
        Size = inode.IsFile || inode.IsLink ? inode.Size : 0,
        IsDirectory = inode.IsDirectory,
        InodeNumber = name.Inode,
        LastModified = inode.Modified == 0 ? null : DateTimeOffset.FromUnixTimeSeconds(inode.Modified).UtcDateTime,
      });
      if (inode.IsDirectory) this.Open(inode, name.Path, name.Parent, pending);
    }
  }

  private void Open(JfsInode inode, string path, uint parent, Stack<(string, uint, uint)> pending) {
    if (JfsVolume.ParentOf(inode) != parent) this._volume.Note($"the folder '{path}' belongs to another one");
    var folder = this._volume.ReadFolder(inode, path);
    this._folders.Add(inode.Number, folder);
    for (var i = folder.Names.Count - 1; i >= 0; --i)
      pending.Push((path.Length == 0 ? folder.Names[i].Text : $"{path}/{folder.Names[i].Text}", folder.Names[i].Inode, inode.Number));
  }

  // ── contents ───────────────────────────────────────────────────────────

  /// <summary>Throws when an entry cannot be read as it was written, as far as is known.</summary>
  /// <exception cref="InvalidDataException">It is damaged.</exception>
  /// <exception cref="NotSupportedException">It is sound, but uses something this library cannot read.</exception>
  internal void EnsureReadable(JfsEntry entry) => this.Contents(entry);

  /// <summary>The inode and the extents of a file, checked.</summary>
  private (JfsInode? Inode, JfsExtentTree Tree) Contents(JfsEntry entry) {
    var none = new JfsExtentTree([], []);
    if (entry.IsDirectory) return (null, none);
    try {
      if (this._problems.TryGetValue(entry.InodeNumber, out var problem)) throw new InvalidDataException(problem);
      var inode = this._volume.ReadInode(entry.InodeNumber);
      if (this._names[inode.Number].Count > inode.Links) throw new InvalidDataException("its inode has more names than it counts");
      if (!inode.HasExtents) {
        this.CheckExtents(inode, none); // a file whose kind or size has changed still counts its blocks
        return (inode, none);
      }
      var tree = this._volume.ReadExtents(inode);
      this.CheckExtents(inode, tree);
      foreach (var extent in tree.Extents)
        if (extent.IsRecorded && !this._volume.Holds(extent.Address, extent.Count))
          throw new InvalidDataException("it lies past the end of the image");
      return (inode, tree);
    } catch (InvalidDataException e) {
      throw new InvalidDataException($"JFS: '{entry.Name}' is damaged: {e.Message}.", e);
    } catch (NotSupportedException e) {
      throw new NotSupportedException($"JFS: '{entry.Name}': {e.Message}.", e);
    }
  }

  private void CheckExtents(JfsInode inode, JfsExtentTree tree) {
    // Earlier versions of this library gave an empty file a block when they added it.
    var isOldEmptyFile = inode.Size == 0 && inode.BlockCount == 1 && this._volume.HasStampOfThisLibrary;
    if (!isOldEmptyFile && tree.Extents.Count > 0 && tree.Extents[^1] is var last && last.Logical + last.Count > (inode.Size + this.BlockSize - 1) / this.BlockSize)
      throw new InvalidDataException("it has blocks past its end");
    if (tree.Extents.Sum(e => e.Count) + tree.Pages.Count + JfsVolume.AttributeRuns(inode).Sum(r => r.Count) != inode.BlockCount)
      throw new InvalidDataException("it does not have the blocks it counts");
  }

  /// <summary>
  /// Decodes the supplied input.
  /// </summary>
  public byte[] Extract(JfsEntry entry) {
    ArgumentNullException.ThrowIfNull(entry);
    if (entry.Size > Array.MaxLength)
      throw new IOException(
        $"JFS: '{entry.Name}' is {entry.Size:N0} bytes, past the array limit; use ExtractTo.");
    using var contents = new MemoryStream();
    this.ExtractTo(entry, contents);
    return contents.ToArray();
  }

  /// <summary>
  /// Writes <paramref name="entry" />'s contents into <paramref name="destination" />, one extent
  /// at a time; a link is its target. Returns the number of bytes written.
  /// </summary>
  public long ExtractTo(JfsEntry entry, Stream destination) {
    ArgumentNullException.ThrowIfNull(entry);
    ArgumentNullException.ThrowIfNull(destination);
    var (inode, tree) = this.Contents(entry);
    if (inode is not { IsFile: true } and not { IsLink: true }) return 0;
    if (inode.IsShortLink) {
      destination.Write(inode.Bytes, JfsVolume.InlineLinkOffset, (int)inode.Size);
      return inode.Size;
    }

    var written = 0L;
    foreach (var extent in tree.Extents) {
      WriteHole(destination, extent.Logical * this.BlockSize - written);
      written = extent.Logical * this.BlockSize;
      var length = Math.Min(extent.Count * this.BlockSize, inode.Size - written);
      if (extent.IsRecorded) this._volume.CopyTo(extent.Address * this.BlockSize, destination, length);
      else WriteHole(destination, length);
      written += length;
    }
    WriteHole(destination, inode.Size - written);
    return inode.Size;
  }

  /// <summary>Zeros; in a file they take no space where the host can leave them out.</summary>
  private static void WriteHole(Stream destination, long length) {
    if (length <= 0) return;
    if (destination is FileStream file && file.Position == file.Length) {
      file.SetLength(file.Position + length);
      file.Seek(0, SeekOrigin.End);
      return;
    }
    var zeros = new byte[(int)Math.Min(length, 81920)];
    for (; length > 0; length -= zeros.Length)
      destination.Write(zeros, 0, (int)Math.Min(length, zeros.Length));
  }

  /// <summary>
  /// Where on disk <paramref name="entry" />'s bytes actually sit, one xtree
  /// extent at a time, along with the byte offset of the descriptor that names
  /// each of them.
  /// </summary>
  /// <remarks>
  /// The block allocation map says which blocks are taken; it does not say by
  /// whom. Reporting a layout without that leaves anything trying to move a
  /// file with nothing to repoint, so the extents are read from the file's own
  /// xtree, which is where the answer lives.
  /// </remarks>
  public IEnumerable<(long Offset, long Length, long DescriptorOffset)> EnumerateDataExtents(JfsEntry entry) {
    ArgumentNullException.ThrowIfNull(entry);
    var (inode, tree) = this.Contents(entry);
    foreach (var extent in tree.Extents) {
      var length = Math.Min(extent.Count * this.BlockSize, inode!.Size - extent.Logical * this.BlockSize);
      if (length > 0) yield return (extent.Address * this.BlockSize, length, extent.DescriptorOffset);
    }
  }

  // ── what the volume records twice ──────────────────────────────────────

  /// <summary>
  /// Compares every inode, the inode map and the block map with one another. Afterwards
  /// <see cref="Damage"/> is complete, and files whose blocks cannot be theirs are refused.
  /// </summary>
  internal void Verify() {
    if (this._isVerified) return;
    this._isVerified = true;
    var owned = this._volume.Reserved.Select(r => (r.Address, r.Count, Owner: 0u)).ToList();
    var unnamed = 0L;
    for (var group = 0L; group < this._volume.GroupCount; ++group) {
      List<(int Index, long Address)> pieces;
      try {
        pieces = this._volume.InodeExtents(group);
      } catch (InvalidDataException e) {
        this._volume.Note(e.Message);
        continue;
      }
      var free = 0;
      foreach (var (index, address) in pieces) {
        owned.Add((address, JfsVolume.BlocksPerInodeExtent, 0));
        var used = this._volume.UsedInodes(group, index);
        free += JfsVolume.InodesPerExtent - BitOperations.PopCount(used);
        for (var i = 0; i < JfsVolume.InodesPerExtent; ++i) {
          if ((used & 0x80000000u >> i) == 0) continue;
          var number = (uint)(group * JfsVolume.InodesPerGroup + index * JfsVolume.InodesPerExtent + i);
          if (!this.VerifyInode(number, owned)) ++unnamed;
        }
      }
      if (free != this._volume.CountedFreeInodes(group)) this.Contradiction($"inode group {group} does not count its inodes right");
    }
    if (unnamed > 0) this.Contradiction(unnamed == 1 ? "a file or folder has lost its name" : $"{unnamed:N0} files and folders have lost their names");
    this.VerifyBlocks(owned);
  }

  /// <summary>Notes what is only wrong when nothing is left in the log.</summary>
  private void Contradiction(string damage) {
    if (this._volume.IsClean) this._volume.Note(damage);
  }

  /// <summary>Collects what an inode owns; false when it should have a name and has none.</summary>
  private bool VerifyInode(uint number, List<(long Address, long Count, uint Owner)> owned) {
    const uint FirstOrdinary = 4;
    var names = this._names.GetValueOrDefault(number);
    var called = names is null ? $"inode {number}" : $"'{names[0]}'";
    try {
      var inode = this._volume.ReadInode(number);
      var blocks = 0L;
      void Claim(long address, long count) {
        blocks += count;
        owned.Add((address, count, number));
      }
      foreach (var (address, count) in JfsVolume.AttributeRuns(inode)) Claim(address, count);
      if (inode.HasExtents || inode.IsDirectory) {
        var tree = inode.IsDirectory ? this._volume.ReadFolderIndex(inode) : this._volume.ReadExtents(inode);
        foreach (var extent in tree.Extents) Claim(extent.Address, extent.Count);
        foreach (var page in tree.Pages) Claim(page, 1);
        if (!inode.IsDirectory) this.CheckExtents(inode, tree);
      }
      if (this._folders.TryGetValue(number, out var folder))
        foreach (var page in folder.Pages) Claim(page, 1);
      else if (inode.IsDirectory)
        return false; // what it owns is unknown, but that it is lost is said
      if (blocks != inode.BlockCount) this.Contradiction($"{called} does not have the blocks it counts");

      if (inode.IsDirectory) {
        var folders = folder!.Names.Count(n => this._folders.ContainsKey(n.Inode));
        // Earlier versions of this library left the count alone when they removed a folder.
        if (inode.Links != folders + 2 && !this._volume.HasStampOfThisLibrary) this.Contradiction($"{called} does not count its folders right");
      } else if (number >= FirstOrdinary && names != null && names.Count != inode.Links) {
        this.Contradiction($"{called} does not count its names right");
      }
      this.NoteForeignContent(inode, names);
      return names != null || number < FirstOrdinary;
    } catch (InvalidDataException e) {
      this._volume.Note($"{called}: {e.Message}");
      this._problems.TryAdd(number, e.Message);
      return true;
    } catch (NotSupportedException) {
      this._foreignContent ??= $"{called} is compressed";
      return true; // said when it is read
    }
  }

  private void VerifyBlocks(List<(long Address, long Count, uint Owner)> owned) {
    owned.Sort();
    (long End, uint Owner) last = (0, 0);
    foreach (var (address, count, owner) in owned) {
      if (address < last.End) {
        this.Suspect(owner, "it shares blocks with something else");
        this.Suspect(last.Owner, "it shares blocks with something else");
      }
      if (address + count > last.End) last = (address + count, owner);
    }

    try {
      var next = 0;
      var orphans = 0L;
      foreach (var (first, words, countsAreRight) in this._volume.ReadBlockMap()) {
        if (!countsAreRight) this.Contradiction("the block map does not count its blocks right");
        var end = Math.Min(first + JfsVolume.BlocksPerMapPage, this._volume.Blocks);
        var expected = new uint[words.Length];
        for (; next < owned.Count && owned[next].Address < end; ++next) {
          var (address, count, owner) = owned[next];
          for (var block = Math.Max(address, first); block < Math.Min(address + count, end); ++block) {
            var at = (int)(block - first);
            var bit = 0x80000000u >> at % 32;
            expected[at / 32] |= bit;
            if ((words[at / 32] & bit) != 0) continue;
            // A page that counts right was not changed; then it is the file that points elsewhere.
            if (countsAreRight) { if (this._volume.IsClean) this.Suspect(owner, "it lies in blocks that count as free"); }
            else this.Contradiction("blocks in use count as free");
          }
          if (address + count > end) break;
        }
        for (var i = 0; i < words.Length; ++i) orphans += BitOperations.PopCount(words[i] & ~expected[i]);
      }
      if (orphans > 0) this.Contradiction($"{orphans:N0} blocks in use belong to nothing");
    } catch (InvalidDataException e) {
      this._volume.Note(e.Message);
    }
  }

  private void Suspect(uint owner, string problem) {
    var name = this._names.GetValueOrDefault(owner)?[0];
    this.Contradiction(name == null ? "structures of the volume share blocks or count as free" : $"'{name}': {problem}");
    if (owner != 0) this._problems.TryAdd(owner, problem);
  }

  // ── what may be changed ────────────────────────────────────────────────

  /// <summary>Why the free blocks of this volume are not known well enough to erase them, or null.</summary>
  internal string? FindWipeObstacle() {
    this.Verify();
    return this.Damage ?? this.Unsupported;
  }

  /// <summary>
  /// Why the editors and the rebuild would lose something of this volume, or null: they know only
  /// what <see cref="JfsWriter"/> writes.
  /// </summary>
  internal string? FindEditObstacle()
    => !this._volume.HasStampOfThisLibrary ? "only volumes this library wrote can be edited"
      : this.FindWipeObstacle() ?? (this._foreignContent is { } content ? $"{content}, which this library cannot write" : null);

  /// <summary>Whether <see cref="JfsMutator"/> can edit the volume where it is.</summary>
  internal bool HasFixedPlaces => this._volume.HasFixedPlaces;

  private void NoteForeignContent(JfsInode inode, List<string>? names) {
    if (this._foreignContent != null) return;
    var name = names?[0] ?? "the root folder";
    this._foreignContent = JfsVolume.HasAttributes(inode) ? $"'{name}' has attributes"
      : inode.IsDirectory ? inode.NextIndex > 2 ? $"'{name}' has an index" : null
      : inode.IsLink ? $"'{name}' is a link"
      : !inode.IsFile ? $"'{name}' is a device, a pipe or a socket"
      : inode.Links > 1 ? $"'{name}' has several names"
      : this._volume.ReadExtents(inode) is var tree && (tree.Pages.Count > 0 || tree.Extents.Any(e => !e.IsRecorded)
        || inode.Size > 0 && tree.Extents.Sum(e => e.Count) != (inode.Size + this.BlockSize - 1) / this.BlockSize) ? $"'{name}' has holes or many pieces"
      : null;
  }

  /// <summary>
  /// Every range in use: the extents of the files under their names, everything else the block map
  /// counts, and all that lies behind the volume, as structures.
  /// </summary>
  internal List<DefragBlockInfo> Layout() {
    var result = new List<DefragBlockInfo>();
    var seen = new HashSet<uint>();
    foreach (var entry in this._entries) {
      if (entry.IsDirectory || !seen.Add(entry.InodeNumber)) continue;
      try {
        foreach (var (offset, length, _) in this.EnumerateDataExtents(entry))
          result.Add(new(offset, length, DefragBlockKind.Used, entry.Name));
      } catch (Exception e) when (e is InvalidDataException or NotSupportedException) {
        // Its blocks stay without an owner.
      }
    }
    var files = result.Select(r => (Start: r.Offset / this.BlockSize, End: (r.Offset + r.Length + this.BlockSize - 1) / this.BlockSize)).ToList();
    files.Sort();

    var next = 0;
    var run = -1L;
    foreach (var (first, words, _) in this._volume.ReadBlockMap()) {
      var end = Math.Min(first + JfsVolume.BlocksPerMapPage, this._volume.Blocks);
      for (var block = first; block < end; ++block) {
        while (next < files.Count && files[next].End <= block) ++next;
        var at = (int)(block - first);
        var isStructure = (words[at / 32] & 0x80000000u >> at % 32) != 0 && (next == files.Count || block < files[next].Start);
        if (isStructure == run >= 0) continue;
        if (!isStructure) result.Add(new(run * this.BlockSize, (block - run) * this.BlockSize, DefragBlockKind.MetadataReserved));
        run = isStructure ? block : -1;
      }
    }
    var volumeEnd = this._volume.Blocks * this.BlockSize;
    if (run >= 0) result.Add(new(run * this.BlockSize, volumeEnd - run * this.BlockSize, DefragBlockKind.MetadataReserved));
    if (this.Length > volumeEnd)
      result.Add(new(volumeEnd, this.Length - volumeEnd, DefragBlockKind.MetadataReserved, "fsck workspace and log"));
    return result;
  }
}
