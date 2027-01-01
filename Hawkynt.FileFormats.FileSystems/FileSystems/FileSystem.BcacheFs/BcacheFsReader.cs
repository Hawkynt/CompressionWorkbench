#pragma warning disable CS1591
using System.Buffers.Binary;
using System.Text;
using Compression.Registry;
using static FileSystem.BcacheFs.BcacheFsFormat;

namespace FileSystem.BcacheFs;

/// <summary>
/// Reads the files a bcachefs volume holds.
/// </summary>
/// <remarks>
/// <para>There is no directory to walk and no inode table to index. Names come
/// from the dirents tree, each key of which sits at a position made of its
/// directory's inode and a hash of the name; sizes and modes come from the inodes
/// tree; and the bytes come from the extents tree, whose keys are positioned by
/// the inode and the sector one past the end of what they cover. A path is rebuilt
/// by joining the three.</para>
///
/// <para>The keys are taken from the recovered view of the volume — every bset of
/// every node, packed or not, with the journal replayed over them — because that is
/// what a volume someone else wrote looks like: <c>bcachefs format</c> and the
/// kernel append bsets as they go and pack every key against the node's format,
/// where this package writes one unpacked bset per node.</para>
/// </remarks>
public sealed class BcacheFsReader : IDisposable {

  private readonly Stream _stream;
  private readonly IReadOnlyDictionary<byte, Stream> _devices = new Dictionary<byte, Stream>();
  private readonly bool _leaveOpen;
  private readonly List<Entry> _entries = [];
  private readonly BcacheFsCrypt? _crypt;

  /// <summary>True when the volume is encrypted (and was unlocked, when <see cref="Valid"/>).</summary>
  public bool Encrypted { get; }

  /// <summary>True when the volume's key is wrapped by a passphrase that was not given or did not fit.</summary>
  public bool NeedsPassphrase { get; }

  /// <summary>True when the volume's superblock and b-trees read as they should.</summary>
  public bool Valid { get; }

  /// <summary>
  /// True when the volume could be entered: what it holds is listed, as far as it could be read.
  /// It may still be damaged (<see cref="Valid"/> is false then, and <see cref="Status"/> says why).
  /// </summary>
  public bool Entered { get; }

  /// <summary>Why the volume did not read, when it did not.</summary>
  public string Status { get; } = "";

  /// <summary>Subvolumes and snapshots reached, the volume's own root among them.</summary>
  public int Subvolumes { get; private set; }

  /// <summary>
  /// Every file, symbolic link and special file the volume holds, by full path. A subvolume or a
  /// snapshot is a directory where it was made, as it is through the kernel.
  /// </summary>
  public IReadOnlyList<Entry> Entries => this._entries;

  /// <summary>The volume's length in bytes.</summary>
  public long Length => this._stream.Length;

  /// <summary>The label the superblock carries.</summary>
  public string Label { get; } = "";

  /// <summary>Directories the volume holds, by full path.</summary>
  public IReadOnlyList<string> Directories => this._directories;

  /// <summary>Times, owner and mode of every directory whose inode was read, by full path.</summary>
  public IReadOnlyDictionary<string, ArchiveEntryMetadata> DirectoryMetadata => this._directoryMetadata;

  private readonly List<string> _directories = [];
  private readonly Dictionary<string, ArchiveEntryMetadata> _directoryMetadata = new(StringComparer.Ordinal);
  private readonly BcacheFsCoreVolume? _core;

  /// <summary>
  /// Extended attributes, by the full path of the file, link or directory that
  /// carries them (the empty path is the root), each by its full name such as
  /// <c>user.comment</c>. Nodes without any are absent.
  /// </summary>
  public IReadOnlyDictionary<string, IReadOnlyDictionary<string, byte[]>> ExtendedAttributes => this._xattrs;

  private readonly Dictionary<string, IReadOnlyDictionary<string, byte[]>> _xattrs = new(StringComparer.Ordinal);

  /// <summary>One run of sectors belonging to a file.</summary>
  /// <param name="FirstSector">Where its live data starts on the device.</param>
  /// <param name="Sectors">How long it is.</param>
  /// <param name="FileOffset">Which byte of the file it begins at.</param>
  public readonly record struct Extent(long FirstSector, int Sectors, long FileOffset) {

    /// <summary>The member device the bytes are read from: the first one holding a copy.</summary>
    public byte Device { get; init; }

    /// <summary>
    /// How the bytes are stored when they are not plain sectors: checksummed,
    /// compressed, or inline in the key. Null for plain unchecksummed sectors.
    /// </summary>
    internal BcacheFsStoredExtent? Stored { get; init; }

    /// <summary>The extent key's value as stored (checksum entry and pointer); null for inline data.</summary>
    internal byte[]? RawValue { get; init; }

    /// <summary>The extent key's version (part of an encrypted region's nonce).</summary>
    internal BcacheFsKeyVersion Version { get; init; }

    /// <summary>
    /// Sectors the extent occupies on the device: the compressed region for a
    /// compressed extent, nothing for inline data, otherwise its live length.
    /// </summary>
    internal int DeviceSectors => this.Stored is { } stored && (stored.Inline != null || stored.Compressed)
      ? stored.PhysicalSectors
      : this.Sectors;
  }

  /// <summary>One file: its path, its length, where its bytes are, and its times, owner and mode.</summary>
  public sealed record Entry(string Name, long Size, ulong Inode, IReadOnlyList<Extent> Extents,
      ArchiveEntryMetadata Metadata) {

    /// <summary>Where the file's first byte is, or zero when it holds none.</summary>
    public long FirstSector => this.Extents.Count == 0 ? 0 : this.Extents[0].FirstSector;

    /// <summary>Where a symbolic link points, or null for a regular file.</summary>
    public string? LinkTarget { get; init; }

    /// <summary>A pipe, a socket or a device: it has a name and no bytes.</summary>
    public bool IsSpecial { get; init; }

    /// <summary>Why the file's bytes cannot be read here, or null when they can.</summary>
    public string? Unreadable { get; init; }

    /// <summary>True when the bytes are <see cref="Unreadable"/> because the volume is damaged, not because something is missing here.</summary>
    public bool Damaged { get; init; }
  }

  /// <summary>
  /// Initializes a new instance of <see cref="BcacheFsReader"/>.
  /// </summary>
  public BcacheFsReader(Stream stream, bool leaveOpen = true) : this(stream, null, leaveOpen) { }

  /// <summary>
  /// Initializes a new instance of <see cref="BcacheFsReader"/> for a volume that may be
  /// encrypted: <paramref name="passphrase"/> unwraps its key when the key is wrapped (a volume
  /// formatted without a passphrase needs none).
  /// </summary>
  public BcacheFsReader(Stream stream, string? passphrase, bool leaveOpen = true)
    : this([stream], passphrase, leaveOpen) { }

  /// <summary>
  /// Opens a volume spread over several member <paramref name="devices" />, in any order: each
  /// says which member it is. A file's bytes are read from the first member holding a copy that
  /// was supplied.
  /// </summary>
  public BcacheFsReader(IReadOnlyList<Stream> devices, bool leaveOpen = true)
    : this(devices, null, leaveOpen) { }

  private BcacheFsReader(IReadOnlyList<Stream> devices, string? passphrase, bool leaveOpen) {
    ArgumentNullException.ThrowIfNull(devices);
    if (devices.Count == 0) throw new ArgumentException("At least one bcachefs member device is required.", nameof(devices));
    this._stream = devices[0];
    this._leaveOpen = leaveOpen;
    foreach (var device in devices)
      if (device.CanSeek) device.Position = 0;

    BcacheFsCoreVolume core;
    try {
      core = BcacheFsCoreVolume.Open(devices, passphrase);
    } catch (UnauthorizedAccessException e) {
      this.NeedsPassphrase = true;
      this.Status = e.Message;
      return;
    } catch (Exception e) when (e is InvalidDataException or EndOfStreamException or ArgumentException or NotSupportedException) {
      this.Status = "bcachefs: " + e.Message;
      return;
    }
    this._devices = core.Devices;
    if (core.Devices.TryGetValue(0, out var first)) this._stream = first;

    this._crypt = core.Crypt;
    this.Encrypted = core.Crypt != null;
    this.Label = core.Superblock.Label;
    if (!core.Recoverable) {
      this.Status = "bcachefs: " + string.Join("; ", core.Diagnostics.DefaultIfEmpty("the volume could not be recovered."));
      return;
    }

    this._core = core;
    var problems = DeviceProblems(core);
    this.Build(core, problems);
    this.Entered = true;
    this.Valid = problems.Count == 0;
    this.Status = string.Join("; ", problems);
  }

  /// <summary>The recovered volume behind the entries; null when it could not be opened.</summary>
  internal BcacheFsCoreVolume? Core => this._core;

  /// <summary>What is wrong with the members themselves: a superblock copy that does not verify, an image that ends too early.</summary>
  private static List<string> DeviceProblems(BcacheFsCoreVolume core) {
    var problems = new List<string>();
    foreach (var (index, device) in core.Devices) {
      problems.AddRange(core.DeviceSuperblocks[index].Diagnostics);
      if (index >= core.Members.Count) {
        problems.Add($"member {index} is not in the superblock's table");
        continue;
      }
      var member = core.Members[index];
      var end = (UInt128)member.BucketCount * member.BucketSizeSectors * SectorSize;
      if (end > (ulong)device.Length) problems.Add($"member {index} is {end} bytes long and the image holds {device.Length}");
    }
    return problems;
  }

  /// <summary>
  /// Reads the trees a listing does not need (allocation, back references, accounting), and returns
  /// what is wrong with them.
  /// </summary>
  public IReadOnlyList<string> CheckOtherTrees() {
    if (this._core is not { } core) return [];
    var problems = new List<string>();
    foreach (var id in core.EffectiveRoots.Keys.Order())
      if (!ListingTrees.Contains((BcacheFsBtreeId)id) && BcacheFsBtreeReader.ReadTree(core, (BcacheFsBtreeId)id) is { Complete: false } tree)
        problems.AddRange(tree.Diagnostics);
    return problems;
  }

  private static readonly BcacheFsBtreeId[] ListingTrees = [
    BcacheFsBtreeId.Subvolumes, BcacheFsBtreeId.Snapshots, BcacheFsBtreeId.Dirents, BcacheFsBtreeId.Inodes,
    BcacheFsBtreeId.Xattrs, BcacheFsBtreeId.Extents, BcacheFsBtreeId.Reflink,
  ];

  /// <summary>One directory to walk: where it is, and through which subvolume it is seen.</summary>
  private readonly record struct Step(uint Subvolume, BcacheFsSnapshotView View, ulong Inode, string Path);

  private void Build(BcacheFsCoreVolume core, List<string> problems) {
    var trees = new Dictionary<BcacheFsBtreeId, BcacheFsBtreeReadResult>();
    foreach (var id in ListingTrees) {
      if (core.Root(id) == null) continue;
      var tree = trees[id] = BcacheFsBtreeReader.ReadTree(core, id);
      if (!tree.Complete) problems.AddRange(tree.Diagnostics);
    }
    IReadOnlyList<BcacheFsRawKey> Keys(BcacheFsBtreeId id) => trees.TryGetValue(id, out var tree) ? tree.MaterializedLeafSlots : [];
    bool Lost(BcacheFsBtreeId id, Bpos min, Bpos max) => trees.TryGetValue(id, out var tree) && tree.Gaps.Any(g => g.Meets(min, max));
    static Bpos First(ulong inode, ulong offset = 0) => new(inode, offset, 0);
    static Bpos Last(ulong inode, ulong offset = ulong.MaxValue) => new(inode, offset, uint.MaxValue);

    var subvolumes = Keys(BcacheFsBtreeId.Subvolumes).Where(static k => k.RawType == KeySubvolume && k.Value.Length >= 16)
      .ToDictionary(static k => k.Position.Offset);
    var parents = BcacheFsSnapshotView.Parents(Keys(BcacheFsBtreeId.Snapshots));
    // Without the whole of both, nobody can tell which version of a file is the one to show.
    var versionsKnown = !Lost(BcacheFsBtreeId.Subvolumes, Bpos.Min, Bpos.Max) && !Lost(BcacheFsBtreeId.Snapshots, Bpos.Min, Bpos.Max);

    var dirents = Keys(BcacheFsBtreeId.Dirents).ToLookup(static k => k.Position.Inode);
    var inodes = Keys(BcacheFsBtreeId.Inodes).ToLookup(static k => k.Position.Offset);
    var xattrs = Keys(BcacheFsBtreeId.Xattrs).ToLookup(static k => k.Position.Inode);
    var extents = Keys(BcacheFsBtreeId.Extents).ToLookup(static k => k.Position.Inode);
    // Indirect extents a reflink_p reaches into, in key order (each names the sector one past its end).
    var indirect = Keys(BcacheFsBtreeId.Reflink).Where(static k => !BcacheFsSnapshotView.IsWhiteout(k.RawType)).ToList();

    // A time is a signed count of the superblock's units from its base.
    var raw = core.Superblock.RawBytes;
    var timeBase = (Int128)BinaryPrimitives.ReadUInt64LittleEndian(raw.AsSpan(128))
      | ((Int128)BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(136)) << 64);
    var precision = Math.Max(1u, BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(140)));

    var pending = new Queue<Step>();
    var seen = new HashSet<(uint, ulong)>();
    var entered = new HashSet<uint>();

    bool Enter(uint subvolume, string path) {
      if (!subvolumes.TryGetValue(subvolume, out var key)) return false;
      var view = new BcacheFsSnapshotView(BinaryPrimitives.ReadUInt32LittleEndian(key.Value.AsSpan(4)), parents);
      var root = BinaryPrimitives.ReadUInt64LittleEndian(key.Value.AsSpan(8));
      if (!seen.Add((subvolume, root))) return true;
      entered.Add(subvolume);
      Attach(path, view, root);
      pending.Enqueue(new(subvolume, view, root, path));
      if (path.Length != 0) AddDirectory(path, view, root);
      return true;
    }

    void AddDirectory(string path, BcacheFsSnapshotView view, ulong inode) {
      this._directories.Add(path);
      if (InodeOf(view, inode) is { RawType: KeyInodeV3, Value.Length: >= 48 } key)
        this._directoryMetadata[path] = ReadMetadata(key.Value, timeBase, precision);
      else if (!Lost(BcacheFsBtreeId.Inodes, First(0, inode), Last(0, inode)))
        problems.Add($"'{path}' names inode {inode}, which is not there");
    }

    BcacheFsRawKey? InodeOf(BcacheFsSnapshotView view, ulong inode) => view.Select(inodes[inode]).FirstOrDefault();

    void Attach(string path, BcacheFsSnapshotView view, ulong inode) {
      Dictionary<string, byte[]>? map = null;
      foreach (var key in view.Select(xattrs[inode])) {
        if (key.RawType != KeyXattr) continue;
        if (!BcacheFsXattrCodec.TryParse(key.Value, out var type, out var name, out var data)) {
          problems.Add($"inode {inode}: malformed xattr at offset {key.Position.Offset}");
          continue;
        }
        if (BcacheFsXattrCodec.FullName(type, name) is { } fullName) (map ??= new(StringComparer.Ordinal))[fullName] = data;
      }
      if (map != null) this._xattrs[path] = map;
    }

    if (!Enter(RootSubvolume, string.Empty) && !Lost(BcacheFsBtreeId.Subvolumes, First(0, RootSubvolume), Last(0, RootSubvolume)))
      problems.Add("the root subvolume is missing");

    while (pending.TryDequeue(out var at)) {
      foreach (var dirent in at.View.Select(dirents[at.Inode])) {
        if (dirent.RawType != KeyDirent || dirent.Value.Length < 10) continue;
        var type = (byte)(dirent.Value[8] & 0x1F);
        var target = BinaryPrimitives.ReadUInt64LittleEndian(dirent.Value);
        var name = ReadDirentName(dirent.Value);
        if (name.Length == 0) {
          problems.Add($"directory inode {at.Inode} has an entry whose name does not fit into it");
          continue;
        }

        var full = at.Path.Length == 0 ? name : at.Path + "/" + name;
        if (type == DtSubvolume) {
          // The entry names the subvolume and the one it was made in: a snapshot of the directory
          // around it holds the entry too, and does not show it.
          if ((uint)(target >> 32) != at.Subvolume) continue;
          if (!Enter((uint)target, full)) problems.Add($"'{full}' names subvolume {(uint)target}, which is not there");
          continue;
        }

        if (type == DtDir) {
          if (!seen.Add((at.Subvolume, target))) {
            problems.Add($"'{full}' is a directory that is already somewhere else");
            continue;
          }
          AddDirectory(full, at.View, target);
          Attach(full, at.View, target);
          pending.Enqueue(at with { Inode = target, Path = full });
          continue;
        }

        Attach(full, at.View, target);
        this._entries.Add(ReadEntry(full, type, target, at.View));
      }
    }
    this.Subvolumes = entered.Count;

    Entry ReadEntry(string path, byte type, ulong target, BcacheFsSnapshotView view) {
      if (InodeOf(view, target) is not { } inode)
        return new Entry(path, 0, target, [], new ArchiveEntryMetadata()) { Unreadable = $"its inode {target} is not there", Damaged = true };
      if (inode.RawType != KeyInodeV3 || inode.Value.Length < 48)
        return new Entry(path, 0, target, [], new ArchiveEntryMetadata()) {
          Unreadable = $"its inode has key type {inode.RawType}, which is not read here", Damaged = inode.RawType == KeyInodeV3,
        };

      var metadata = ReadMetadata(inode.Value, timeBase, precision);
      if (type is not (DtReg or DtLnk)) return new Entry(path, 0, target, [], metadata) { IsSpecial = true };

      var runs = new List<Extent>();
      ReadProblem? problem = !versionsKnown || Lost(BcacheFsBtreeId.Inodes, First(0, target), Last(0, target))
          ? new("nobody can tell which version of it is the newest", true)
        : Lost(BcacheFsBtreeId.Extents, First(target), Last(target)) ? new("the place of some of its data is lost", true)
        : null;
      foreach (var piece in view.SelectExtents([.. extents[target]]))
        problem ??= Locate(core, piece, indirect, runs);
      runs.Sort(static (a, b) => a.FileOffset.CompareTo(b.FileOffset));

      var size = (long)BinaryPrimitives.ReadUInt64LittleEndian(inode.Value.AsSpan(32));
      if (size < 0) problem ??= new($"its length {(ulong)size} is impossible", true);
      var entry = new Entry(path, size, target, runs, metadata) { Unreadable = problem?.Why, Damaged = problem?.Damaged == true };
      if (type != DtLnk || problem != null) return entry;
      try {
        if (size > MaxLinkBytes) throw new InvalidDataException($"its target is {size} bytes long");
        var bytes = this.Read(entry);
        var end = Array.IndexOf(bytes, (byte)0);
        return entry with { LinkTarget = Encoding.UTF8.GetString(bytes, 0, end < 0 ? bytes.Length : end) };
      } catch (InvalidDataException e) {
        return entry with { Unreadable = e.Message, Damaged = true };
      }
    }

    this._entries.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
    this._directories.Sort(StringComparer.Ordinal);
  }

  /// <summary>PATH_MAX of Linux, and the zero byte behind the target.</summary>
  private const int MaxLinkBytes = 4097;

  /// <summary>A dirent of a subvolume or snapshot: its target is the subvolume and the one it lies in, 32 bits each.</summary>
  private const byte DtSubvolume = 16;

  /// <summary>Why a file's bytes cannot be given, and whether that is because the volume is damaged.</summary>
  private readonly record struct ReadProblem(string Why, bool Damaged);

  /// <summary>Adds the runs one visible piece of an extent key stands for, or says why there are none.</summary>
  private static ReadProblem? Locate(BcacheFsCoreVolume core, BcacheFsSnapshotView.Piece piece, List<BcacheFsRawKey> indirect, List<Extent> runs) {
    var (key, from, to) = piece;
    var cut = (uint)(from - ((long)key.Position.Offset - key.Size));
    switch (key.RawType) {
      // Space promised and never written: it reads as zeroes, like a hole.
      case KeyReservation: return null;
      case (byte)BcacheFsKeyType.Error: return new("a part of it was given up as lost", true);
      case KeyReflinkP: return LocateReflink(core, piece, cut, indirect, runs);
      default: return LocateData(core, key, key.RawType, key.Value, cut, from, to, runs);
    }
  }

  private static ReadProblem? LocateData(BcacheFsCoreVolume core, BcacheFsRawKey key, byte type, byte[] value, uint cut, long from, long to,
      List<Extent> runs) {
    var (sectors, at) = (checked((int)(to - from)), from * SectorSize);
    switch (type) {
      case KeyInlineData or KeyIndirectInlineData:
        runs.Add(new Extent(0, sectors, at) { Stored = new BcacheFsStoredExtent(0, null, Behind(value, cut)) });
        return null;
      case (byte)BcacheFsKeyType.InlineDataV2 or (byte)BcacheFsKeyType.IndirectInlineDataV2: {
        // Checksum type, flags, two bytes of nothing, the sectors cut off at the front, the checksum.
        if (value.Length < 24) return new("inline data is shorter than its checksum", true);
        if (!BcacheFsChecksumCodec.TryCompute((BcacheFsChecksumType)value[0], value.AsSpan(24), out var computed))
          return new($"inline data has checksum type {value[0]}, which is not known here", false);
        if ((value[1] & 1) != 0 || computed != BcacheFsChecksum.Read(value.AsSpan(8))) return new("inline data does not match its checksum", true);
        var hidden = BinaryPrimitives.ReadUInt32LittleEndian(value.AsSpan(4));
        runs.Add(new Extent(0, sectors, at) { Stored = new BcacheFsStoredExtent(0, null, Behind(value[24..], (long)hidden + cut)) });
        return null;
      }
      case KeyExtent or KeyReflinkV: {
        if (!TryLocate(core, value, key.Version, out var sector, out var device, out var stored, out var unwritten, out var problem)) return problem;
        if (unwritten) return null;
        if (cut != 0 && stored is { Crc: { } crc }) stored = stored with { Crc = crc with { Offset = crc.Offset + cut } };
        runs.Add(new Extent(stored?.Compressed == true ? sector : sector + cut, sectors, at) {
          Stored = stored, Device = device, Version = key.Version,
          RawValue = type == KeyExtent && sectors == key.Size ? value : null,
        });
        return null;
      }
      default: return new($"extent key type {type} is not read here", false);
    }

    static byte[] Behind(byte[] data, long sectors) => data[(int)Math.Min(data.Length, sectors * SectorSize)..];
  }

  /// <summary>
  /// Resolves a <c>reflink_p</c> into the indirect extents it reaches. Its value starts with
  /// <c>idx</c> (56 bits, flags above them): the file stretch <c>[end - size, end)</c> reads the
  /// reflink tree's <c>[idx, idx + size)</c> (the pads after it widen only what the key holds a
  /// reference to). Each overlapping indirect extent — a 64-bit refcount, then an extent's entries
  /// or the inline bytes — contributes the part that overlaps. A stretch no indirect extent covers
  /// cannot be read: the kernel reports it as a missing indirect extent, and so does this reader.
  /// </summary>
  private static ReadProblem? LocateReflink(BcacheFsCoreVolume core, BcacheFsSnapshotView.Piece piece, uint cut, List<BcacheFsRawKey> indirect,
      List<Extent> runs) {
    var value = piece.Key.Value;
    if (value.Length < 8) return new("reflink_p key is too short", true);
    var word = BinaryPrimitives.ReadUInt64LittleEndian(value);
    if ((word & (1UL << 56)) != 0) return new("the shared data it names was found missing", true);

    var first = (long)(word & ((1UL << 56) - 1)) + cut;
    var (covered, end) = (first, first + (piece.To - piece.From));
    var (low, high) = (0, indirect.Count);
    while (low < high) {
      var middle = (low + high) / 2;
      if ((long)indirect[middle].Position.Offset > covered) high = middle;
      else low = middle + 1;
    }
    for (; low < indirect.Count && covered < end; ++low) {
      var target = indirect[low];
      var start = (long)target.Position.Offset - target.Size;
      if (start > covered) break;
      if (target.Value.Length < 8) return new("an indirect extent is too short", true);
      var until = Math.Min(end, (long)target.Position.Offset);
      var at = piece.From + (covered - first);
      if (LocateData(core, target, target.RawType, target.Value[8..], (uint)(covered - start), at, at + (until - covered), runs) is { } problem) return problem;
      covered = until;
    }
    return covered < end ? new($"reflink_p names indirect extent sectors {covered}..{end} that the reflink tree does not hold", true) : null;
  }

  /// <summary>
  /// Where an extent's data is and how it is stored. An uncompressed extent's live
  /// data starts at its pointer, advanced by the checksummed region's offset when
  /// the extent is the live part of a larger one; a compressed one starts at the
  /// region it decodes from. A checksummed or compressed extent also yields how to
  /// verify and decode it.
  /// </summary>
  private static bool TryLocate(BcacheFsCoreVolume core, byte[] value, BcacheFsKeyVersion version, out long sector, out byte device,
      out BcacheFsStoredExtent? stored, out bool unwritten, out ReadProblem problem) {
    sector = -1;
    device = 0;
    stored = null;
    unwritten = false;
    var missing = -1;
    BcacheFsExtentCrc? current = null;
    if (!BcacheFsExtentCodec.TryParseEntries(value, core.Superblock, out var entries, out var reason)) {
      problem = new(reason, true);
      return false;
    }
    if (entries.Any(static e => e.KnownType == BcacheFsExtentEntryType.Flags && (BinaryPrimitives.ReadUInt64LittleEndian(e.RawBytes) & (1UL << 7)) != 0)) {
      problem = new("a part of it was found damaged before and is marked so", true);
      return false;
    }

    uint offset = 0;
    foreach (var entry in entries) {
      switch (entry.KnownType) {
        case BcacheFsExtentEntryType.Crc32 or BcacheFsExtentEntryType.Crc64 or BcacheFsExtentEntryType.Crc128:
          if (!BcacheFsExtentCodec.TryReadExtentCrc(entry, out var crc, out reason)
              || !BcacheFsExtentData.CanDecode(crc!, core.Crypt != null, out reason)) {
            problem = new(reason, false);
            return false;
          }
          current = crc;
          offset = crc!.Offset;
          break;
        case BcacheFsExtentEntryType.Pointer: {
          var word = BinaryPrimitives.ReadUInt64LittleEndian(entry.RawBytes);
          if ((word & (1UL << 1)) != 0) break;                                // a cached copy is not the data
          // A copy on a member that was not supplied cannot be read; another copy may be.
          var member = (byte)((word >> 48) & 0xFF);
          if (!core.Devices.ContainsKey(member)) {
            missing = member;
            break;
          }
          device = member;
          unwritten = (word & (1UL << 3)) != 0;                               // allocated and never written: zeroes
          var region = PointerSector(word);
          if (current is { } encoded && (encoded.Compressed || encoded.ChecksumType != BcacheFsChecksumType.None))
            stored = new BcacheFsStoredExtent(region, encoded, null) { Version = version };
          sector = current?.Compressed == true ? region : region + offset;
          problem = default;
          return true;
        }
      }
    }

    problem = missing >= 0
      ? new($"its data is on member device {missing}, which was not supplied", false)
      : new("extent carries no dirty pointer", true);
    return false;
  }

  /// <summary>The times, owner, group and permission bits an <c>inode_v3</c> carries.</summary>
  private static ArchiveEntryMetadata ReadMetadata(byte[] value, Int128 timeBase, uint precision) {
    var flags = BinaryPrimitives.ReadUInt64LittleEndian(value.AsSpan(16));
    var fields = (int)((flags >> 24) & 0x7F);
    var cursor = (int)((flags >> 31) & 0x1F) * 8;
    var mode = (ushort)((flags >> 36) & 0xFFFF);
    ulong access = 0, change = 0, write = 0, creation = 0, uid = 0, gid = 0;

    for (var index = 0; index < fields && index < 6; ++index) {
      if (cursor >= value.Length) break;
      var consumed = ReadVarint(value.AsSpan(cursor), out var item);
      if (consumed <= 0 || cursor + consumed > value.Length) break;
      cursor += consumed;
      if (index < 4) {
        // The time fields are 96 bits: the low 64, then the high 32.
        if (cursor >= value.Length) break;
        var highBytes = ReadVarint(value.AsSpan(cursor), out var high);
        if (highBytes <= 0 || cursor + highBytes > value.Length) break;
        cursor += highBytes;
        if (high != 0) continue;
      }

      switch (index) {
        case 0: access = item; break;
        case 1: change = item; break;
        case 2: write = item; break;
        case 3: creation = item; break;
        case 4: uid = item; break;
        case 5: gid = item; break;
      }
    }

    return new ArchiveEntryMetadata(
      CreationTimeUtc: ToDateTime(creation, timeBase, precision),
      LastAccessTimeUtc: ToDateTime(access, timeBase, precision),
      LastWriteTimeUtc: ToDateTime(write, timeBase, precision),
      UnixUserId: (uint)Math.Min(uid, uint.MaxValue),
      UnixGroupId: (uint)Math.Min(gid, uint.MaxValue),
      UnixMode: (ushort)(mode & 0x1FF),
      StatusChangeTimeUtc: ToDateTime(change, timeBase, precision));
  }

  /// <summary>
  /// A stored time as an instant, or null outside what <see cref="DateTimeOffset" /> holds.
  /// </summary>
  /// <remarks>
  /// 128-bit arithmetic: years 1 and 9999 are both outside what a signed 64-bit
  /// count of nanoseconds holds, although their stored 100 ns units fit easily.
  /// </remarks>
  private static DateTimeOffset? ToDateTime(ulong rawTime, Int128 timeBase, uint precision) {
    var nanoseconds = (Int128)unchecked((long)rawTime) * precision + timeBase;
    var ticks = nanoseconds / 100;
    var minTicks = (Int128)(DateTimeOffset.MinValue.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks);
    var maxTicks = (Int128)(DateTimeOffset.MaxValue.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks);
    return ticks < minTicks || ticks > maxTicks ? null : DateTimeOffset.UnixEpoch.AddTicks((long)ticks);
  }

  /// <summary>
  /// The name a dirent gives its target. In a directory that ignores case (bit 7 of the type byte)
  /// two lengths come first, then the name as it was written, then the folded one it is found by.
  /// </summary>
  private static string ReadDirentName(ReadOnlySpan<byte> value) {
    if ((value[8] & 0x80) != 0) {
      if (value.Length < 15) return string.Empty;
      var length = BinaryPrimitives.ReadUInt16LittleEndian(value[11..]);
      return 15 + length > value.Length ? string.Empty : Encoding.UTF8.GetString(value.Slice(15, length));
    }
    // The name runs to the end of the value, less whatever zero padding rounded it
    // out to a whole number of words.
    return Encoding.UTF8.GetString(value[9..].TrimEnd((byte)0));
  }

  /// <summary>Writes one file's bytes to <paramref name="output" />.</summary>
  /// <remarks>
  /// A stretch of the file no extent covers is a hole and reads as zeroes, as it
  /// does through the kernel.
  /// </remarks>
  public void ExtractTo(Entry entry, Stream output) {
    ArgumentNullException.ThrowIfNull(entry);
    ArgumentNullException.ThrowIfNull(output);
    if (entry.Unreadable != null) {
      var why = $"bcachefs: '{entry.Name}': {entry.Unreadable}.";
      throw entry.Damaged ? new InvalidDataException(why) : new NotSupportedException(why);
    }

    try {
      this.CopyTo(entry, output);
    } catch (EndOfStreamException e) {
      throw new InvalidDataException($"bcachefs: '{entry.Name}': its data lies behind the end of the image.", e);
    }
  }

  private void CopyTo(Entry entry, Stream output) {
    var buffer = new byte[BucketBytes];
    var written = 0L;

    void Zeroes(long upTo) {
      Array.Clear(buffer);
      while (written < upTo) {
        var chunk = (int)Math.Min(buffer.Length, upTo - written);
        output.Write(buffer, 0, chunk);
        written += chunk;
      }
    }

    foreach (var extent in entry.Extents) {
      if (written >= entry.Size) break;
      if (extent.FileOffset > written) Zeroes(Math.Min(extent.FileOffset, entry.Size));

      var skip = written - extent.FileOffset;
      var want = Math.Min((long)extent.Sectors * SectorSize - skip, entry.Size - written);
      if (want <= 0) continue;

      if (extent.Stored?.Inline == null && (extent.FirstSector < 0 || extent.FirstSector > long.MaxValue / SectorSize - extent.Sectors))
        throw new InvalidDataException($"bcachefs: '{entry.Name}': its data lies at an impossible place.");

      // Checksummed, compressed or inline: verified and decoded as a whole, then cut.
      var device = this._devices.GetValueOrDefault(extent.Device, this._stream);
      if (extent.Stored is { } stored) {
        var live = BcacheFsExtentData.ReadLive(device, stored, extent.Sectors, this._crypt);
        output.Write(live, (int)skip, (int)want);
        written += want;
        continue;
      }

      device.Position = extent.FirstSector * SectorSize + skip;
      while (want > 0) {
        var chunk = (int)Math.Min(buffer.Length, want);
        device.ReadExactly(buffer, 0, chunk);
        output.Write(buffer, 0, chunk);
        want -= chunk;
        written += chunk;
      }
    }

    Zeroes(entry.Size);
  }

  /// <summary>The whole of one file.</summary>
  public byte[] Read(Entry entry) {
    using var buffer = new MemoryStream();
    this.ExtractTo(entry, buffer);
    return buffer.ToArray();
  }

  /// <summary>
  /// Releases resources held by this instance.
  /// </summary>
  public void Dispose() {
    if (this._leaveOpen) return;
    this._stream.Dispose();
    foreach (var device in this._devices.Values)
      if (!ReferenceEquals(device, this._stream)) device.Dispose();
  }
}
