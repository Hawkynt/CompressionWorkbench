#pragma warning disable CS1591
using System.Text;
using Compression.Core.DiskImage;
using static FileSystem.Btrfs.BtrfsVolume;

namespace FileSystem.Btrfs;

/// <summary>
/// Reads Btrfs filesystem images: the folder tree with its subvolumes and snapshots, and the
/// files in it — inline, regular, preallocated, with holes, and zlib / LZO / zstd compressed
/// (see <see cref="BtrfsCompression" />).
/// </summary>
/// <remarks>
/// <para>A damaged image is still read as far as it goes. What is wrong with the folder tree is in
/// <see cref="Damage" />; a file that cannot be given back whole is refused by
/// <see cref="EnsureReadable" /> and <see cref="Extract" />, never returned short or with bytes
/// that contradict their checksum.</para>
/// <para>One device is read. Volumes over several are readable as far as this one has a copy.</para>
/// </remarks>
public sealed class BtrfsReader : IDisposable {
  private const byte InodeItem = 1;
  private const byte DirIndex = 96;
  private const byte ExtentData = 108;
  private const byte RootItem = 132;
  private const byte RootRef = 156;

  internal const ulong ExtentTreeId = 2;
  internal const ulong FsTreeId = 5;
  private const ulong ChecksumTreeId = 7;
  internal const ulong FirstFreeId = 256;
  private const ulong LastFreeId = unchecked((ulong)-256L);

  private const byte TypeFolder = 2;
  private const uint ModeMask = 0xF000;
  private const uint ModeFile = 0x8000;
  private const uint ModeSymlink = 0xA000;
  private const ulong FlagNoChecksums = 1;

  private const int MaxCompressedExtent = 16 << 20;

  private readonly ImageAccessor _data;
  private readonly BtrfsVolume _volume;
  private readonly List<BtrfsEntry> _entries = [];
  private readonly Dictionary<ulong, Root> _roots = [];

  /// <summary>Which folder of which tree a subvolume is mounted in, by the ids of the two trees.</summary>
  private readonly Dictionary<(ulong Parent, ulong Child), (ulong Folder, string Name)> _mounts = [];

  private string? _damage;
  private int _damageCount;
  private string? _unsupported;

  // Several pieces of a file can come from one compressed extent.
  private long _decodedAt = -1;
  private byte[] _decoded = [];

  /// <summary>
  /// Gets the entries.
  /// </summary>
  public IReadOnlyList<BtrfsEntry> Entries => _entries;

  /// <summary>What is wrong with the volume or its folder tree, or <see langword="null" /> when nothing is.</summary>
  /// <remarks>Files with damaged contents are not named here; see <see cref="EnsureReadable" />.</remarks>
  public string? Damage => _damageCount > 1 ? $"{_damage} (and {_damageCount - 1} more)" : _damage;

  /// <summary>Why a part of the folder tree cannot be read although nothing is damaged, or <see langword="null" />.</summary>
  public string? Unsupported => _volume.Unsupported ?? _unsupported;

  internal BtrfsVolume Volume => _volume;

  /// <summary>The trees of the volume by their ids, those of the subvolumes among them.</summary>
  internal IReadOnlyDictionary<ulong, Root> Roots => _roots;

  internal static bool IsFileTree(ulong id) => id is FsTreeId or (>= FirstFreeId and <= LastFreeId);

  /// <summary>
  /// Diagnostic: whether the volume has a chunk map.
  /// </summary>
  public bool UsedRealChunkTree => _volume.Chunks.Count > 0;

  /// <summary>
  /// Initializes a new instance of <see cref="BtrfsReader"/>.
  /// </summary>
  /// <exception cref="InvalidDataException">There is no Btrfs volume, or its superblock is nonsense.</exception>
  public BtrfsReader(Stream stream, bool leaveOpen = false) {
    ArgumentNullException.ThrowIfNull(stream);
    _ = leaveOpen; // the stream has always been left open
    _data = new ImageAccessor(stream, leaveOpen: true);
    try {
      _volume = new BtrfsVolume(_data, ReportDamage);
    } catch (InvalidDataException ex) {
      throw Damaged(ex.Message);
    }
    if (_volume.Unsupported != null) return;
    ReadRoots();
    ReadTree();
    // What was synced last is in the log only. Everything else is as it was at the commit before.
    if (_volume.HasLog) _unsupported ??= "the volume was not unmounted, and what its log has is not read";
  }

  private void ReportDamage(string what) {
    _damage ??= what;
    ++_damageCount;
  }

  private void ReportProblem(Exception ex) {
    if (ex is NotSupportedException) _unsupported ??= ex.Message;
    else ReportDamage(ex.Message);
  }

  private static InvalidDataException Damaged(string what, Exception? inner = null) => new($"Btrfs: {what}.", inner);

  /// <summary>The text of an error for use inside another.</summary>
  private static string Reason(Exception ex) {
    var text = ex.Message.TrimEnd('.');
    return text.StartsWith("btrfs: ", StringComparison.OrdinalIgnoreCase) ? text["btrfs: ".Length..] : text;
  }

  // ── Trees ───────────────────────────────────────────────────────────────

  private void ReadRoots() {
    foreach (var item in _volume.Items(_volume.RootTree, default, LastKey, ReportProblem)) {
      var data = item.Data;
      switch (item.Key.Type) {
        case RootItem when data.Length < 239:
          ReportDamage($"tree {item.Key.ObjectId} has no usable root");
          break;
        case RootItem: {
          // inode(160) generation root_dirid bytenr byte_limit bytes_used last_snapshot flags refs(4) drop_progress(17) drop_level level.
          // A subvolume that is being deleted has no references left.
          if (IsFileTree(item.Key.ObjectId) && item.Key.ObjectId != FsTreeId && U32(data, 216) == 0) break;
          var name = item.Key.ObjectId switch {
            ExtentTreeId => "the extent tree",
            FsTreeId => "the folder tree",
            ChecksumTreeId => "the checksum tree",
            var id => $"tree {id}",
          };
          _roots[item.Key.ObjectId] = new Root(I64(data, 176), data[238], U64(data, 160), name);
          break;
        }
        case RootRef when data.Length >= 18 && data.Length >= 18 + U16(data, 16):
          // folder(8) sequence(8) length of the name(2) name
          _mounts[(item.Key.ObjectId, item.Key.Offset)] = (U64(data, 0), Encoding.UTF8.GetString(data.Slice(18, U16(data, 16))));
          break;
      }
    }
    if (_roots.TryGetValue(ChecksumTreeId, out var sums)) _volume.ChecksumTree = sums;
  }

  private readonly record struct Name(string Text, ulong Target, bool IsSubvolume, bool IsFolder);

  private readonly record struct Inode(long Size, uint Mode, ulong Flags, DateTime? Modified);

  /// <summary>What a tree says about names and inodes. Its extents are looked up when a file is read.</summary>
  private sealed class FileTree {
    public Dictionary<ulong, Inode> Inodes { get; } = [];
    public Dictionary<ulong, List<Name>> Folders { get; } = [];
  }

  private static Inode ParseInode(ReadOnlySpan<byte> data) {
    // generation transid size nbytes block_group nlink(4) uid(4) gid(4) mode(4) rdev flags
    // sequence reserved(32) atime ctime mtime otime(12 each)
    if (data.Length < 160) throw new InvalidDataException("its inode is damaged");
    var size = I64(data, 16);
    if (size < 0) throw new InvalidDataException("its inode has an impossible size");
    long seconds = I64(data, 136), nanoseconds = U32(data, 144);
    DateTime? modified = seconds == 0 && nanoseconds == 0 || seconds is < -62135596800 or > 253402300799 ? null
      : DateTime.UnixEpoch.AddSeconds(seconds).AddTicks(nanoseconds < 1_000_000_000 ? nanoseconds / 100 : 0);
    return new Inode(size, U32(data, 52), U64(data, 64), modified);
  }

  private FileTree ReadFileTree(Root root) {
    var result = new FileTree();
    foreach (var item in _volume.Items(root, default, LastKey, ReportProblem))
      try {
        var data = item.Data;
        switch (item.Key.Type) {
          case InodeItem:
            result.Inodes[item.Key.ObjectId] = ParseInode(data);
            break;
          case DirIndex: {
            // key of the target(17) transid(8) length of the data(2) and of the name(2) type(1) name
            if (data.Length < 30 || data.Length < 30 + U16(data, 27)) throw new InvalidDataException("it has a damaged name");
            var name = Encoding.UTF8.GetString(data.Slice(30, U16(data, 27)));
            if (name is "" or "." or ".." || name.AsSpan().IndexOfAny('/', '\0') >= 0)
              throw new InvalidDataException("it has a name that no file can have");
            if (!result.Folders.TryGetValue(item.Key.ObjectId, out var names))
              result.Folders[item.Key.ObjectId] = names = [];
            names.Add(new Name(name, U64(data, 0), data[8] == RootItem, data[29] == TypeFolder));
            break;
          }
        }
      } catch (InvalidDataException ex) {
        ReportDamage($"inode {item.Key.ObjectId} of {root.Name}: {ex.Message}");
      }
    return result;
  }

  /// <summary>Lists every folder ahead of what is in it. Not recursive: a volume can nest folders deeper than a stack goes.</summary>
  private void ReadTree() {
    if (!_roots.TryGetValue(FsTreeId, out var top)) {
      // Whatever kept the root tree from being read has been named already.
      if (_damage == null && _unsupported == null) ReportDamage("the folder tree is missing");
      return;
    }

    var seen = new HashSet<(ulong Tree, ulong Folder)> { (FsTreeId, FirstFreeId) };
    var open = new Stack<(string Path, ulong TreeId, FileTree Tree, ulong Folder, List<Name>.Enumerator Names)>();
    Open("", FsTreeId, ReadFileTree(top), FirstFreeId);

    while (open.TryPop(out var folder)) {
      if (!folder.Names.MoveNext()) continue;
      open.Push(folder);

      var name = folder.Names.Current;
      var path = folder.Path.Length == 0 ? name.Text : $"{folder.Path}/{name.Text}";
      var (treeId, tree, target) = (folder.TreeId, folder.Tree, name.Target);
      if (name.IsSubvolume) {
        treeId = name.Target;
        target = FirstFreeId;
        // A snapshot has the names of the subvolumes in its original, but not the subvolumes:
        // they are empty folders there.
        if (!_mounts.TryGetValue((folder.TreeId, treeId), out var mount) || mount != (folder.Folder, name.Text)
            || !_roots.TryGetValue(treeId, out var root)) {
          _entries.Add(new BtrfsEntry { Name = path, IsDirectory = true, Tree = folder.TreeId });
          continue;
        }
        if (!seen.Add((treeId, target))) {
          ReportDamage($"the subvolume '{path}' is also elsewhere");
          continue;
        }
        tree = ReadFileTree(root);
      }

      var isFolder = name.IsSubvolume || name.IsFolder;
      var hasInode = tree.Inodes.TryGetValue(target, out var inode);
      _entries.Add(new BtrfsEntry {
        Name = path,
        Size = !hasInode || isFolder ? 0 : inode.Size,
        IsDirectory = isFolder,
        LastModified = inode.Modified,
        Inode = (long)target,
        Tree = treeId,
      });
      if (!isFolder) continue; // a file without an inode is refused when it is read
      if (!hasInode) ReportDamage($"the folder '{path}' has no inode");
      if (!name.IsSubvolume && !seen.Add((treeId, target))) ReportDamage($"the folder '{path}' is also a folder elsewhere");
      else Open(path, treeId, tree, target);
    }

    void Open(string path, ulong treeId, FileTree tree, ulong folder) {
      if (tree.Folders.TryGetValue(folder, out var names)) open.Push((path, treeId, tree, folder, names.GetEnumerator()));
    }
  }

  /// <summary>Reads the trees that no file needs, such as those of the free space, so that damage in them is found.</summary>
  internal void CheckOtherTrees() {
    foreach (var (id, root) in _roots)
      if (!IsFileTree(id))
        foreach (var _ in _volume.Items(root, default, LastKey, ReportProblem)) { }
  }

  // ── File extraction ──────────────────────────────────────────────────────

  /// <summary>Reads <paramref name="entry" /> and checks it without giving it back.</summary>
  /// <exception cref="InvalidDataException">The entry is damaged.</exception>
  /// <exception cref="NotSupportedException">The entry is sound, but is encoded in an unknown way or not on this device.</exception>
  public void EnsureReadable(BtrfsEntry entry) {
    ArgumentNullException.ThrowIfNull(entry);
    CopyEntry(entry, Stream.Null);
  }

  /// <summary>
  /// Writes <paramref name="entry" />'s bytes to <paramref name="destination" /> without
  /// materialising them, exactly <see cref="BtrfsEntry.Size" /> bytes long. Required for a
  /// file larger than a byte[] can hold.
  /// </summary>
  /// <exception cref="NotSupportedException">The entry is sound, but is encoded in an unknown way or not on this device.</exception>
  /// <exception cref="InvalidDataException">The entry is damaged; a part may have been written.</exception>
  public void ExtractTo(BtrfsEntry entry, Stream destination) {
    ArgumentNullException.ThrowIfNull(entry);
    ArgumentNullException.ThrowIfNull(destination);
    CopyEntry(entry, destination);
  }

  /// <summary>
  /// Decodes the supplied input.
  /// </summary>
  /// <exception cref="NotSupportedException">The entry is sound, but is encoded in an unknown way or not on this device.</exception>
  /// <exception cref="InvalidDataException">The entry is damaged.</exception>
  public byte[] Extract(BtrfsEntry entry) {
    ArgumentNullException.ThrowIfNull(entry);
    if (entry.Size > Array.MaxLength)
      throw new IOException($"Btrfs: '{entry.Name}' is {entry.Size:N0} bytes, past the array limit; use ExtractTo.");
    using var ms = new MemoryStream();
    CopyEntry(entry, ms);
    return ms.ToArray();
  }

  private void CopyEntry(BtrfsEntry entry, Stream destination) {
    if (entry.IsDirectory) return;
    try {
      var id = (ulong)entry.Inode;
      var key = new Key(id, InodeItem, 0);
      var root = _roots[entry.Tree];
      var inode = _volume.Items(root, key, key).Select(i => (Inode?)ParseInode(i.Data)).FirstOrDefault()
        ?? throw new InvalidDataException("its inode is missing");
      if ((inode.Mode & ModeMask) is not (ModeFile or ModeSymlink)) return;

      var at = 0L;
      foreach (var item in _volume.Items(root, new Key(id, ExtentData, 0), new Key(id, ExtentData, ulong.MaxValue))) {
        if (item.Key.Offset >= (ulong)inode.Size) break; // set aside past the end of the file
        var start = (long)item.Key.Offset;
        if (start < at) throw new InvalidDataException("its extents overlap");
        WriteZeros(destination, start - at);
        at = start + CopyExtent(item, inode.Size - start, (inode.Flags & FlagNoChecksums) == 0, destination);
      }
      // A hole at the end (or, with the NO_HOLES feature, any hole) has no extent.
      WriteZeros(destination, inode.Size - at);
    } catch (InvalidDataException ex) {
      throw Damaged($"'{entry.Name}' is damaged: {Reason(ex)}", ex);
    } catch (NotSupportedException ex) {
      throw new NotSupportedException($"Btrfs: '{entry.Name}' cannot be read: {Reason(ex)}.", ex);
    }
  }

  /// <summary>An extent of a file as its item describes it.</summary>
  internal readonly record struct FileExtent(byte Type, byte Compression, long RamBytes, long Logical, long StoredLength, long Offset, long Length) {
    public const byte Inline = 0;
    public const byte Regular = 1;
    public const byte Preallocated = 2;

    /// <summary>Whether it has a place on the disk. An address of 0 is a hole.</summary>
    public bool IsStored => this.Type != Inline && this.Logical != 0;

    public static FileExtent Parse(ReadOnlySpan<byte> data) {
      // generation(8) ram_bytes(8) compression(1) encryption(1) other_encoding(2) type(1), then
      // the contents or disk_bytenr(8) disk_num_bytes(8) offset(8) num_bytes(8)
      if (data.Length < 21) throw new InvalidDataException("it has a damaged extent");
      if (data[17] != 0 || U16(data, 18) != 0)
        throw new NotSupportedException($"extent encoding (encryption {data[17]}, other {U16(data, 18)}) is not supported");
      var (type, ram) = (data[20], I64(data, 8));
      if (type == Inline) return new FileExtent(type, data[16], ram, 0, data.Length - 21, 0, data[16] == 0 ? data.Length - 21 : ram);
      if (type > Preallocated) throw new NotSupportedException($"file extent type {type} is not supported");
      if (data.Length < 53) throw new InvalidDataException("it has a damaged extent");
      var result = new FileExtent(type, data[16], ram, I64(data, 21), I64(data, 29), I64(data, 37), I64(data, 45));
      // An uncompressed extent is as long as what is stored; a compressed one as what comes out of it.
      return result.Length <= 0 || result.IsStored
        && (result.Logical < 0 || result.StoredLength <= 0 || result.Offset < 0
          || result.Offset > (data[16] == 0 ? result.StoredLength : ram) - result.Length)
        ? throw new InvalidDataException("it has a damaged extent")
        : result;
    }
  }

  /// <summary>Writes one extent, but no more than <paramref name="room" /> bytes, and returns how many that were.</summary>
  private long CopyExtent(Item item, long room, bool check, Stream destination) {
    var extent = FileExtent.Parse(item.Data);
    var length = Math.Min(extent.Length, room);
    if (extent.Type == FileExtent.Inline) {
      var stored = item.Data[21..];
      if (extent.Compression != BtrfsCompression.None) stored = Decompress(extent, stored);
      length = Math.Min(stored.Length, room);
      destination.Write(stored[..(int)length]);
      return length;
    }

    // Space that is set aside and was never written reads as zeros, as a hole does. Copying it
    // would hand back somebody else's deleted data.
    if (!extent.IsStored || extent.Type == FileExtent.Preallocated) {
      WriteZeros(destination, length);
      return length;
    }

    if (extent.Compression == BtrfsCompression.None) {
      var buffer = new byte[(int)Math.Min(extent.Length, 1 << 20)];
      for (var done = 0L; done < length;) {
        // Checksums cover whole sectors, also where the file ends inside one.
        var part = buffer.AsSpan(0, (int)Math.Min(buffer.Length, extent.Length - done));
        ReadData(extent.Logical + extent.Offset + done, part, check);
        var used = (int)Math.Min(part.Length, length - done);
        destination.Write(part[..used]);
        done += used;
      }
      return length;
    }

    if (_decodedAt != extent.Logical || _decoded.Length != extent.RamBytes) {
      if (extent.StoredLength > MaxCompressedExtent)
        throw new InvalidDataException($"implausible compressed extent length {extent.StoredLength}");
      var stored = new byte[(int)extent.StoredLength];
      ReadData(extent.Logical, stored, check);
      _decoded = Decompress(extent, stored);
      _decodedAt = extent.Logical;
    }
    destination.Write(_decoded, (int)extent.Offset, (int)length);
    return length;
  }

  private void ReadData(long logical, Span<byte> destination, bool check) {
    try {
      _volume.ReadData(logical, destination, check);
    } catch (InvalidDataException ex) {
      throw new InvalidDataException($"its data at address {logical} {ex.Message}", ex);
    }
  }

  private byte[] Decompress(FileExtent extent, ReadOnlySpan<byte> stored) {
    try {
      return BtrfsCompression.Decompress(extent.Compression, stored, extent.RamBytes, (uint)_volume.SectorSize);
    } catch (Exception ex) when (ex is not (InvalidDataException or NotSupportedException or OutOfMemoryException)) {
      // The decoders are shared and end in several ways on data that is none.
      throw new InvalidDataException("a compressed extent does not decode", ex);
    }
  }

  private static readonly byte[] Zeros = new byte[64 * 1024];

  /// <summary>Writes the zeros a hole reads as. In a new file it stays a hole where the host can do that.</summary>
  private static void WriteZeros(Stream destination, long count) {
    if (count <= 0 || destination == Stream.Null) return;
    if (destination is FileStream file && file.Position == file.Length) {
      file.SetLength(file.Length + count);
      file.Position = file.Length;
      return;
    }

    for (; count > 0; count -= Zeros.Length)
      destination.Write(Zeros, 0, (int)Math.Min(count, Zeros.Length));
  }

  /// <summary>
  /// Releases resources held by this instance.
  /// </summary>
  public void Dispose() => _data.Dispose();
}
