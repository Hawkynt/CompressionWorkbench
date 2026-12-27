using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace FileFormat.AndroidSuper;

/// <summary>Where the metadata copies are and how large each may be; stored twice, never modified.</summary>
/// <param name="MetadataMaxSize">Bytes reserved for one metadata copy.</param>
/// <param name="SlotCount">Metadata slots; each has an original and a copy.</param>
/// <param name="BlockSize">Partition sizes are multiples of this.</param>
internal readonly record struct SuperGeometry(int MetadataMaxSize, int SlotCount, int BlockSize) {
  public const int Magic = 0x616C4467, StructSize = 52, AreaSize = 4096, ReservedBytes = 4096;
  private const int ChecksumOffset = 8;

  /// <summary>End of the last metadata copy in a full image.</summary>
  public long MetadataEnd => checked(ReservedBytes + 2L * AreaSize + 2L * this.MetadataMaxSize * this.SlotCount);

  /// <summary>Position of a slot's original (0) or copy (1) in a full image.</summary>
  public long MetadataOffset(int slot, int copy)
    => ReservedBytes + 2L * AreaSize + (long)this.MetadataMaxSize * (slot + (long)copy * this.SlotCount);

  /// <summary>Reads the structure; null when it is not intact.</summary>
  public static SuperGeometry? TryParse(ReadOnlySpan<byte> data) {
    if (data.Length < StructSize || BinaryPrimitives.ReadInt32LittleEndian(data) != Magic
        || BinaryPrimitives.ReadInt32LittleEndian(data[4..]) != StructSize
        || !SuperMetadata.ChecksumHolds(data[..StructSize], ChecksumOffset))
      return null;
    var result = new SuperGeometry(BinaryPrimitives.ReadInt32LittleEndian(data[40..]),
      BinaryPrimitives.ReadInt32LittleEndian(data[44..]), BinaryPrimitives.ReadInt32LittleEndian(data[48..]));
    return result.IsValid ? result : null;
  }

  /// <summary>Whether the values are ones the format allows.</summary>
  public bool IsValid => this.MetadataMaxSize >= SuperMetadata.ExpandedHeaderSize && this.MetadataMaxSize % SuperMetadata.SectorSize == 0
    && this.SlotCount > 0 && this.BlockSize > 0 && this.BlockSize % SuperMetadata.SectorSize == 0;

  /// <summary>The structure in its 4 KiB area.</summary>
  public byte[] Serialize() {
    var area = new byte[AreaSize];
    BinaryPrimitives.WriteInt32LittleEndian(area, Magic);
    BinaryPrimitives.WriteInt32LittleEndian(area.AsSpan(4), StructSize);
    BinaryPrimitives.WriteInt32LittleEndian(area.AsSpan(40), this.MetadataMaxSize);
    BinaryPrimitives.WriteInt32LittleEndian(area.AsSpan(44), this.SlotCount);
    BinaryPrimitives.WriteInt32LittleEndian(area.AsSpan(48), this.BlockSize);
    SHA256.HashData(area.AsSpan(0, StructSize), area.AsSpan(ChecksumOffset, SHA256.HashSizeInBytes));
    return area;
  }
}

/// <summary>A run of sectors of a partition: on a block device, or zeros that are stored nowhere.</summary>
/// <param name="Sectors">Length in 512-byte sectors.</param>
/// <param name="Type">0 for a linear run, 1 for zeros.</param>
/// <param name="FirstSector">First sector on the device.</param>
/// <param name="Device">Index of the block device.</param>
internal readonly record struct SuperExtent(long Sectors, int Type, long FirstSector, int Device) {
  public const int Linear = 0, Zero = 1;
  public long End => this.FirstSector + this.Sectors;
}

/// <summary>A logical partition.</summary>
internal sealed record SuperPartition(string Name, uint Attributes, int Group, List<SuperExtent> Extents) {
  public const uint ReadOnly = 1, SlotSuffixed = 2, Updated = 4, Disabled = 8;

  public long Size => this.Extents.Sum(e => e.Sectors) * SuperMetadata.SectorSize;

  /// <summary>Whether both describe the same partition in the same place.</summary>
  public bool Matches(SuperPartition other)
    => this.Name == other.Name && this.Attributes == other.Attributes && this.Extents.SequenceEqual(other.Extents);
}

/// <summary>A group whose partitions together may not exceed a size; 0 for no limit.</summary>
internal readonly record struct SuperGroup(string Name, uint Flags, long MaximumSize);

/// <summary>A physical partition the logical ones live on.</summary>
internal readonly record struct SuperDevice(long FirstSector, uint Alignment, uint AlignmentOffset, long Size, string Name, uint Flags);

/// <summary>
/// One slot's metadata: partitions, groups and block devices, with the allocation rules of AOSP's
/// <c>liblp</c>, so that images made from the same inputs are equal.
/// </summary>
/// <remarks>Layout: <c>docs/ANDROID-SUPER-ON-DISK.md</c>. Converted from liblp (Apache-2.0).</remarks>
internal sealed class SuperMetadata {
  public const int SectorSize = 512, HeaderSize = 128, ExpandedHeaderSize = 256, NameSize = 36;
  public const uint VirtualAbFlag = 1, OverlaysActiveFlag = 2;
  public const string DefaultGroup = "default";

  private const int Magic = 0x414C5030, MajorVersion = 10, MaxMinorVersion = 2, AttributesMinorVersion = 1, ExpandedMinorVersion = 2;
  private const int HeaderChecksumOffset = 12, TablesChecksumOffset = 48, DescriptorsOffset = 80, FlagsOffset = 128;
  private const int PartitionSize = 52, ExtentSize = 24, GroupSize = 48, DeviceSize = 64;
  private const uint NameSuffixedFlag = 1;

  public SuperGeometry Geometry { get; }
  public int MinorVersion { get; set; }
  public uint Flags { get; set; }
  public List<SuperPartition> Partitions { get; } = [];
  public List<SuperGroup> Groups { get; } = [];
  public List<SuperDevice> Devices { get; } = [];

  public SuperMetadata(SuperGeometry geometry) => this.Geometry = geometry;

  // ── reading ──────────────────────────────────────────────────────────

  /// <summary>Reads the copy at a position, or says why it cannot be used.</summary>
  /// <exception cref="InvalidDataException">The copy is damaged or of an unknown version.</exception>
  public static SuperMetadata Read(Stream image, long offset, SuperGeometry geometry) {
    var header = ReadAt(image, offset, HeaderSize);
    if (BinaryPrimitives.ReadInt32LittleEndian(header) != Magic)
      throw new InvalidDataException("Android super: no metadata where the geometry says.");
    int major = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(4)), minor = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(6));
    if (major != MajorVersion || minor > MaxMinorVersion)
      throw new InvalidDataException($"Android super: metadata version {major}.{minor} is not known.");
    var headerSize = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(8));
    if (headerSize != (minor < ExpandedMinorVersion ? HeaderSize : ExpandedHeaderSize))
      throw new InvalidDataException("Android super: the metadata header has the wrong size.");
    if (headerSize > HeaderSize)
      header = ReadAt(image, offset, headerSize);
    if (!ChecksumHolds(header, HeaderChecksumOffset))
      throw new InvalidDataException("Android super: the metadata header is damaged.");

    var tablesSize = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(44));
    if (tablesSize < 0 || tablesSize > geometry.MetadataMaxSize - headerSize)
      throw new InvalidDataException("Android super: the metadata tables do not fit into their space.");
    var tables = ReadAt(image, offset + headerSize, tablesSize);
    if (!SHA256.HashData(tables).AsSpan().SequenceEqual(header.AsSpan(TablesChecksumOffset, SHA256.HashSizeInBytes)))
      throw new InvalidDataException("Android super: the metadata tables are damaged.");

    var result = new SuperMetadata(geometry) {
      MinorVersion = minor,
      Flags = headerSize > HeaderSize ? BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(FlagsOffset)) : 0,
    };
    foreach (var entry in Table(3, DeviceSize)) {
      var e = tables.AsSpan(entry);
      result.Devices.Add(new(Sector(e), BinaryPrimitives.ReadUInt32LittleEndian(e[8..]), BinaryPrimitives.ReadUInt32LittleEndian(e[12..]),
        Number(e[16..], long.MaxValue), Name(e[24..]), BinaryPrimitives.ReadUInt32LittleEndian(e[60..])));
    }
    foreach (var entry in Table(2, GroupSize)) {
      var e = tables.AsSpan(entry);
      result.Groups.Add(new(Name(e), BinaryPrimitives.ReadUInt32LittleEndian(e[36..]), Number(e[40..], long.MaxValue)));
    }
    var extents = Table(1, ExtentSize).Select(entry => {
      var e = tables.AsSpan(entry);
      return new SuperExtent(Sector(e), BinaryPrimitives.ReadInt32LittleEndian(e[8..]), Sector(e[12..]), BinaryPrimitives.ReadInt32LittleEndian(e[20..]));
    }).ToList();
    if (extents.Exists(e => e.Type == SuperExtent.Linear && (uint)e.Device >= (uint)result.Devices.Count))
      throw new InvalidDataException("Android super: an extent names a block device that is not defined.");
    var known = SuperPartition.ReadOnly | SuperPartition.SlotSuffixed
      | (minor >= AttributesMinorVersion ? SuperPartition.Updated | SuperPartition.Disabled : 0);
    foreach (var entry in Table(0, PartitionSize)) {
      var e = tables.AsSpan(entry);
      var attributes = BinaryPrimitives.ReadUInt32LittleEndian(e[36..]);
      long first = BinaryPrimitives.ReadUInt32LittleEndian(e[40..]), count = BinaryPrimitives.ReadUInt32LittleEndian(e[44..]);
      var group = BinaryPrimitives.ReadUInt32LittleEndian(e[48..]);
      if ((attributes & ~known) != 0 || first + count > extents.Count || group >= result.Groups.Count)
        throw new InvalidDataException("Android super: a partition's definition is not valid.");
      var partition = new SuperPartition(Name(e), attributes, (int)group, extents.GetRange((int)first, (int)count));
      if (partition.Extents.Aggregate(0UL, (sum, x) => sum + (ulong)x.Sectors) > long.MaxValue / SectorSize)
        throw new InvalidDataException("Android super: a partition is larger than any device.");
      result.Partitions.Add(partition);
    }
    if (result.Devices.Count == 0 || result.Devices[0].FirstSector * SectorSize < geometry.MetadataEnd)
      throw new InvalidDataException("Android super: the metadata overlaps the partitions.");
    return result;

    // Positions of the entries of one of the four tables.
    IEnumerable<int> Table(int index, int size) {
      var descriptor = header.AsSpan(DescriptorsOffset + index * 12);
      long start = BinaryPrimitives.ReadUInt32LittleEndian(descriptor), entries = BinaryPrimitives.ReadUInt32LittleEndian(descriptor[4..]);
      if (BinaryPrimitives.ReadUInt32LittleEndian(descriptor[8..]) != size || start + entries * size > tables.Length)
        throw new InvalidDataException("Android super: a metadata table is out of bounds.");
      return Enumerable.Range(0, (int)entries).Select(i => (int)start + i * size);
    }
  }

  private static byte[] ReadAt(Stream image, long offset, int count) {
    if (offset > image.Length - count)
      throw new InvalidDataException("Android super: the image ends inside its metadata.");
    var data = new byte[count];
    image.Position = offset;
    image.ReadExactly(data);
    return data;
  }

  private static long Number(ReadOnlySpan<byte> field, long limit) {
    var value = BinaryPrimitives.ReadUInt64LittleEndian(field);
    return value <= (ulong)limit ? (long)value : throw new InvalidDataException("Android super: a size or position is out of range.");
  }

  private static long Sector(ReadOnlySpan<byte> field) => Number(field, long.MaxValue / SectorSize / 2);

  private static string Name(ReadOnlySpan<byte> field) {
    field = field[..NameSize];
    var end = field.IndexOf((byte)0);
    return Encoding.Latin1.GetString(end < 0 ? field : field[..end]);
  }

  /// <summary>Whether a structure's SHA-256, taken with the checksum field zero, is the one it stores.</summary>
  public static bool ChecksumHolds(ReadOnlySpan<byte> structure, int checksumOffset) {
    var copy = structure.ToArray();
    copy.AsSpan(checksumOffset, SHA256.HashSizeInBytes).Clear();
    return SHA256.HashData(copy).AsSpan().SequenceEqual(structure.Slice(checksumOffset, SHA256.HashSizeInBytes));
  }

  // ── names ────────────────────────────────────────────────────────────

  /// <summary>A partition's name in a slot: a slot-suffixed one is completed with the slot's letter.</summary>
  public static string EffectiveName(SuperPartition partition, int slot)
    => partition.Name + ((partition.Attributes & SuperPartition.SlotSuffixed) != 0 ? Suffix(slot) : "");
  /// <inheritdoc cref="EffectiveName(SuperPartition,int)"/>
  public static string EffectiveName(SuperGroup group, int slot) => group.Name + ((group.Flags & NameSuffixedFlag) != 0 ? Suffix(slot) : "");
  /// <inheritdoc cref="EffectiveName(SuperPartition,int)"/>
  public static string EffectiveName(SuperDevice device, int slot) => device.Name + ((device.Flags & NameSuffixedFlag) != 0 ? Suffix(slot) : "");

  private static string Suffix(int slot) => slot switch { 0 => "_a", 1 => "_b", _ => "" };

  // ── writing ──────────────────────────────────────────────────────────

  /// <summary>The header and its tables, as they go into every copy.</summary>
  /// <exception cref="ArgumentException">They do not fit into the space the geometry reserves.</exception>
  public byte[] Serialize() {
    var minor = Math.Max(this.MinorVersion, this.Flags != 0 ? ExpandedMinorVersion
      : this.Partitions.Exists(p => (p.Attributes & (SuperPartition.Updated | SuperPartition.Disabled)) != 0) ? AttributesMinorVersion : 0);
    var headerSize = minor < ExpandedMinorVersion ? HeaderSize : ExpandedHeaderSize;
    ReadOnlySpan<(int Count, int Size)> tables = [
      (this.Partitions.Count, PartitionSize), (this.Partitions.Sum(p => p.Extents.Count), ExtentSize),
      (this.Groups.Count, GroupSize), (this.Devices.Count, DeviceSize),
    ];
    var total = (long)headerSize;
    foreach (var (count, size) in tables) total += (long)count * size;
    if (total > this.Geometry.MetadataMaxSize)
      throw new ArgumentException($"Android super: {total} bytes of metadata do not fit into the {this.Geometry.MetadataMaxSize} reserved for it.");

    var data = new byte[total];
    var header = data.AsSpan(0, headerSize);
    BinaryPrimitives.WriteInt32LittleEndian(header, Magic);
    BinaryPrimitives.WriteUInt16LittleEndian(header[4..], MajorVersion);
    BinaryPrimitives.WriteUInt16LittleEndian(header[6..], (ushort)minor);
    BinaryPrimitives.WriteInt32LittleEndian(header[8..], headerSize);
    BinaryPrimitives.WriteInt32LittleEndian(header[44..], (int)total - headerSize);
    var at = 0;
    for (var i = 0; i < tables.Length; ++i) {
      var descriptor = header[(DescriptorsOffset + i * 12)..];
      BinaryPrimitives.WriteInt32LittleEndian(descriptor, at);
      BinaryPrimitives.WriteInt32LittleEndian(descriptor[4..], tables[i].Count);
      BinaryPrimitives.WriteInt32LittleEndian(descriptor[8..], tables[i].Size);
      at += tables[i].Count * tables[i].Size;
    }
    if (headerSize > HeaderSize)
      BinaryPrimitives.WriteUInt32LittleEndian(header[FlagsOffset..], this.Flags);

    var rest = data.AsSpan(headerSize);
    var extent = 0;
    foreach (var p in this.Partitions) {
      WriteName(rest, p.Name);
      BinaryPrimitives.WriteUInt32LittleEndian(rest[36..], p.Attributes);
      BinaryPrimitives.WriteInt32LittleEndian(rest[40..], extent);
      BinaryPrimitives.WriteInt32LittleEndian(rest[44..], p.Extents.Count);
      BinaryPrimitives.WriteInt32LittleEndian(rest[48..], p.Group);
      extent += p.Extents.Count;
      rest = rest[PartitionSize..];
    }
    foreach (var e in this.Partitions.SelectMany(p => p.Extents)) {
      BinaryPrimitives.WriteInt64LittleEndian(rest, e.Sectors);
      BinaryPrimitives.WriteInt32LittleEndian(rest[8..], e.Type);
      BinaryPrimitives.WriteInt64LittleEndian(rest[12..], e.FirstSector);
      BinaryPrimitives.WriteInt32LittleEndian(rest[20..], e.Device);
      rest = rest[ExtentSize..];
    }
    foreach (var g in this.Groups) {
      WriteName(rest, g.Name);
      BinaryPrimitives.WriteUInt32LittleEndian(rest[36..], g.Flags);
      BinaryPrimitives.WriteInt64LittleEndian(rest[40..], g.MaximumSize);
      rest = rest[GroupSize..];
    }
    foreach (var d in this.Devices) {
      BinaryPrimitives.WriteInt64LittleEndian(rest, d.FirstSector);
      BinaryPrimitives.WriteUInt32LittleEndian(rest[8..], d.Alignment);
      BinaryPrimitives.WriteUInt32LittleEndian(rest[12..], d.AlignmentOffset);
      BinaryPrimitives.WriteInt64LittleEndian(rest[16..], d.Size);
      WriteName(rest[24..], d.Name);
      BinaryPrimitives.WriteUInt32LittleEndian(rest[60..], d.Flags);
      rest = rest[DeviceSize..];
    }
    SHA256.HashData(data.AsSpan(headerSize), header.Slice(TablesChecksumOffset, SHA256.HashSizeInBytes));
    SHA256.HashData(header, header.Slice(HeaderChecksumOffset, SHA256.HashSizeInBytes));
    return data;
  }

  private static void WriteName(Span<byte> field, string name) => Encoding.Latin1.GetBytes(name, field[..NameSize]);

  // ── allocation ───────────────────────────────────────────────────────

  /// <summary>Rounds up to a multiple; 0 leaves the value alone.</summary>
  public static long AlignUp(long value, long alignment) => alignment == 0 ? value : checked((value + alignment - 1) / alignment * alignment);

  /// <summary>Appends a partition of at least <paramref name="size"/> bytes, taking free space in ascending order.</summary>
  /// <exception cref="ArgumentException">The group or the devices have no room for it.</exception>
  public SuperPartition Allocate(string name, uint attributes, int group, long size) {
    size = AlignUp(size, this.Geometry.BlockSize);
    if (this.Groups[group].MaximumSize is > 0 and var limit) {
      var used = this.Partitions.Where(p => p.Group == group).SelectMany(p => p.Extents).Where(e => e.Type == SuperExtent.Linear).Sum(e => e.Sectors) * SectorSize;
      if (size > limit - used)
        throw new ArgumentException($"Android super: partition '{name}' needs {size} bytes, its group '{this.Groups[group].Name}' has {Math.Max(0, limit - used)} left of {limit}.");
    }

    var needed = size / SectorSize;
    var perBlock = this.Geometry.BlockSize / SectorSize;
    var extents = new List<SuperExtent>();
    foreach (var free in this.FreeRegions()) {
      if (needed == 0)
        break;
      var sectors = Math.Min(needed, free.Sectors / perBlock * perBlock);
      if (sectors <= 0)
        continue;
      if (extents.Count > 0 && extents[^1].Device == free.Device && extents[^1].End == free.FirstSector)
        extents[^1] = extents[^1] with { Sectors = extents[^1].Sectors + sectors };
      else
        extents.Add(free with { Sectors = sectors });
      needed -= sectors;
    }
    if (needed > 0)
      throw new ArgumentException($"Android super: no room for partition '{name}': {needed * SectorSize} of its {size} bytes do not fit on the device.");
    var partition = new SuperPartition(name, attributes, group, extents);
    this.Partitions.Add(partition);
    return partition;
  }

  /// <summary>The unused space between the extents, each region beginning on the device's alignment.</summary>
  private List<SuperExtent> FreeRegions() {
    var result = new List<SuperExtent>();
    for (var i = 0; i < this.Devices.Count; ++i) {
      var device = this.Devices[i];
      var end = device.FirstSector;
      foreach (var used in this.LinearExtents(i).Append(new(0, SuperExtent.Linear, device.Size / SectorSize, i))) {
        var start = AlignUp(AlignUp(end * SectorSize, device.Alignment), SectorSize) / SectorSize;
        if (start < used.FirstSector)
          result.Add(new(used.FirstSector - start, SuperExtent.Linear, start, i));
        end = Math.Max(end, used.End);
      }
    }
    return result;
  }

  /// <summary>Everything the partitions occupy on a device, in ascending order.</summary>
  public IEnumerable<SuperExtent> LinearExtents(int device) => this.Partitions.SelectMany(p => p.Extents)
    .Where(e => e.Type == SuperExtent.Linear && e.Device == device).OrderBy(e => e.FirstSector).ThenBy(e => e.Sectors);
}
