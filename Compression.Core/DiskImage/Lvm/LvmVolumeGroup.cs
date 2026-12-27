using System.Buffers.Binary;
using Compression.Core.DiskImage.Raid;

namespace Compression.Core.DiskImage.Lvm;

/// <summary>A volume that is described by the metadata but cannot be read from what is at hand.</summary>
public sealed class LvmUnavailableException(string reason) : NotSupportedException($"LVM2: {reason}.") {
  /// <summary>The reason alone, as a clause.</summary>
  public string Reason { get; } = reason;
}

/// <summary>A logical volume a user sees, as opposed to the parts others are made of.</summary>
/// <param name="Name">Its name in the group.</param>
/// <param name="Length">Its size in bytes.</param>
/// <param name="Type">The type of its first segment, in lvm2's words.</param>
/// <param name="Unavailable">Why it cannot be read, or null.</param>
public sealed record LvmLogicalVolume(string Name, long Length, string Type, string? Unavailable);

/// <summary>
/// An LVM2 volume group opened from the raw bytes of its physical volumes: the logical volumes and,
/// for each, a read-only stream with the content <c>/dev/mapper</c> would show.
/// </summary>
/// <remarks>Specification: <c>docs/LVM2-ON-DISK.md</c>.</remarks>
public sealed class LvmVolumeGroup : IDisposable {
  private const int SectorSize = 512;

  /// <summary>Volumes on volumes: a snapshot of a thin volume on a RAID needs five levels.</summary>
  private const int MaxNesting = 16;

  /// <summary>No physical volume is smaller. Pipes and devices report no length and are never opened.</summary>
  private const long MinNeighbourBytes = 1 << 20;

  /// <summary>Files looked at beside an image when searching for the rest of its group.</summary>
  private const int MaxNeighbours = 256;

  private static ReadOnlySpan<byte> RaidMagic => "DmRd"u8;

  private readonly LvmConfigSection _metadata;
  private readonly LvmConfigSection _volumes;
  private readonly long _extentSize;
  private readonly Dictionary<string, LvmPhysicalVolume> _present;
  private readonly List<Stream> _owned = [];
  private readonly Dictionary<string, Stream> _built = new(StringComparer.Ordinal);
  private readonly Dictionary<string, LvmUnavailableException> _failed = new(StringComparer.Ordinal);
  private readonly HashSet<string> _building = new(StringComparer.Ordinal);
  private readonly Dictionary<string, LvmConfigSection> _snapshots = new(StringComparer.Ordinal);
  private readonly HashSet<string> _merging = new(StringComparer.Ordinal);

  private LvmVolumeGroup(KeyValuePair<string, LvmConfigSection> group, string text, IEnumerable<LvmPhysicalVolume> candidates) {
    this.Name = group.Key;
    this.MetadataText = text;
    this._metadata = group.Value;
    this._volumes = group.Value.Section("logical_volumes") ?? new();
    this._extentSize = checked(group.Value.Number("extent_size") * SectorSize);
    if (this._extentSize == 0)
      throw new InvalidDataException("LVM2: the extent size is 0.");

    this._present = new(StringComparer.Ordinal);
    foreach (var candidate in candidates)
      this._present.TryAdd(candidate.Uuid, candidate);

    foreach (var (_, volume) in this._volumes.Sections)
      foreach (var (_, segment) in volume.Sections.Where(s => s.Value.Text("type") == "snapshot"))
        if (segment.Text("cow_store") is { } store)
          this._snapshots[store] = segment;
        else if (segment.Text("merging_store") is not null && segment.Text("origin") is { } origin)
          this._merging.Add(origin);

    this.Volumes = this.ListVolumes();
  }

  /// <summary>Name of the group.</summary>
  public string Name { get; }

  /// <summary>The group's metadata exactly as stored.</summary>
  public string MetadataText { get; }

  /// <summary>The volumes a user sees, in metadata order. Thin and cache pools are parts, not volumes.</summary>
  public IReadOnlyList<LvmLogicalVolume> Volumes { get; }

  /// <summary>
  /// Opens the group that <paramref name="first"/> belongs to, completed with those of
  /// <paramref name="others"/> that belong to it too. Null when <paramref name="first"/> is no
  /// physical volume, or no volume at hand carries intact metadata naming it.
  /// </summary>
  /// <exception cref="InvalidDataException">The metadata contradicts itself.</exception>
  public static LvmVolumeGroup? Open(Stream first, params IEnumerable<Stream> others) {
    ArgumentNullException.ThrowIfNull(first);
    ArgumentNullException.ThrowIfNull(others);
    try {
      return LvmPhysicalVolume.Read(first) is { } volume
        ? Assemble(volume, others.Select(LvmPhysicalVolume.Read).OfType<LvmPhysicalVolume>())
        : null;
    } catch (OverflowException e) {
      throw new InvalidDataException("LVM2: a size in the metadata is out of range.", e);
    }
  }

  /// <summary>
  /// As <see cref="Open"/>; a physical volume that is a file is completed with the physical volumes
  /// found in the same directory. Those files are closed with the group.
  /// </summary>
  public static LvmVolumeGroup? OpenWithNeighbours(Stream first) {
    var alone = Open(first);
    if (first is not FileStream file || (alone is not null && alone.IsComplete))
      return alone;

    var neighbours = OpenNeighbours(file.Name);
    LvmVolumeGroup? result = null;
    try {
      result = Open(first, neighbours);
      result?._owned.AddRange(neighbours);
      return result;
    } finally {
      if (result is null)
        neighbours.ForEach(static n => n.Dispose());
    }
  }

  /// <summary>
  /// Opens the group on one partition of a disk, completed from the disk's other partitions. A
  /// group spread over several is reported for the first of them only, and null for the rest.
  /// </summary>
  internal static LvmVolumeGroup? OpenOnDisk(Stream disk, long offset, long size) {
    var first = new PartitionWindowStream(disk, offset, size);
    if (!LvmPhysicalVolume.IsPresent(first))
      return null;

    var others = PartitionTableDetector.Detect(disk).Partitions
      .Where(p => p.StartOffset != offset && p.StartOffset >= 0 && p.StartOffset < disk.Length && p.Size > 0)
      .Select(p => (p.StartOffset, Volume: LvmPhysicalVolume.Read(new PartitionWindowStream(disk, p.StartOffset, p.Size))))
      .Where(p => p.Volume is not null)
      .ToList();
    var group = Open(first, others.Select(p => p.Volume!.Stream));
    var isLater = group is not null && others.Any(p => p.StartOffset < offset && group.Describes(p.Volume!.Uuid));
    return isLater ? null : group;
  }

  /// <summary>Opens a volume of <see cref="Volumes"/>. The stream is valid while the group and its disks are.</summary>
  /// <exception cref="FileNotFoundException">The group has no such volume.</exception>
  /// <exception cref="LvmUnavailableException">It cannot be read; the message says why.</exception>
  public Stream OpenVolume(string name) {
    var volume = this.Volumes.FirstOrDefault(v => v.Name == name)
                 ?? throw new FileNotFoundException($"LVM2: group {this.Name} has no volume '{name}'.");
    if (volume.Unavailable is { } reason)
      throw new LvmUnavailableException(reason);
    // A view of its own: the built stream is shared by everything mapped onto it.
    return new LvmConcatStream([new(0, volume.Length, this.Build(name), 0)]);
  }

  /// <summary>Closes the files <see cref="OpenWithNeighbours"/> opened; the caller's streams stay open.</summary>
  public void Dispose() => this._owned.ForEach(static s => s.Dispose());

  /// <summary>The volume group in a metadata text: the section with an extent size.</summary>
  internal static KeyValuePair<string, LvmConfigSection> GroupSection(LvmConfigSection root) {
    var group = root.Sections.FirstOrDefault(s => s.Value.Has("extent_size"));
    return group.Value is not null ? group : throw new InvalidDataException("LVM2: the metadata text describes no volume group.");
  }

  private static LvmVolumeGroup? Assemble(LvmPhysicalVolume first, IEnumerable<LvmPhysicalVolume> others) {
    var all = others.Prepend(first).ToList();
    var newest = all
      .Where(v => v.Metadata is { } m && Describes(m, first.Uuid))
      .MaxBy(v => v.Metadata!.Number("seqno", 0));
    return newest is null
      ? null
      : new(GroupSection(LvmConfigSection.Parse(newest.MetadataText!)), newest.MetadataText!, all);
  }

  private static List<Stream> OpenNeighbours(string path) {
    var result = new List<Stream>();
    var full = Path.GetFullPath(path);
    if (Path.GetDirectoryName(full) is not { } directory || !Directory.Exists(directory))
      return result;
    foreach (var candidate in Directory.EnumerateFiles(directory).Take(MaxNeighbours)) {
      if (string.Equals(candidate, full, StringComparison.OrdinalIgnoreCase))
        continue;
      FileStream? stream = null;
      try {
        if (new FileInfo(candidate).Length < MinNeighbourBytes)
          continue;
        stream = new(candidate, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        if (LvmPhysicalVolume.IsPresent(stream)) {
          result.Add(stream);
          stream = null;
        }
      } catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException) {
        // an unreadable neighbour is no part of the group
      } finally {
        stream?.Dispose();
      }
    }
    return result;
  }

  private static IEnumerable<LvmConfigSection> PhysicalVolumes(LvmConfigSection group)
    => (group.Section("physical_volumes") ?? new()).Sections.Select(s => s.Value);

  private static string Uuid(LvmConfigSection section) => (section.Text("id") ?? "").Replace("-", "");

  private static bool Describes(LvmConfigSection group, string uuid) => PhysicalVolumes(group).Any(p => Uuid(p) == uuid);

  private bool Describes(string uuid) => Describes(this._metadata, uuid);

  private bool IsComplete => PhysicalVolumes(this._metadata).All(p => this._present.ContainsKey(Uuid(p)));

  // ── the volumes a user sees ───────────────────────────────────────────

  private List<LvmLogicalVolume> ListVolumes() {
    var result = new List<LvmLogicalVolume>();
    foreach (var (stored, section) in this._volumes.Sections) {
      if (!section.List("status").Contains("VISIBLE") || Segments(section).FirstOrDefault() is not { } first)
        continue;
      var type = SegmentType(first);
      if (type is "thin-pool" or "cache-pool" or "vdo-pool")
        continue;

      // A snapshot is stored as "snapshotN" and known by the name of its store.
      var name = type == "snapshot" ? first.Text("cow_store") ?? first.Text("merging_store") ?? stored : stored;
      if (!IsValidName(name))
        throw new InvalidDataException($"LVM2: '{name}' is no valid volume name.");
      string? unavailable = null;
      try {
        this.Build(name);
      } catch (LvmUnavailableException e) {
        unavailable = e.Reason;
      } catch (Exception e) when (e is InvalidDataException or EndOfStreamException or OverflowException) {
        // One damaged volume does not keep the others from being read.
        unavailable = $"damaged: {e.Message.TrimEnd('.')}";
      }
      result.Add(new(name, this.LengthOf(section), type, unavailable));
    }
    return result;
  }

  /// <summary>lvm2's own rule for names; it also keeps them harmless as file names.</summary>
  private static bool IsValidName(string name)
    => name is not ("" or "." or "..") && name.Length < 128 && name[0] != '-'
       && name.All(static c => char.IsAsciiLetterOrDigit(c) || c is '+' or '_' or '.' or '-');

  private static IEnumerable<LvmConfigSection> Segments(LvmConfigSection volume)
    => volume.Sections.Select(s => s.Value).Where(s => s.Has("extent_count")).OrderBy(s => s.Number("start_extent"));

  /// <summary>The segment type without the flags lvm2 appends behind a '+'.</summary>
  private static string SegmentType(LvmConfigSection segment) => (segment.Text("type") ?? "").Split('+')[0];

  private long LengthOf(LvmConfigSection volume)
    => checked(Segments(volume).Aggregate(0L, (sum, s) => checked(sum + s.Number("extent_count"))) * this._extentSize);

  // ── mapping ───────────────────────────────────────────────────────────

  /// <summary>The content of any volume, hidden ones included. Built once and shared.</summary>
  private Stream Build(string name) {
    if (this._built.TryGetValue(name, out var known))
      return known;
    if (this._failed.TryGetValue(name, out var failure))
      throw new LvmUnavailableException(failure.Reason);
    if (this._building.Count >= MaxNesting || !this._building.Add(name))
      throw new InvalidDataException($"LVM2: volume '{name}' is built on itself or nested too deeply.");
    try {
      return this._built[name] = this._snapshots.TryGetValue(name, out var snapshot)
        ? this.BuildSnapshot(name, snapshot)
        : this.BuildPlain(name);
    } catch (LvmUnavailableException e) {
      this._failed[name] = e;
      throw;
    } finally {
      this._building.Remove(name);
    }
  }

  private Stream BuildSnapshot(string store, LvmConfigSection segment)
    => new LvmSnapshotStream(
      this.Build(segment.Text("origin") ?? throw new InvalidDataException($"LVM2: snapshot '{store}' has no origin.")),
      this.BuildPlain(store),
      checked(segment.Number("extent_count") * this._extentSize));

  /// <summary>The volume as its own segments map it; for a snapshot's name that is the store.</summary>
  private Stream BuildPlain(string name) {
    if (this._merging.Contains(name))
      throw new LvmUnavailableException("a snapshot is being merged into it");
    var volume = this._volumes.Section(name) ?? throw new InvalidDataException($"LVM2: volume '{name}' is not described.");

    var pieces = new List<LvmPiece>();
    var position = 0L;
    foreach (var segment in Segments(volume)) {
      var length = checked(segment.Number("extent_count") * this._extentSize);
      if (checked(segment.Number("start_extent") * this._extentSize) != position || length == 0)
        throw new InvalidDataException($"LVM2: the segments of volume '{name}' leave a gap or overlap.");
      pieces.Add(this.MapSegment(segment, position, length));
      position = checked(position + length);
    }
    return new LvmConcatStream(pieces);
  }

  private LvmPiece MapSegment(LvmConfigSection segment, long position, long length) {
    var type = SegmentType(segment);
    if ((segment.Text("type") ?? "").Contains("RESHAPE", StringComparison.Ordinal) || segment.Has("data_offset"))
      throw new LvmUnavailableException("the array is being reshaped");

    LvmPiece Whole(Stream source) => source.Length >= length
      ? new(position, length, source, 0)
      : throw new InvalidDataException($"LVM2: a '{type}' segment is longer than what it maps.");

    switch (type) {
      case "striped" or "linear":
        var stripes = segment.List("stripes");
        if (stripes.Count == 2) {
          var (source, offset) = this.Area(stripes, 0, length);
          return new(position, length, source, offset);
        }
        return Whole(this.Stripe(segment, stripes, length));
      case "mirror":
        // Image 0 is what device-mapper copies the others from, so it is current at any time.
        var (image, start) = this.Area(segment.List("mirrors"), 0, length);
        return new(position, length, image, start);
      case "zero":
        return new(position, length, null, 0);
      case "error":
        throw new LvmUnavailableException("an 'error' segment: it has no content");
      case "thin":
        return Whole(this.Thin(segment, length));
      case "raid10_near" or "raid10" or "raid0" or "raid0_meta" or "raid1" or "raid4":
        return Whole(this.Raid(segment, type, length));
      default:
        return type.StartsWith("raid5", StringComparison.Ordinal) || type.StartsWith("raid6", StringComparison.Ordinal)
          ? Whole(this.Raid(segment, type, length))
          : throw new LvmUnavailableException($"segment type '{type}' is not supported");
    }
  }

  /// <summary>One (name, first extent) pair of an area list, on a physical or another logical volume.</summary>
  private (Stream Source, long Offset) Area(IReadOnlyList<object> areas, int index, long length) {
    if (areas.Count < index * 2 + 2 || areas[index * 2] is not string name || areas[index * 2 + 1] is not (long extent and >= 0))
      throw new InvalidDataException("LVM2: a segment names no valid area.");

    var offset = checked(extent * this._extentSize);
    Stream source;
    if (this._metadata.Section("physical_volumes")?.Section(name) is { } physical) {
      var uuid = physical.Text("id");
      // MISSING: lvm2 went on without the disk, so what is on it now is out of date.
      if (physical.List("flags").Contains("MISSING") || !this._present.TryGetValue(Uuid(physical), out var present))
        throw new LvmUnavailableException($"physical volume {uuid} ({physical.Text("device") ?? name}) is missing");
      source = present.Stream;
      offset = checked(offset + physical.Number("pe_start") * SectorSize);
      if (checked(offset + length) > source.Length)
        throw new LvmUnavailableException($"physical volume {uuid} ({physical.Text("device") ?? name}) is cut short");
    } else {
      source = this.Build(name);
      if (checked(offset + length) > source.Length)
        throw new InvalidDataException($"LVM2: an area lies outside volume '{name}'.");
    }
    return (source, offset);
  }

  private RaidAssembledStream Stripe(LvmConfigSection segment, IReadOnlyList<object> stripes, long length) {
    var count = stripes.Count / 2;
    if (count == 0 || length % count != 0)
      throw new InvalidDataException("LVM2: a striped segment does not divide into its stripes.");
    var each = length / count;
    return new(new() {
      Level = RaidLevel.Raid0,
      ChunkSizeBytes = ChunkSize(segment),
      RaidDisks = count,
      PerDeviceDataBytes = each,
      Members = [.. Enumerable.Range(0, count).Select(i => {
        var (source, offset) = this.Area(stripes, i, each);
        return new RaidMember { Role = i, Data = source, DataOffsetBytes = offset, DataSizeBytes = each };
      })],
    });
  }

  private static long ChunkSize(LvmConfigSection segment)
    => segment.Number("stripe_size") is var sectors and > 0 and <= 1L << 31
      ? sectors * SectorSize
      : throw new InvalidDataException("LVM2: a striped segment has no valid stripe size.");

  // ── thin volumes ──────────────────────────────────────────────────────

  private readonly Dictionary<string, LvmThinPool> _pools = new(StringComparer.Ordinal);

  private LvmThinStream Thin(LvmConfigSection segment, long length) {
    var name = segment.Text("thin_pool") ?? "";
    if (!this._pools.TryGetValue(name, out var pool)) {
      var section = this._volumes.Section(name) is { } volume ? Segments(volume).FirstOrDefault() : null;
      if (section?.Text("metadata") is not { } metadata || section.Text("pool") is not { } data)
        throw new InvalidDataException($"LVM2: thin pool '{name}' is not described.");
      this._pools[name] = pool = new(this.Build(metadata), this.Build(data));
    }
    return new(pool, segment.Number("device_id"), segment.Text("external_origin") is { } origin ? this.Build(origin) : null, length);
  }

  // ── RAID ──────────────────────────────────────────────────────────────

  private RaidAssembledStream Raid(LvmConfigSection segment, string type, long length) {
    var names = segment.List(type == "raid0" ? "raid0_lvs" : "raids").Select(static n => n as string ?? "").ToList();
    var images = names.Where(static n => !n.Contains("_rmeta_", StringComparison.Ordinal)).ToList();
    var metadata = names.Where(static n => n.Contains("_rmeta_", StringComparison.Ordinal)).ToList();
    if (images.Count == 0 || metadata.Count != 0 && metadata.Count != images.Count)
      throw new InvalidDataException("LVM2: a RAID segment does not pair its images with their metadata.");

    var copies = type.StartsWith("raid10", StringComparison.Ordinal) ? (int)Math.Clamp(segment.Number("data_copies", 2), 1, int.MaxValue) : 1;
    var (level, layout, dataImages) = type switch {
      "raid0" or "raid0_meta" => (RaidLevel.Raid0, 0, images.Count),
      "raid1" => (RaidLevel.Raid1, 0, 1),
      "raid4" => (RaidLevel.Raid5, 4, images.Count - 1), // device-mapper keeps P on the first image, md on the last
      "raid10" or "raid10_near" => (RaidLevel.Raid10, 0, images.Count % copies == 0 ? images.Count / copies : 0),
      _ when Raid5Layout(type) is { } five => (RaidLevel.Raid5, five, images.Count - 1),
      _ when Raid6Layout(type) is { } six => (RaidLevel.Raid6, six, images.Count - 2),
      _ => throw new LvmUnavailableException($"segment type '{type}' is not supported"),
    };
    if (dataImages < 1 || length % dataImages != 0)
      throw new InvalidDataException($"LVM2: a '{type}' segment does not divide into its {images.Count} images.");

    var each = length / dataImages;
    var (usable, inSync) = level == RaidLevel.Raid0
      ? (Enumerable.Repeat(true, images.Count).ToArray(), true)
      : this.CurrentImages(metadata, images.Count);
    LvmUnavailableException? absent = null;
    var members = new RaidMember[images.Count];
    for (var i = 0; i < members.Length; ++i) {
      Stream? data = null;
      try {
        data = usable[i] ? this.Build(images[i]) : null;
      } catch (LvmUnavailableException e) {
        absent = e;
      }
      if (data is not null && data.Length < each)
        throw new InvalidDataException($"LVM2: RAID image '{images[i]}' is too short.");
      members[i] = new() { Role = i, Data = data, DataOffsetBytes = 0, DataSizeBytes = each };
    }

    var missing = members.Count(static m => !m.IsPresent);
    var readable = level switch {
      RaidLevel.Raid0 => missing == 0,
      RaidLevel.Raid1 => missing < members.Length,
      RaidLevel.Raid10 => members.Chunk(copies).All(static c => c.Any(static m => m.IsPresent)),
      _ => missing == 0 || missing == 1 && inSync,
    };
    if (!readable)
      throw new LvmUnavailableException($"{missing} of {members.Length} RAID images cannot be used{(absent is null ? "" : $": {absent.Reason}")}");

    return new(new() {
      Level = level,
      Layout = layout,
      NearCopies = copies,
      ChunkSizeBytes = level == RaidLevel.Raid1 ? 0 : ChunkSize(segment),
      RaidDisks = members.Length,
      PerDeviceDataBytes = each,
      Members = members,
    });
  }

  /// <summary>md's layout number for a RAID5 segment type.</summary>
  private static int? Raid5Layout(string type) => type switch {
    "raid5_la" => 0,
    "raid5_ra" => 1,
    "raid5" or "raid5_ls" => 2,
    "raid5_rs" => 3,
    "raid5_n" => 5,
    _ => null,
  };

  /// <summary>md's layout number for a RAID6 segment type.</summary>
  private static int? Raid6Layout(string type) => type switch {
    "raid6_n_6" => 5,
    "raid6" or "raid6_zr" => 8,
    "raid6_nr" => 9,
    "raid6_nc" => 10,
    "raid6_la_6" => 16,
    "raid6_ra_6" => 17,
    "raid6_ls_6" => 18,
    "raid6_rs_6" => 19,
    _ => null,
  };

  /// <summary>
  /// Which images hold current data, by the superblocks in their metadata volumes, and whether the
  /// parity of the whole array can be trusted.
  /// </summary>
  private (bool[] Usable, bool InSync) CurrentImages(IReadOnlyList<string> metadata, int count) {
    var usable = Enumerable.Repeat(true, count).ToArray();
    if (metadata.Count == 0)
      return (usable, true);

    var supers = new byte[]?[count];
    for (var i = 0; i < count; ++i)
      try {
        var stream = this.Build(metadata[i]);
        var super = new byte[48];
        stream.Position = 0;
        stream.ReadExactly(super);
        supers[i] = super;
      } catch (LvmUnavailableException) {
        // the image beside it is on the same absent disk
      }

    static bool IsValid(byte[]? s) => s is not null && s.AsSpan().StartsWith(RaidMagic);
    static ulong Field(byte[] s, int offset) => BinaryPrimitives.ReadUInt64LittleEndian(s.AsSpan(offset));
    // Without any superblock the array was never started, and nothing was ever written to it.
    if (supers.Where(IsValid).MaxBy(static s => Field(s!, 16)) is not { } newest)
      return (usable, false);

    var failed = Field(newest, 24);
    for (var i = 0; i < count; ++i)
      usable[i] = supers[i] is not { } super
        || IsValid(super) && Field(super, 32) == ulong.MaxValue && (i >= 64 || (failed >> i & 1) == 0);
    return (usable, Field(newest, 40) == ulong.MaxValue);
  }
}
