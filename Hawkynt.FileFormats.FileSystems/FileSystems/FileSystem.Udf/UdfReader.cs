#pragma warning disable CS1591
using System.Buffers.Binary;
using Compression.Core.DiskImage;
using System.Text;
using Compression.Core.Checksums;
using Compression.Registry;

namespace FileSystem.Udf;

/// <summary>
/// Reads the directory tree of a UDF volume image and extracts the files it holds.
/// Type-1 ECMA-167 partition references are resolved through the Logical Volume
/// Descriptor's ordered partition-map table instead of assuming partition reference 0.
/// </summary>
public sealed partial class UdfReader : IDisposable {
  private const int SectorSize = 2048;
  private const uint ExtentLengthMask = 0x3FFFFFFF;
  private const int ExtentTypeShift = 30;
  private const int MaxDirectoryDepth = 512;

  private readonly ImageAccessor _img;
  private readonly long _len;
  private readonly List<UdfEntry> _entries = [];
  private readonly Dictionary<ushort, PartitionDescriptorInfo> _partitions = [];
  private readonly List<PartitionMapInfo> _partitionMaps = [];
  private readonly HashSet<(ushort PartitionReference, uint Block)> _visitedDirectories = [];

  private int _blockSize = SectorSize;

  /// <summary>Gets the entries.</summary>
  public IReadOnlyList<UdfEntry> Entries => _entries;

  /// <summary>Total size of the backing image in bytes.</summary>
  public long Length => _len;

  /// <summary>Decoded logical block size.</summary>
  internal int LogicalBlockSize => _blockSize;

  /// <summary>Initializes a new UDF reader.</summary>
  public UdfReader(Stream stream, bool leaveOpen = false) : this(stream, leaveOpen, partitionMapsOnly: false) { }

  private UdfReader(Stream stream, bool leaveOpen, bool partitionMapsOnly) {
    ArgumentNullException.ThrowIfNull(stream);
    if (stream.CanSeek)
      stream.Position = 0;
    _img = new ImageAccessor(stream, leaveOpen);
    _len = _img.Length;
    _partitionMapsOnly = partitionMapsOnly;
    Parse();
  }

  private readonly bool _partitionMapsOnly;

  /// <summary>
  /// Whether the volume addresses blocks through a virtual, sparable or metadata partition. The
  /// in-place editors, the extent map and every maintenance operation assume plain Type 1
  /// partitions, so callers refuse to change such a volume. Unreadable volumes report false and
  /// fail on their own.
  /// </summary>
  public static bool UsesRemapping(Stream image) {
    ArgumentNullException.ThrowIfNull(image);
    var position = image.CanSeek ? image.Position : 0;
    try {
      using var reader = new UdfReader(image, leaveOpen: true, partitionMapsOnly: true);
      return reader.UsesRemappedPartitions;
    } catch (Exception e) when (e is InvalidDataException or NotSupportedException or OverflowException or EndOfStreamException) {
      return false;
    } finally {
      if (image.CanSeek)
        image.Position = position;
    }
  }

  private byte U8(long off) => off >= 0 && off < _len ? _img.ReadByte(off) : (byte)0;

  private ushort U16(long off)
    => off >= 0 && off + 2 <= _len
      ? _img.ReadUInt16(off)
      : (ushort)0;

  private uint U32(long off)
    => off >= 0 && off + 4 <= _len
      ? _img.ReadUInt32(off)
      : 0u;

  private ulong U64(long off)
    => off >= 0 && off + 8 <= _len
      ? _img.ReadUInt64(off)
      : 0ul;

  private static readonly int[] CandidateBlockSizes = [2048, 512, 1024, 4096, 8192, 16384, 32768];

  private bool IsTagAt(long offset, ushort identifier, uint expectedLocation) {
    if (offset < 0 || offset + 16 > _len)
      return false;

    var tag = _img.Read(offset, 16);
    if (BinaryPrimitives.ReadUInt16LittleEndian(tag) != identifier)
      return false;
    if (BinaryPrimitives.ReadUInt32LittleEndian(tag.AsSpan(12)) != expectedLocation)
      return false;

    return HasTagChecksum(tag);
  }

  private static bool HasTagChecksum(ReadOnlySpan<byte> tag) {
    byte sum = 0;
    for (var i = 0; i < 16; ++i)
      if (i != 4)
        sum += tag[i];
    return sum == tag[4];
  }

  /// <summary>Whether the CRC of a descriptor fits as many of its bytes as its tag says it covers.</summary>
  private static bool HasTagCrc(ReadOnlySpan<byte> descriptor) {
    int length = BinaryPrimitives.ReadUInt16LittleEndian(descriptor[10..]);
    return length <= descriptor.Length - 16
      && (length == 0 || Crc16Ccitt.Compute(descriptor.Slice(16, length)) == BinaryPrimitives.ReadUInt16LittleEndian(descriptor[8..]));
  }

  /// <summary>
  /// What is wrong with the descriptor recorded in one block, or null: its checksum, its CRC
  /// (UDF 2.60 2.2.1.2) or the place it says it was written to (2.3.1.3).
  /// </summary>
  private string? TagFault(long offset, uint expectedLocation) {
    if (offset < 0 || offset > _len - _blockSize)
      return "lies outside the image";
    var block = _img.Read(offset, _blockSize);
    if (!HasTagChecksum(block.AsSpan(0, 16)) || !HasTagCrc(block))
      return "has a wrong checksum";
    var location = BinaryPrimitives.ReadUInt32LittleEndian(block.AsSpan(12));
    return location == expectedLocation ? null : $"was written for block {location}";
  }

  private void RequireTag(long offset, uint expectedLocation, string what, params ReadOnlySpan<ushort> identifiers) {
    if (offset >= 0 && offset <= _len - _blockSize && !identifiers.Contains(U16(offset)))
      throw new InvalidDataException($"UDF: {what} has descriptor tag {U16(offset)}, expected {identifiers[0]}.");
    if (TagFault(offset, expectedLocation) is { } fault)
      throw new InvalidDataException($"UDF: {what} {fault}.");
  }

  private long FindAnchor() {
    foreach (var blockSize in CandidateBlockSizes) {
      var totalBlocks = _len / blockSize;
      if (totalBlocks <= 256)
        continue;

      foreach (var block in new[] { 256L, totalBlocks - 1, totalBlocks - 257 }) {
        if (block < 256 || block > uint.MaxValue)
          continue;
        var offset = block * blockSize;
        if (!IsTagAt(offset, 2, (uint)block))
          continue;
        if (!SequenceDeclaresBlockSize(U32(offset + 20), U32(offset + 16), blockSize)
            && !SequenceDeclaresBlockSize(U32(offset + 28), U32(offset + 24), blockSize))
          continue;

        _blockSize = blockSize;
        return offset;
      }
    }

    throw new InvalidDataException("UDF: no Anchor Volume Descriptor Pointer found.");
  }

  private bool SequenceDeclaresBlockSize(uint location, uint byteLength, int blockSize) {
    var descriptors = Math.Min(byteLength / (uint)blockSize, 64);
    for (var i = 0u; i < descriptors; ++i) {
      var offset = ((long)location + i) * blockSize;
      if (offset < 0 || offset + 512 > _len)
        return false;

      var tag = U16(offset);
      if (tag == 6)
        return U32(offset + 212) == (uint)blockSize;
      if (tag == 8)
        return false;
    }

    return false;
  }

  private void Parse() {
    if (_len < 257L * 512)
      throw new InvalidDataException("UDF: image too small.");

    var foundNsr = false;
    for (var sector = 16L; sector < 64 && sector * SectorSize + 6 < _len; ++sector) {
      var off = sector * SectorSize;
      var id = Encoding.ASCII.GetString(_img.Read(off + 1, 5));
      if (id is "NSR02" or "NSR03")
        foundNsr = true;
      else if (id is "CD001")
        _sharesIso9660 = true;
      else if (id is not ("BEA01" or "TEA01" or "BOOT2"))
        continue;
      Claim(off, SectorSize, $"UDF VRS:{id}");
    }
    if (!foundNsr)
      throw new InvalidDataException("UDF: no NSR02/NSR03 descriptor found.");

    var avdpOff = FindAnchor();
    Claim(0, 16L * SectorSize, "UDF system area");
    var totalBlocks = _len / _blockSize;
    foreach (var block in new[] { 256L, 512L, totalBlocks - 257, totalBlocks - 1 }.Distinct())
      if (block >= 256 && IsTagAt(block * _blockSize, 2, (uint)block))
        Claim(block * _blockSize, _blockSize, "UDF AVDP");

    // The reserve sequence is a copy of the main one, there for when the main one is damaged.
    var main = ReadVolumeDescriptors(U32(avdpOff + 20), U32(avdpOff + 16), "UDF VDS");
    var reserve = ReadVolumeDescriptors(U32(avdpOff + 28), U32(avdpOff + 24), "UDF reserve VDS");
    var volume = main.IsComplete || !reserve.IsComplete ? main : reserve;
    Damage = main.Damage ?? reserve.Damage;
    if (volume.LogicalVolume < 0)
      throw new InvalidDataException(Damage is { } reason ? $"UDF: {reason}." : "UDF: no Logical Volume Descriptor found.");
    if (volume.Partitions.Count == 0)
      throw new InvalidDataException(Damage is { } reason ? $"UDF: {reason}." : "UDF: no Partition Descriptor found.");

    var lvdOffset = volume.LogicalVolume;
    if (U32(lvdOffset + 212) != (uint)_blockSize)
      throw new InvalidDataException(
        $"UDF: Logical Volume Descriptor block size {U32(lvdOffset + 212)} disagrees with anchor geometry {_blockSize}.");
    foreach (var (number, offset) in volume.Partitions)
      _partitions.Add(number, new(U32(offset + 188), U32(offset + 192), offset));

    ParsePartitionMaps(lvdOffset);
    // UDF maps LogicalVolumeContentsUse to a long_ad naming the File Set Descriptor.
    _fileSetBlock = U32(lvdOffset + 252);
    if (_partitionMapsOnly)
      return;

    ReadIntegrity(U32(lvdOffset + 436), U32(lvdOffset + 432));

    var fsdPartitionReference = U16(lvdOffset + 256);
    var fsdOffset = PartitionOffset(fsdPartitionReference, _fileSetBlock);
    RequireTag(fsdOffset, _fileSetBlock, "the File Set Descriptor", 256);
    ClaimExtent(fsdPartitionReference, _fileSetBlock, Math.Max(U32(lvdOffset + 248) & ExtentLengthMask, 1), "UDF FSD");
    if ((U32(fsdOffset + 448) & ExtentLengthMask) != 0)
      Unsupported = "it names a further file set, which is not read";

    var root = ReadLongAd(fsdOffset + 400);
    _rootBlock = root.Block;
    ReadDirectory(root, "", 0);
    ClaimHidden(ReadLongAd(fsdOffset + 464), "UDF system streams");
  }

  /// <summary>What one volume descriptor sequence says (ECMA-167 3/8.4.2): where its prevailing descriptors are.</summary>
  private sealed class VolumeDescriptors {
    public long LogicalVolume = -1;
    public readonly Dictionary<ushort, long> Partitions = [];
    public string? Damage;
    public bool IsComplete => this.LogicalVolume >= 0 && this.Partitions.Count > 0;
  }

  /// <summary>
  /// Reads a volume descriptor sequence through its pointers to further extents. Of several
  /// descriptors for the same thing the one with the highest sequence number prevails (3/8.4.3).
  /// </summary>
  private VolumeDescriptors ReadVolumeDescriptors(uint location, uint byteLength, string name) {
    var result = new VolumeDescriptors();
    var visited = new HashSet<uint>();
    while (byteLength >= _blockSize && visited.Add(location)) {
      (uint Location, uint Length) next = default;
      for (var i = 0u; i < Math.Min(byteLength / (uint)_blockSize, 256); ++i) {
        var block = location + (long)i;
        var offset = block * _blockSize;
        if (offset + _blockSize > _len) {
          result.Damage ??= $"the image ends after {_len:N0} bytes, before the volume descriptor at block {block}";
          return result;
        }
        var tag = U16(offset);
        Claim(offset, _blockSize, $"{name} tag={tag}");
        if (tag == 0)
          continue;
        if (TagFault(offset, (uint)block) is { } fault) {
          result.Damage ??= $"the volume descriptor at block {block} {fault}";
          continue;
        }
        if (tag == 8)
          break;
        if (tag == 3) {
          next = (U32(offset + 24), U32(offset + 20));
          break;
        }
        if (tag == 5) {
          var number = U16(offset + 22);
          if (!result.Partitions.TryGetValue(number, out var known) || U32(offset + 16) > U32(known + 16))
            result.Partitions[number] = offset;
        } else if (tag == 6 && (result.LogicalVolume < 0 || U32(offset + 16) > U32(result.LogicalVolume + 16)))
          result.LogicalVolume = offset;
      }
      (location, byteLength) = next;
    }
    return result;
  }

  /// <summary>Whether any partition map remaps blocks (virtual, sparable or metadata): such volumes are read-only here.</summary>
  public bool UsesRemappedPartitions => _partitionMaps.Any(m => m.Kind != PartitionKind.Physical);

  /// <summary>
  /// Decodes the Logical Volume Descriptor's partition maps (ECMA-167 3/10.7, UDF 2.60 2.2.8–2.2.10).
  /// Type 1 maps address a Partition Descriptor directly. Type 2 maps are identified by their
  /// entity identifier: "*UDF Virtual Partition" (blocks go through the VAT, write-once media),
  /// "*UDF Sparable Partition" (defective packets relocated by a sparing table, rewritable media)
  /// and "*UDF Metadata Partition" (blocks live inside the metadata file, UDF 2.50+). Their
  /// tables are loaded once all maps are known, since they live in the physical partitions.
  /// </summary>
  private void ParsePartitionMaps(long lvdOffset) {
    var mapTableLength = U32(lvdOffset + 264);
    var mapCount = U32(lvdOffset + 268);
    if (mapCount == 0)
      throw new InvalidDataException("UDF: Logical Volume Descriptor has no partition maps.");
    if (mapTableLength > _blockSize - 440)
      throw new InvalidDataException("UDF: partition map table exceeds its Logical Volume Descriptor block.");

    var start = lvdOffset + 440;
    var end = checked(start + mapTableLength);
    var pos = start;
    for (var reference = 0u; reference < mapCount; ++reference) {
      if (pos + 2 > end)
        throw new InvalidDataException("UDF: partition map table ends before NumberOfPartitionMaps entries were decoded.");
      var type = U8(pos);
      var length = U8(pos + 1);
      if (length < 2 || pos + length > end)
        throw new InvalidDataException($"UDF: partition map {reference} has invalid length {length}.");

      if (type == 1) {
        if (length != 6)
          throw new InvalidDataException($"UDF: Type 1 partition map {reference} has length {length}, expected 6.");
        var volumeSequenceNumber = U16(pos + 2);
        var partitionNumber = U16(pos + 4);
        var limitation = volumeSequenceNumber == 1
          ? null
          : $"Type 1 partition map {reference} addresses volume sequence {volumeSequenceNumber}; multi-volume UDF sets are not supported.";
        if (!_partitions.ContainsKey(partitionNumber))
          limitation = $"Type 1 partition map {reference} names missing Partition Descriptor {partitionNumber}.";
        _partitionMaps.Add(new PartitionMapInfo(PartitionKind.Physical, partitionNumber, limitation));
      } else if (type == 2 && length == 64) {
        _partitionMaps.Add(ParseType2Map(pos, reference));
      } else {
        _partitionMaps.Add(new PartitionMapInfo(PartitionKind.Physical, null, $"UDF partition map {reference} has unsupported type {type}."));
      }

      pos += length;
    }

    if (pos > end)
      throw new InvalidDataException("UDF: partition map table is truncated.");

    // Remapping tables are read through the physical maps, so they come last.
    foreach (var map in _partitionMaps)
      if (map.Limitation == null)
        LoadRemapping(map);
  }

  private PartitionMapInfo ParseType2Map(long pos, uint reference) {
    var identifier = Encoding.ASCII.GetString(_img.Read(pos + 5, 23)).TrimEnd('\0');
    var volumeSequenceNumber = U16(pos + 36);
    var partitionNumber = U16(pos + 38);
    string? limitation = null;
    if (volumeSequenceNumber != 1)
      limitation = $"Type 2 partition map {reference} addresses volume sequence {volumeSequenceNumber}; multi-volume UDF sets are not supported.";
    else if (!_partitions.ContainsKey(partitionNumber))
      limitation = $"Type 2 partition map {reference} names missing Partition Descriptor {partitionNumber}.";

    switch (identifier) {
      case "*UDF Virtual Partition":
        return new PartitionMapInfo(PartitionKind.Virtual, partitionNumber, limitation);
      case "*UDF Sparable Partition": {
        var packetLength = U16(pos + 40);
        var tableCount = U8(pos + 42);
        var tableSize = U32(pos + 44);
        var locations = new uint[Math.Min((int)tableCount, 4)];
        for (var i = 0; i < locations.Length; ++i)
          locations[i] = U32(pos + 48 + i * 4);
        if (packetLength == 0 || (packetLength & (packetLength - 1)) != 0)
          limitation ??= $"Sparable partition map {reference} has packet length {packetLength}, not a power of two.";
        return new PartitionMapInfo(PartitionKind.Sparable, partitionNumber, limitation) {
          PacketLength = packetLength, SparingTableLocations = locations, SparingTableSize = tableSize,
        };
      }
      case "*UDF Metadata Partition":
        return new PartitionMapInfo(PartitionKind.Metadata, partitionNumber, limitation) {
          MetadataFileLocation = U32(pos + 40), MetadataMirrorLocation = U32(pos + 44),
        };
      default:
        return new PartitionMapInfo(PartitionKind.Physical, null, $"UDF Type 2 partition map {reference} has unknown identifier '{identifier}'.");
    }
  }

  /// <summary>The reference of the map that records <paramref name="partitionNumber"/> physically (Type 1 or sparable).</summary>
  private ushort PhysicalReference(ushort partitionNumber) {
    for (var i = 0; i < _partitionMaps.Count; ++i) {
      var map = _partitionMaps[i];
      if (map.Kind is PartitionKind.Physical or PartitionKind.Sparable && map.PartitionNumber == partitionNumber && map.Limitation == null)
        return (ushort)i;
    }
    // A virtual or metadata map may stand alone over its partition: address it directly.
    return ushort.MaxValue;
  }

  private void LoadRemapping(PartitionMapInfo map) {
    try {
      switch (map.Kind) {
        case PartitionKind.Sparable:
          LoadSparingTable(map);
          break;
        case PartitionKind.Virtual:
          map.Vat = LoadVat(map.PartitionNumber!.Value);
          break;
        case PartitionKind.Metadata:
          map.MetadataRuns = LoadMetadataFile(map);
          break;
      }
    } catch (Exception e) when (e is InvalidDataException or NotSupportedException or OverflowException) {
      map.Limitation = e.Message;
    }
  }

  /// <summary>
  /// Reads the sparing table (UDF 2.60 2.2.12): a tag, "*UDF Sparing Table", then map entries of
  /// (original packet LBN within the partition, mapped absolute sector). Free (0xFFFFFFF0) and
  /// defective (0xFFFFFFF1) entries map nothing. The first copy that reads cleanly is used.
  /// </summary>
  private void LoadSparingTable(PartitionMapInfo map) {
    foreach (var location in map.SparingTableLocations) {
      var offset = (long)location * _blockSize;
      if (offset < 0 || offset + 56 > _len)
        continue;
      var id = Encoding.ASCII.GetString(_img.Read(offset + 17, 18));
      if (id != "*UDF Sparing Table")
        continue;
      var entries = U16(offset + 48);
      if (56L + entries * 8L > Math.Max(map.SparingTableSize, 56) || offset + 56 + entries * 8L > _len)
        continue;
      var table = new Dictionary<uint, uint>();
      for (var i = 0; i < entries; ++i) {
        var original = U32(offset + 56 + i * 8);
        var mapped = U32(offset + 60 + i * 8);
        if (original < 0xFFFFFFF0)
          table[original] = mapped;
      }
      map.Sparing = table;
      return;
    }
    throw new InvalidDataException("UDF: no readable sparing table for the sparable partition.");
  }

  /// <summary>
  /// Finds and reads the Virtual Allocation Table (UDF 2.60 2.2.11): its File Entry is the last
  /// one recorded, so the last blocks of the image are tried. A UDF 2.00+ VAT is a file of type
  /// 248 with a header; a 1.50 VAT ends with "*UDF Virtual Alloc Tbl" and the previous VAT ICB.
  /// </summary>
  private uint[] LoadVat(ushort partitionNumber) {
    var physical = PhysicalReference(partitionNumber);
    var partition = _partitions[partitionNumber];
    var lastBlock = _len / _blockSize - 1;
    for (var absolute = lastBlock; absolute >= Math.Max(partition.StartBlock, lastBlock - 7); --absolute) {
      var offset = absolute * _blockSize;
      var tag = U16(offset);
      if (tag is not (261 or 266) || !IsTagAt(offset, tag, (uint)(absolute - partition.StartBlock)))
        continue;
      var fileType = U8(offset + 27);
      var size = U64(offset + 56);
      if (size > 64L * 1024 * 1024)
        continue;
      byte[] data;
      try {
        data = ReadData(ReadEntryHeader(offset, physical, (uint)(absolute - partition.StartBlock)), "the VAT");
      } catch (InvalidDataException) {
        continue;
      }
      if (fileType == 248 && data.Length >= 152) {
        int headerLength = BinaryPrimitives.ReadUInt16LittleEndian(data);
        if (headerLength < 152 || headerLength > data.Length)
          continue;
        return ToEntries(data.AsSpan(headerLength));
      }
      if (fileType == 0 && data.Length >= 36
          && Encoding.ASCII.GetString(data, data.Length - 35, 22) == "*UDF Virtual Alloc Tbl")
        return ToEntries(data.AsSpan(0, data.Length - 36));
    }
    throw new InvalidDataException("UDF: the Virtual Allocation Table was not found at the end of the image.");

    static uint[] ToEntries(ReadOnlySpan<byte> bytes) {
      var entries = new uint[bytes.Length / 4];
      for (var i = 0; i < entries.Length; ++i)
        entries[i] = BinaryPrimitives.ReadUInt32LittleEndian(bytes[(i * 4)..]);
      return entries;
    }
  }

  /// <summary>
  /// Reads the metadata file's extents (UDF 2.60 2.2.13): the metadata partition's blocks are the
  /// bytes of that file, which lies in the physical partition. The mirror is used when the main
  /// copy cannot be read.
  /// </summary>
  private List<(long Logical, long Length, long Physical)> LoadMetadataFile(PartitionMapInfo map) {
    var physical = PhysicalReference(map.PartitionNumber!.Value);
    if (physical == ushort.MaxValue)
      throw new InvalidDataException("UDF: the metadata partition has no physical partition map beneath it.");
    Exception? last = null;
    foreach (var location in new[] { map.MetadataFileLocation, map.MetadataMirrorLocation }) {
      try {
        var feOffset = PartitionOffset(physical, location);
        RequireTag(feOffset, location, "the metadata file", 261, 266);
        if (U8(feOffset + 27) is not (250 or 251))
          throw new InvalidDataException("UDF: the metadata file location does not hold a metadata file.");
        var layout = GetFileDataLayout(ReadEntryHeader(feOffset, physical, location), null);
        if (layout.Limitation is { } limitation)
          throw new InvalidDataException(limitation);
        var runs = new List<(long, long, long)>();
        foreach (var segment in layout.Segments)
          if (!segment.ZeroFill)
            runs.Add((segment.LogicalOffset, segment.Length, segment.PhysicalOffset));
        return runs;
      } catch (Exception e) when (e is InvalidDataException or NotSupportedException or OverflowException) {
        last = e;
      }
    }
    throw new InvalidDataException("UDF: neither the metadata file nor its mirror can be read: " + last?.Message);
  }

  /// <summary>Translates one logical block of a partition reference to its absolute byte offset.</summary>
  private long PartitionOffset(ushort partitionReference, long lbn) {
    if (partitionReference >= _partitionMaps.Count)
      throw new InvalidDataException($"UDF: partition reference {partitionReference} is outside the Logical Volume Descriptor map table.");
    if (lbn < 0)
      throw new InvalidDataException("UDF: negative logical block number.");

    var map = _partitionMaps[partitionReference];
    if (map.Limitation is { } limitation)
      throw new NotSupportedException(limitation);
    if (map.PartitionNumber is not { } number || !_partitions.TryGetValue(number, out var partition))
      throw new InvalidDataException($"UDF: partition reference {partitionReference} cannot be resolved.");

    switch (map.Kind) {
      case PartitionKind.Virtual: {
        var vat = map.Vat ?? throw new InvalidDataException("UDF: the virtual partition has no allocation table.");
        if (lbn >= vat.Length || vat[lbn] == 0xFFFFFFFF)
          throw new InvalidDataException($"UDF: virtual block {lbn} is not allocated in the VAT.");
        var physical = PhysicalReference(number);
        return physical == ushort.MaxValue
          ? checked(((long)partition.StartBlock + vat[lbn]) * _blockSize)
          : PartitionOffset(physical, vat[lbn]);
      }
      case PartitionKind.Metadata: {
        var position = checked(lbn * _blockSize);
        foreach (var (logical, length, physicalOffset) in map.MetadataRuns!)
          if (position >= logical && position < logical + length)
            return physicalOffset + (position - logical);
        throw new InvalidDataException($"UDF: metadata block {lbn} lies outside the metadata file.");
      }
    }

    if ((ulong)lbn >= partition.BlockCount)
      throw new InvalidDataException(
        $"UDF: logical block {lbn} lies outside partition reference {partitionReference} ({partition.BlockCount} blocks). ");
    if (map.Kind == PartitionKind.Sparable && map.Sparing is { Count: > 0 } sparing) {
      var packet = (uint)(lbn & ~(map.PacketLength - 1L));
      if (sparing.TryGetValue(packet, out var mapped))
        return checked(((long)mapped + (lbn - packet)) * _blockSize);
    }
    return checked(((long)partition.StartBlock + lbn) * _blockSize);
  }

  /// <summary>
  /// Maps a byte range of a partition to absolute image ranges. A plain partition gives one
  /// range; remapped ones are walked block by block and contiguous blocks merged.
  /// </summary>
  private bool TryPartitionRange(
      ushort partitionReference,
      uint block,
      long length,
      out List<(long Offset, long Length)> runs,
      out string? limitation) {
    runs = [];
    limitation = null;
    try {
      if (partitionReference >= _partitionMaps.Count) {
        limitation = $"UDF partition reference {partitionReference} is outside the Logical Volume Descriptor map table.";
        return false;
      }
      var map = _partitionMaps[partitionReference];
      if (map.Limitation is { } mapLimitation) {
        limitation = mapLimitation;
        return false;
      }
      if (map.PartitionNumber is not { } number || !_partitions.TryGetValue(number, out var partition)) {
        limitation = $"UDF partition reference {partitionReference} cannot be resolved.";
        return false;
      }
      if (length < 0) {
        limitation = $"UDF extent [{block}, {length} bytes] has a negative length.";
        return false;
      }

      if (map.Kind == PartitionKind.Physical) {
        var partitionBytes = checked((long)partition.BlockCount * _blockSize);
        var relative = checked((long)block * _blockSize);
        if (relative > partitionBytes || length > partitionBytes - relative) {
          limitation = $"UDF extent [{block}, +{length} bytes] lies outside partition reference {partitionReference}.";
          return false;
        }
        var physicalOffset = checked((long)partition.StartBlock * _blockSize + relative);
        if (physicalOffset > _len || length > _len - physicalOffset) {
          limitation = "UDF recorded extent lies outside the backing image.";
          return false;
        }
        runs.Add((physicalOffset, length));
        return true;
      }

      for (long done = 0, lbn = block; done < length; ++lbn) {
        var take = Math.Min(_blockSize, length - done);
        var offset = PartitionOffset(partitionReference, lbn);
        if (offset < 0 || offset > _len - take) {
          limitation = "UDF recorded extent lies outside the backing image.";
          return false;
        }
        if (runs.Count > 0 && runs[^1].Offset + runs[^1].Length == offset)
          runs[^1] = (runs[^1].Offset, runs[^1].Length + take);
        else
          runs.Add((offset, take));
        done += take;
      }
      return true;
    } catch (Exception e) when (e is OverflowException or InvalidDataException or NotSupportedException) {
      limitation = e is OverflowException ? "UDF extent address overflows the image address space." : e.Message;
      return false;
    }
  }

  /// <summary>Where an ICB is, as a long_ad names it (ECMA-167 4/14.14.2).</summary>
  private readonly record struct IcbAddress(uint Length, uint Block, ushort PartitionReference);

  private IcbAddress ReadLongAd(long offset) => new(U32(offset) & ExtentLengthMask, U32(offset + 4), U16(offset + 8));

  /// <summary>The fields of a File Entry (tag 261) or Extended File Entry (tag 266) that are the same in both.</summary>
  private readonly record struct EntryHeader(
    long Offset, IcbAddress Icb, byte FileType, int DescriptorType, long Size,
    long DescriptorsAt, int DescriptorsLength, IcbAddress Attributes, IcbAddress Streams, bool IsPlain);

  private EntryHeader ReadEntryHeader(long offset, ushort partitionReference, uint block) {
    var extended = U16(offset) == 266;
    var headerLength = extended ? 216 : 176;
    long attributesLength = U32(offset + headerLength - 8);
    long descriptorsLength = U32(offset + headerLength - 4);
    if (headerLength + attributesLength + descriptorsLength > _blockSize)
      throw new InvalidDataException($"UDF: the File Entry at block {block} is longer than its block.");
    var size = U64(offset + 56);
    if (size > long.MaxValue)
      throw new InvalidDataException("UDF: file information length exceeds supported signed range.");
    var descriptorType = U16(offset + 34) & 0x07;
    var attributes = ReadLongAd(offset + (extended ? 136 : 112));
    return new(offset, new((uint)_blockSize, block, partitionReference), U8(offset + 27), descriptorType, (long)size,
      offset + headerLength + attributesLength, (int)descriptorsLength, attributes,
      extended ? ReadLongAd(offset + 152) : default,
      !extended && attributesLength == 0 && attributes.Length == 0 && descriptorType == 0 && U16(offset + 20) == 4);
  }

  /// <summary>
  /// Finds the entry an ICB holds and claims the blocks passed on the way. Strategy 4 records one
  /// entry; strategy 4096 (UDF 2.60 6.6) records an entry and behind it, once the file has been
  /// written again, an Indirect Entry naming the ICB with the newer one.
  /// </summary>
  private EntryHeader OpenIcb(IcbAddress icb, string what, string claimName, bool isDirectory) {
    var visited = new HashSet<(ushort, uint)>();
    while (true) {
      if (!visited.Add((icb.PartitionReference, icb.Block)))
        throw new InvalidDataException($"UDF: the ICBs of {what} form a cycle.");
      var offset = PartitionOffset(icb.PartitionReference, icb.Block);
      RequireTag(offset, icb.Block, what, 261, 266);
      ClaimExtent(icb.PartitionReference, icb.Block, Math.Max(icb.Length, 1), claimName, isDirectory);
      if (U16(offset + 20) == 4096 && icb.Length >= 2L * _blockSize) {
        var next = PartitionOffset(icb.PartitionReference, icb.Block + 1L);
        if (U16(next) == 259) {
          RequireTag(next, icb.Block + 1, $"the Indirect Entry of {what}", 259);
          icb = ReadLongAd(next + 36);
          continue;
        }
      }
      return ReadEntryHeader(offset, icb.PartitionReference, icb.Block);
    }
  }

  /// <summary>
  /// Lists a directory and all below it. What cannot be read is noted in <see cref="Damage"/> or
  /// <see cref="Unsupported"/> and left out; only an unreadable root ends the reading.
  /// </summary>
  private void ReadDirectory(IcbAddress icb, string basePath, int depth) {
    var what = $"the folder '/{basePath}'";
    if (depth > MaxDirectoryDepth)
      throw new NotSupportedException($"UDF: {what} is nested deeper than {MaxDirectoryDepth} folders.");
    if (!_visitedDirectories.Add((icb.PartitionReference, icb.Block)))
      throw new InvalidDataException($"UDF: {what} contains itself or has two names.");

    var isRoot = depth == 0;
    var header = OpenIcb(icb, what, isRoot ? "UDF root FE" : $"FE:{basePath}", isDirectory: true);
    if (header.FileType != 4)
      throw new InvalidDataException($"UDF: {what} has file type {header.FileType}, expected 4.");
    _isPlain &= header.IsPlain;
    ClaimHidden(header.Attributes, $"EA:{basePath}");
    ClaimHidden(header.Streams, $"Streams:{basePath}");

    foreach (var identifier in ReadIdentifiers(ReadData(header, what, isRoot ? "UDF root FID data" : $"FID:{basePath}"), what)) {
      if (identifier.Name.Length == 0)
        continue;
      var path = isRoot ? identifier.Name : $"{basePath}/{identifier.Name}";
      if (!identifier.IsDirectory) {
        _entries.Add(ReadFile(identifier.Icb, path));
        continue;
      }
      _entries.Add(new UdfEntry { Name = path, IsDirectory = true });
      Attempt(() => ReadDirectory(identifier.Icb, path, depth + 1));
    }
  }

  private void Attempt(Action read) {
    try {
      read();
    } catch (NotSupportedException e) {
      Unsupported ??= Reason(e);
    } catch (Exception e) when (e is InvalidDataException or OverflowException) {
      Damage ??= Reason(e);
    }
  }

  private static string Reason(Exception e) {
    var text = e.Message.StartsWith("UDF: ", StringComparison.Ordinal) ? e.Message[5..] : e.Message;
    return text.TrimEnd('.', ' ');
  }

  private UdfEntry ReadFile(IcbAddress icb, string path) {
    var what = $"'{path}'";
    EntryHeader header;
    try {
      header = OpenIcb(icb, what, $"FE:{path}", isDirectory: false);
    } catch (Exception e) when (e is InvalidDataException or NotSupportedException or OverflowException) {
      return new() { Name = path, MountLimitation = Reason(e), IsDamaged = e is not NotSupportedException };
    }

    // A second name of the same file adds neither blocks nor streams.
    var isFirstName = _visitedFiles.Add((icb.PartitionReference, icb.Block));
    _isPlain &= header.IsPlain && isFirstName;
    if (isFirstName) {
      ClaimHidden(header.Attributes, $"EA:{path}");
      ClaimHidden(header.Streams, $"Streams:{path}");
    }
    var layout = GetFileDataLayout(header, isFirstName ? path : null);
    string? target = null;
    if (header.FileType == 12 && layout.Limitation is null)
      try {
        target = DecodePath(ReadData(header, what), what);
      } catch (InvalidDataException e) {
        layout = new(layout.Segments, Reason(e));
      }

    return new() {
      Name = path,
      Size = target is null ? header.Size : Encoding.UTF8.GetByteCount(target),
      DataOffset = layout.Segments is [{ ZeroFill: false } only] ? only.PhysicalOffset : 0,
      DataLength = header.Size,
      DataSegments = layout.Segments,
      MountLimitation = layout.Limitation,
      IsDamaged = layout is { Limitation: not null, IsDamaged: true },
      LinkTarget = target,
    };
  }

  /// <summary>The target of a symbolic link, from its path components (ECMA-167 4/14.16.1).</summary>
  private static string DecodePath(byte[] components, string what) {
    var path = new StringBuilder();
    for (var pos = 0; pos < components.Length;) {
      var length = pos + 4 <= components.Length ? components[pos + 1] : 0;
      if (pos + 4 + length > components.Length)
        throw new InvalidDataException($"UDF: the target of the link {what} is cut short.");
      switch (components[pos]) {
        case 1 or 2:
          path.Clear().Append('/');
          break;
        case 3:
          path.Append("../");
          break;
        case 4:
          path.Append("./");
          break;
        case 5:
          path.Append(OstaCompressedUnicode.Decode(components.AsSpan(pos + 4, length))).Append('/');
          break;
        default:
          throw new InvalidDataException($"UDF: the target of the link {what} has a component of unknown type {components[pos]}.");
      }
      pos += 4 + length;
    }
    return path.Length > 1 && path[^1] == '/' ? path.ToString(0, path.Length - 1) : path.ToString();
  }

  private readonly record struct FileIdentifier(string Name, bool IsDirectory, IcbAddress Icb);

  /// <summary>
  /// The File Identifier Descriptors of a directory, without its parent and deleted ones. They
  /// follow each other without a gap. Volumes of early versions of this library fill a block up
  /// with zeros; any other gap is damage, and reading goes on at the next sound descriptor.
  /// </summary>
  private IEnumerable<FileIdentifier> ReadIdentifiers(byte[] data, string what) {
    for (var pos = 0; pos + 38 <= data.Length;) {
      var length = IdentifierLength(data, pos);
      if (length == 0) {
        var gap = pos;
        do
          pos += 4;
        while (pos + 38 <= data.Length && IdentifierLength(data, pos) == 0);
        if (pos + 38 > data.Length)
          pos = data.Length;
        var isFill = gap % _blockSize != 0 && (pos % _blockSize == 0 || pos == data.Length) && pos - gap < _blockSize
          && !data.AsSpan(gap, pos - gap).ContainsAnyExcept((byte)0);
        if (!isFill)
          Damage ??= $"{what} has unreadable entries";
        continue;
      }

      var flags = data[pos + 18];
      if ((flags & 0x0C) == 0) {
        int implementationUse = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(pos + 36));
        var name = data[pos + 19] == 0 ? "" : OstaCompressedUnicode.Decode(data.AsSpan(pos + 38 + implementationUse, data[pos + 19]));
        if (name.Length == 0)
          Damage ??= $"{what} has an entry without a name";
        if (!HasTagCrc(data.AsSpan(pos, length)))
          Damage ??= $"the entry '{name}' of {what} has a wrong checksum, so its name or its content may be wrong";
        yield return new(name, (flags & 0x02) != 0, new(
          BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pos + 20)) & ExtentLengthMask,
          BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pos + 24)),
          BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(pos + 28))));
      }
      pos += length;
    }
  }

  /// <summary>Length of the File Identifier Descriptor at <paramref name="pos"/>, or 0 when there is none that is sound.</summary>
  private static int IdentifierLength(byte[] data, int pos) {
    if (BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(pos)) != 257 || !HasTagChecksum(data.AsSpan(pos, 16)))
      return 0;
    var length = (38 + BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(pos + 36)) + data[pos + 19] + 3) & ~3;
    return pos + length <= data.Length ? length : 0;
  }

  /// <summary>
  /// Claims the blocks of a file nobody lists: extended attributes, or a stream directory with its
  /// streams (ECMA-167 4/9.1, 4/9.2). They are kept, but not shown.
  /// </summary>
  private void ClaimHidden(IcbAddress icb, string name) {
    if (icb.Length == 0 || !_visitedFiles.Add((icb.PartitionReference, icb.Block)))
      return;
    _isPlain = false;
    Attempt(() => {
      var what = $"the hidden file '{name}'";
      var header = OpenIcb(icb, what, name, isDirectory: false);
      if (header.FileType == 13)
        foreach (var identifier in ReadIdentifiers(ReadData(header, what, name), what))
          ClaimHidden(identifier.Icb, $"{name}:{identifier.Name}");
      else if (GetFileDataLayout(header, name) is { Limitation: { } limitation } layout)
        throw layout.IsDamaged ? new InvalidDataException($"UDF: {what}: {limitation}") : new NotSupportedException($"UDF: {what}: {limitation}");
    });
  }

  private readonly record struct AllocationDescriptor(int ExtentType, long Length, uint Block, ushort PartitionReference);

  /// <summary>
  /// The allocation descriptors of a field, through all continuation extents. A length of zero
  /// ends them (ECMA-167 4/12). With <paramref name="claimName"/> the blocks that hold
  /// continued descriptors are claimed.
  /// </summary>
  private IEnumerable<AllocationDescriptor> EnumerateAllocationDescriptors(
      ushort containingPartitionReference, long adStart, int lAd, int adType, string? claimName) {
    var stride = adType == 0 ? 8 : 16;
    var visited = new HashSet<(ushort PartitionReference, uint Block)>();
    var pos = adStart;
    var end = checked(adStart + lAd);

    while (true) {
      (ushort PartitionReference, uint Block)? continuation = null;
      while (pos + stride <= end) {
        var raw = U32(pos);
        var extentType = (int)(raw >> ExtentTypeShift);
        var length = (long)(raw & ExtentLengthMask);
        var block = U32(pos + 4);
        var partitionReference = adType == 1 ? U16(pos + 8) : containingPartitionReference;
        pos += stride;

        if (length == 0)
          yield break;
        if (extentType == 3) {
          if (claimName is not null)
            ClaimExtent(partitionReference, block, length, claimName);
          continuation = (partitionReference, block);
          break;
        }
        yield return new(extentType, length, block, partitionReference);
      }

      if (continuation is not { } next)
        yield break;
      _isPlain = false;
      if (!visited.Add(next))
        throw new InvalidDataException("UDF: allocation-descriptor continuation chain contains a cycle.");

      var nextOffset = PartitionOffset(next.PartitionReference, next.Block);
      RequireTag(nextOffset, next.Block, "the Allocation Extent Descriptor", 258);
      var nextLength = U32(nextOffset + 20);
      if (nextLength > _blockSize - 24)
        throw new InvalidDataException("UDF: an Allocation Extent Descriptor is longer than its block.");
      containingPartitionReference = next.PartitionReference;
      pos = nextOffset + 24;
      end = pos + nextLength;
    }
  }

  /// <summary>Resolves where a file's bytes are; with <paramref name="claimName"/> its blocks are claimed under that name.</summary>
  private UdfFileDataLayout GetFileDataLayout(EntryHeader header, string? claimName, bool isDirectory = false) {
    if (header.DescriptorType == 3)
      return header.DescriptorsLength < header.Size
        ? new([], "UDF embedded file body is shorter than its information length.")
        : new(header.Size == 0 ? [] : [new(0, header.Size, header.DescriptorsAt, ZeroFill: false)], null);
    if (header.DescriptorType is not (0 or 1))
      return new([], $"UDF allocation descriptor type {header.DescriptorType} is not supported.", IsDamaged: false);

    var segments = new List<UdfDataSegment>();
    var claimed = new List<(long Offset, long Length)>();
    long logicalOffset = 0;
    string? limitation = null;
    var isDamaged = true;
    try {
      foreach (var ad in EnumerateAllocationDescriptors(header.Icb.PartitionReference, header.DescriptorsAt,
                 header.DescriptorsLength, header.DescriptorType, claimName)) {
        // Allocated blocks behind the end belong to the file too, but hold none of its bytes.
        var logicalLength = Math.Min(ad.Length, header.Size - logicalOffset);
        List<(long Offset, long Length)> runs = [];
        if (ad.ExtentType != 2 && !TryPartitionRange(ad.PartitionReference, ad.Block, ad.Length, out runs, out limitation)) {
          isDamaged = ad.PartitionReference >= _partitionMaps.Count || _partitionMaps[ad.PartitionReference].Limitation is null;
          break;
        }
        foreach (var run in runs)
          if (claimed.Count > 0 && claimed[^1].Offset + claimed[^1].Length == run.Offset)
            claimed[^1] = (claimed[^1].Offset, claimed[^1].Length + run.Length);
          else
            claimed.Add(run);

        if (ad.ExtentType != 0) {
          if (logicalLength > 0)
            segments.Add(new(logicalOffset, logicalLength, 0, ZeroFill: true));
          logicalOffset += logicalLength;
          continue;
        }
        foreach (var (physicalOffset, runLength) in runs) {
          var take = Math.Min(runLength, header.Size - logicalOffset);
          if (take <= 0)
            break;
          segments.Add(new(logicalOffset, take, physicalOffset, ZeroFill: false));
          logicalOffset += take;
        }
      }
    } catch (Exception e) when (e is InvalidDataException or NotSupportedException or OverflowException) {
      limitation = e.Message;
      isDamaged = e is not NotSupportedException;
    }

    if (claimName is not null)
      foreach (var (offset, length) in claimed)
        Claim(offset, length, claimName, DefragBlockKind.Used, isDirectory);

    // Say both what went wrong and how much of the file it costs: the cause alone
    // does not tell a caller whether anything is still addressable.
    if (logicalOffset != header.Size)
      limitation = $"{limitation} UDF allocation descriptors cover {logicalOffset} of {header.Size} logical file bytes.".TrimStart();
    return new(segments, limitation, isDamaged);
  }

  /// <summary>The bytes of a directory, a link or a system file.</summary>
  private byte[] ReadData(EntryHeader header, string what, string? claimName = null) {
    if (header.Size > 1 << 30)
      throw new NotSupportedException($"UDF: {what} is larger than a gigabyte.");
    var layout = GetFileDataLayout(header, claimName, isDirectory: header.FileType == 4);
    if (layout.Limitation is { } limitation)
      throw layout.IsDamaged ? new InvalidDataException($"UDF: {what}: {limitation}") : new NotSupportedException($"UDF: {what}: {limitation}");
    var data = new byte[header.Size];
    foreach (var segment in layout.Segments)
      if (!segment.ZeroFill)
        _img.Read(segment.PhysicalOffset, (int)segment.Length).CopyTo(data, segment.LogicalOffset);
    return data;
  }

  /// <summary>Throws when the bytes of <paramref name="entry"/> cannot all be read.</summary>
  internal static void EnsureReadable(UdfEntry entry) {
    if (entry.MountLimitation is not { } limitation)
      return;
    var message = $"UDF: '{entry.Name}' cannot be read: {limitation}";
    throw entry.IsDamaged ? new InvalidDataException(message) : new NotSupportedException(message);
  }

  /// <summary>Decodes the supplied entry into one byte array.</summary>
  public byte[] Extract(UdfEntry entry) {
    ArgumentNullException.ThrowIfNull(entry);
    if (entry.IsDirectory)
      return [];
    if (entry.Size > Array.MaxLength)
      throw new IOException($"UDF: '{entry.Name}' is {entry.Size:N0} bytes, past the array limit; use ExtractTo.");

    using var output = new MemoryStream(checked((int)entry.Size));
    ExtractTo(entry, output);
    return output.ToArray();
  }

  /// <summary>Writes <paramref name="entry" />'s logical bytes into <paramref name="destination" />.</summary>
  public long ExtractTo(UdfEntry entry, Stream destination) {
    ArgumentNullException.ThrowIfNull(entry);
    ArgumentNullException.ThrowIfNull(destination);
    if (entry.IsDirectory)
      return 0;
    EnsureReadable(entry);
    if (entry.LinkTarget is { } target) {
      var bytes = Encoding.UTF8.GetBytes(target);
      destination.Write(bytes);
      return bytes.Length;
    }

    var zeroBuffer = new byte[64 * 1024];
    long written = 0;
    foreach (var segment in entry.DataSegments) {
      if (segment.LogicalOffset != written)
        throw new InvalidDataException($"UDF: '{entry.Name}' has a discontinuous logical segment map.");

      if (segment.ZeroFill) {
        var remaining = segment.Length;
        while (remaining > 0) {
          var chunk = checked((int)Math.Min(zeroBuffer.Length, remaining));
          destination.Write(zeroBuffer, 0, chunk);
          remaining -= chunk;
        }
      } else {
        if (segment.PhysicalOffset < 0 || segment.PhysicalOffset > _len - segment.Length)
          throw new InvalidDataException($"UDF: '{entry.Name}' has an extent outside the backing image.");
        _img.CopyTo(segment.PhysicalOffset, destination, segment.Length);
      }
      written += segment.Length;
    }

    if (written != entry.Size)
      throw new InvalidDataException($"UDF: '{entry.Name}' segment map produced {written} of {entry.Size} bytes.");
    return written;
  }

  /// <summary>Releases resources held by this instance.</summary>
  public void Dispose() => _img.Dispose();

  private readonly record struct PartitionDescriptorInfo(uint StartBlock, uint BlockCount, long DescriptorOffset);

  private enum PartitionKind { Physical, Virtual, Sparable, Metadata }

  /// <summary>One partition map and, for the remapping kinds, the table it maps through.</summary>
  private sealed class PartitionMapInfo(PartitionKind kind, ushort? partitionNumber, string? limitation) {
    public PartitionKind Kind { get; } = kind;
    public ushort? PartitionNumber { get; } = partitionNumber;
    public string? Limitation { get; set; } = limitation;
    public int PacketLength { get; init; }
    public uint[] SparingTableLocations { get; init; } = [];
    public uint SparingTableSize { get; init; }
    public uint MetadataFileLocation { get; init; }
    public uint MetadataMirrorLocation { get; init; }
    public Dictionary<uint, uint>? Sparing { get; set; }
    public uint[]? Vat { get; set; }
    public List<(long Logical, long Length, long Physical)>? MetadataRuns { get; set; }
  }

  /// <summary>Where a file's bytes are, why they cannot all be read, and whether that is damage or a missing feature.</summary>
  private sealed record UdfFileDataLayout(
    IReadOnlyList<UdfDataSegment> Segments,
    string? Limitation,
    bool IsDamaged = true
  );
}
