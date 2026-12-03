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

  /// <summary>True when the volume's superblock and b-tree roots read as they should.</summary>
  public bool Valid { get; }

  /// <summary>Why the volume did not read, when it did not.</summary>
  public string Status { get; } = "";

  /// <summary>Every file and symbolic link the volume holds, by full path.</summary>
  public IReadOnlyList<Entry> Entries => this._entries;

  /// <summary>The volume's length in bytes.</summary>
  public long Length => this._stream.Length;

  /// <summary>The label the superblock carries.</summary>
  public string Label { get; } = "";

  /// <summary>Directories the volume holds, by full path.</summary>
  public IReadOnlyList<string> Directories { get; } = [];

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

    /// <summary>
    /// Why the file's bytes cannot be read here — a compressed or encrypted
    /// extent — or null when they can.
    /// </summary>
    public string? Unreadable { get; init; }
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

    var directories = new List<string>();
    var problems = this.Build(core, directories);
    this.Directories = directories;
    this.Valid = problems.Count == 0;
    this.Status = string.Join("; ", problems);
  }

  private List<string> Build(BcacheFsCoreVolume core, List<string> directories) {
    var problems = new List<string>();

    IReadOnlyList<BcacheFsRawKey> Keys(BcacheFsBtreeId id) {
      if (core.Root(id) == null) return [];
      var tree = BcacheFsBtreeReader.ReadTree(core, id);
      if (!tree.Complete) problems.AddRange(tree.Diagnostics);
      return tree.MaterializedLeafSlots;
    }

    // Only the root subvolume's view: a key in another snapshot belongs to another tree of names.
    var snapshot = SnapshotIdMax;
    foreach (var key in Keys(BcacheFsBtreeId.Subvolumes))
      if (key.RawType == KeySubvolume && key.Position.Offset == RootSubvolume && key.Value.Length >= 8)
        snapshot = BinaryPrimitives.ReadUInt32LittleEndian(key.Value.AsSpan(4));

    // Names first: each dirent says which directory it is in and what it points at.
    var children = new Dictionary<ulong, List<(string Name, ulong Target, byte Type)>>();
    foreach (var key in Keys(BcacheFsBtreeId.Dirents)) {
      if (key.RawType != KeyDirent || key.Value.Length < 10 || key.Position.Snapshot != snapshot) continue;

      var type = key.Value[8];
      if (type is not (DtDir or DtReg or DtLnk)) continue;
      var target = BinaryPrimitives.ReadUInt64LittleEndian(key.Value);
      var name = ReadName(key.Value.AsSpan(9));
      if (name.Length == 0) continue;

      if (!children.TryGetValue(key.Position.Inode, out var list))
        children[key.Position.Inode] = list = [];
      list.Add((name, target, type));
    }

    // Then sizes, times, owners and modes, from the inodes tree. A time is a signed
    // count of the superblock's units from its base.
    var raw = core.Superblock.RawBytes;
    var timeBase = (Int128)BinaryPrimitives.ReadUInt64LittleEndian(raw.AsSpan(128))
      | ((Int128)BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(136)) << 64);
    var precision = Math.Max(1u, BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(140)));
    var inodes = new Dictionary<ulong, (long Size, ArchiveEntryMetadata Metadata)>();
    foreach (var key in Keys(BcacheFsBtreeId.Inodes)) {
      if (key.RawType != KeyInodeV3 || key.Value.Length < 48 || key.Position.Snapshot != snapshot) continue;
      inodes[key.Position.Offset] = (
        (long)BinaryPrimitives.ReadUInt64LittleEndian(key.Value.AsSpan(32)),
        ReadMetadata(key.Value, timeBase, precision));
    }

    // Extended attributes, per inode.
    var xattrs = new Dictionary<ulong, Dictionary<string, byte[]>>();
    foreach (var key in Keys(BcacheFsBtreeId.Xattrs)) {
      if (key.RawType != KeyXattr || key.Position.Snapshot != snapshot) continue;
      if (!BcacheFsXattrCodec.TryParse(key.Value, out var type, out var name, out var data)) {
        problems.Add($"inode {key.Position.Inode}: malformed xattr at offset {key.Position.Offset}");
        continue;
      }
      if (BcacheFsXattrCodec.FullName(type, name) is not { } fullName) continue;
      if (!xattrs.TryGetValue(key.Position.Inode, out var map))
        xattrs[key.Position.Inode] = map = new(StringComparer.Ordinal);
      map[fullName] = data;
    }

    void Attach(string path, ulong inode) {
      if (xattrs.TryGetValue(inode, out var map)) this._xattrs[path] = map;
    }
    Attach(string.Empty, RootInode);

    // Then the extents, gathered per inode and ordered by where they land in the file.
    var extents = new Dictionary<ulong, List<Extent>>();
    var unreadable = new Dictionary<ulong, string>();
    // Indirect extents a reflink_p reaches into, in key order (each names the sector one past its end).
    var indirect = Keys(BcacheFsBtreeId.Reflink)
      .Where(static k => k.RawType is KeyReflinkV or KeyIndirectInlineData)
      .OrderBy(static k => k.Position.Offset).ToList();
    foreach (var key in Keys(BcacheFsBtreeId.Extents)) {
      if (key.Position.Snapshot != snapshot) continue;
      // A reflinked stretch: the bytes live in the reflink tree, from idx on.
      if (key.RawType == KeyReflinkP) {
        if (!TryAddReflink(core, key, indirect, AddExtent, out var why)) unreadable.TryAdd(key.Position.Inode, why);
        continue;
      }
      // A stretch of a small file can live in the key itself.
      if (key.RawType == KeyInlineData) {
        AddExtent(key, new Extent(0, (int)key.Size, ((long)key.Position.Offset - key.Size) * SectorSize) {
          Stored = new BcacheFsStoredExtent(0, null, key.Value),
        });
        continue;
      }

      // A reservation is space promised and never written: it reads as zeroes, like a hole.
      if (key.RawType != KeyExtent) {
        if (key.RawType is not (KeyReservation or KeyDeleted or KeyWhiteout))
          unreadable.TryAdd(key.Position.Inode, $"extent key type {key.RawType} is not read here");
        continue;
      }

      if (!TryLocate(core, key, out var sector, out var device, out var stored, out var reason)) {
        unreadable.TryAdd(key.Position.Inode, reason);
        continue;
      }

      // A key names the sector one past its end, so its start is that less its size.
      var start = (long)key.Position.Offset - key.Size;
      AddExtent(key, new Extent(sector, (int)key.Size, start * SectorSize) {
        Stored = stored, Device = device, RawValue = key.Value, Version = key.Version,
      });
    }

    void AddExtent(BcacheFsRawKey key, Extent extent) {
      if (!extents.TryGetValue(key.Position.Inode, out var list))
        extents[key.Position.Inode] = list = [];
      list.Add(extent);
    }

    foreach (var list in extents.Values)
      list.Sort((a, b) => a.FileOffset.CompareTo(b.FileOffset));

    // Finally the paths, walked down from the root directory.
    var pending = new Queue<(ulong Inode, string Path)>();
    pending.Enqueue((RootInode, string.Empty));
    var seen = new HashSet<ulong> { RootInode };

    while (pending.Count > 0) {
      var (inode, path) = pending.Dequeue();
      if (!children.TryGetValue(inode, out var list)) continue;

      foreach (var (name, target, type) in list) {
        var full = path.Length == 0 ? name : path + "/" + name;
        if (type == DtDir) {
          if (!seen.Add(target)) continue;
          directories.Add(full);
          Attach(full, target);
          pending.Enqueue((target, full));
          continue;
        }

        Attach(full, target);
        var info = inodes.GetValueOrDefault(target);
        var runs = extents.TryGetValue(target, out var found) ? found : [];
        var entry = new Entry(full, info.Size, target, runs, info.Metadata ?? new ArchiveEntryMetadata()) {
          Unreadable = unreadable.GetValueOrDefault(target),
        };
        if (type == DtLnk && entry.Unreadable == null) {
          var bytes = this.Read(entry);
          var end = Array.IndexOf(bytes, (byte)0);
          entry = entry with { LinkTarget = Encoding.UTF8.GetString(bytes, 0, end < 0 ? bytes.Length : end) };
        }
        this._entries.Add(entry);
      }
    }

    this._entries.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
    directories.Sort(StringComparer.Ordinal);
    return problems;
  }

  /// <summary>Inline data: the value of the key is the extent's bytes.</summary>
  private const byte KeyInlineData = 17;

  /// <summary>
  /// Resolves a <c>reflink_p</c> into the indirect extents it reaches. Its value starts with
  /// <c>idx</c> (u64): the file stretch <c>[end - size, end)</c> reads the reflink tree's
  /// <c>[idx, idx + size)</c> (the pads after it widen only what the key holds a reference to).
  /// Each overlapping <c>reflink_v</c> or <c>indirect_inline_data</c> — a 64-bit refcount, then an
  /// extent's entries or the inline bytes — contributes the part that overlaps, cut at its front
  /// the way a partly overwritten extent is cut: further into its checksummed region, or further
  /// into its plain sectors. A stretch no indirect extent covers cannot be read: the kernel reports
  /// it as a missing indirect extent, and so does this reader.
  /// </summary>
  private static bool TryAddReflink(BcacheFsCoreVolume core, BcacheFsRawKey key, List<BcacheFsRawKey> indirect,
      Action<BcacheFsRawKey, Extent> add, out string reason) {
    if (key.Value.Length < 8) {
      reason = "reflink_p key is too short";
      return false;
    }
    var idx = BinaryPrimitives.ReadUInt64LittleEndian(key.Value);
    var fileStart = (long)key.Position.Offset - key.Size;
    var wantEnd = idx + (ulong)key.Size;
    var covered = idx;
    foreach (var target in indirect) {
      var targetEnd = target.Position.Offset;
      var targetStart = targetEnd - (ulong)target.Size;
      if (targetEnd <= covered) continue;
      if (targetStart > covered) break;   // a gap: nothing to read there
      var hi = Math.Min(wantEnd, targetEnd);
      var cut = (uint)(covered - targetStart);
      var sectors = (int)(hi - covered);
      var at = (fileStart + (long)(covered - idx)) * SectorSize;
      if (target.Value.Length < 8) {
        reason = "an indirect extent is too short";
        return false;
      }
      var body = target.Value.AsSpan(8).ToArray();
      if (target.RawType == KeyIndirectInlineData) {
        var from = (int)Math.Min(body.Length, (long)cut * SectorSize);
        add(key, new Extent(0, sectors, at) { Stored = new BcacheFsStoredExtent(0, null, body[from..]) });
      } else {
        if (!TryLocate(core, body, target.Version, out var sector, out var device, out var stored, out reason)) return false;
        add(key, stored is { Crc: { } crc }
          ? new Extent(sector, sectors, at) { Stored = stored with { Crc = crc with { Offset = crc.Offset + cut } }, Device = device }
          : new Extent(sector + cut, sectors, at) { Device = device });
      }
      covered = hi;
      if (covered >= wantEnd) break;
    }
    if (covered < wantEnd) {
      reason = $"reflink_p names indirect extent sectors {covered}..{wantEnd} that the reflink tree does not hold";
      return false;
    }
    reason = string.Empty;
    return true;
  }

  /// <summary>
  /// Where an extent's data is and how it is stored. An uncompressed extent's live
  /// data starts at its pointer, advanced by the checksummed region's offset when
  /// the extent is the live part of a larger one; a compressed one starts at the
  /// region it decodes from. A checksummed or compressed extent also yields how to
  /// verify and decode it.
  /// </summary>
  private static bool TryLocate(BcacheFsCoreVolume core, BcacheFsRawKey key, out long sector, out byte device,
      out BcacheFsStoredExtent? stored, out string reason)
    => TryLocate(core, key.Value, key.Version, out sector, out device, out stored, out reason);

  private static bool TryLocate(BcacheFsCoreVolume core, byte[] value, BcacheFsKeyVersion version, out long sector, out byte device,
      out BcacheFsStoredExtent? stored, out string reason) {
    sector = -1;
    device = 0;
    stored = null;
    var missing = -1;
    BcacheFsExtentCrc? current = null;
    if (!BcacheFsExtentCodec.TryParseEntries(value, core.Superblock, out var entries, out reason))
      return false;

    uint offset = 0;
    foreach (var entry in entries) {
      switch (entry.KnownType) {
        case BcacheFsExtentEntryType.Crc32 or BcacheFsExtentEntryType.Crc64 or BcacheFsExtentEntryType.Crc128:
          if (!BcacheFsExtentCodec.TryReadExtentCrc(entry, out var crc, out reason)) return false;
          if (!BcacheFsExtentData.CanDecode(crc!, core.Crypt != null, out reason)) return false;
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
          var region = PointerSector(word);
          if (current is { } encoded && (encoded.Compressed || encoded.ChecksumType != BcacheFsChecksumType.None))
            stored = new BcacheFsStoredExtent(region, encoded, null) { Version = version };
          sector = current?.Compressed == true ? region : region + offset;
          reason = string.Empty;
          return true;
        }
      }
    }

    reason = missing >= 0 ? $"its data is on member device {missing}, which was not supplied" : "extent carries no dirty pointer";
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

  private static string ReadName(ReadOnlySpan<byte> source) {
    // The name runs to the end of the value, less whatever zero padding rounded it
    // out to a whole number of words.
    var end = source.Length;
    while (end > 0 && source[end - 1] == 0) --end;
    return end == 0 ? string.Empty : Encoding.UTF8.GetString(source[..end]);
  }

  /// <summary>Writes one file's bytes to <paramref name="output" />.</summary>
  /// <remarks>
  /// A stretch of the file no extent covers is a hole and reads as zeroes, as it
  /// does through the kernel.
  /// </remarks>
  public void ExtractTo(Entry entry, Stream output) {
    ArgumentNullException.ThrowIfNull(entry);
    ArgumentNullException.ThrowIfNull(output);
    if (entry.Unreadable != null)
      throw new NotSupportedException($"bcachefs: '{entry.Name}': {entry.Unreadable}.");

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
