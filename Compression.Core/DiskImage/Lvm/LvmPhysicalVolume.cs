using System.Buffers.Binary;
using System.Text;
using Compression.Core.Checksums;

namespace Compression.Core.DiskImage.Lvm;

/// <summary>
/// An LVM2 physical volume: the label in one of the first four sectors, the PV header behind it and
/// the newest metadata text found in the volume's metadata areas.
/// </summary>
/// <remarks>Layout: <c>docs/LVM2-ON-DISK.md</c>.</remarks>
public sealed class LvmPhysicalVolume {
  private const int SectorSize = 512;
  private const int LabelSectors = 4;
  private const int UuidLength = 32;

  /// <summary>Bound on one metadata text, so a damaged header cannot ask for the whole disk.</summary>
  private const long MaxTextBytes = 128L << 20;

  private static ReadOnlySpan<byte> LabelId => "LABELONE"u8;
  private static ReadOnlySpan<byte> LabelType => "LVM2 001"u8;
  private static ReadOnlySpan<byte> AreaMagic => " LVM2 x[5A%r0N*>"u8;

  private LvmPhysicalVolume(Stream stream, string uuid) {
    this.Stream = stream;
    this.Uuid = uuid;
  }

  /// <summary>The bytes of the volume.</summary>
  public Stream Stream { get; }

  /// <summary>The 32-character UUID, without dashes.</summary>
  public string Uuid { get; }

  /// <summary>The newest intact metadata text on this volume, or null when it carries none.</summary>
  public string? MetadataText { get; private set; }

  internal LvmConfigSection? Metadata { get; private set; }

  /// <summary>Whether the stream starts with an intact LVM2 label. The position is preserved.</summary>
  public static bool IsPresent(Stream stream) {
    ArgumentNullException.ThrowIfNull(stream);
    var saved = stream.Position;
    try {
      return FindLabel(stream) is not null;
    } finally {
      stream.Position = saved;
    }
  }

  /// <summary>Reads label, header and metadata; null when the stream holds no LVM2 label.</summary>
  public static LvmPhysicalVolume? Read(Stream stream) {
    ArgumentNullException.ThrowIfNull(stream);
    if (FindLabel(stream) is not { } sector)
      return null;

    var offset = (int)BinaryPrimitives.ReadUInt32LittleEndian(sector.AsSpan(20));
    var header = sector.AsSpan(offset);
    var result = new LvmPhysicalVolume(stream, Encoding.ASCII.GetString(header[..UuidLength]));

    // Two lists of (offset, size) pairs, each ended by a zero offset: data areas, metadata areas.
    var list = 0;
    for (var at = UuidLength + 8; at + 16 <= header.Length && list < 2; at += 16) {
      var start = BinaryPrimitives.ReadUInt64LittleEndian(header[at..]);
      if (start == 0)
        ++list;
      else if (list == 1)
        result.ReadArea(start);
    }
    return result;
  }

  private static byte[]? FindLabel(Stream stream) {
    if (!stream.CanSeek)
      return null;
    var head = new byte[SectorSize * LabelSectors];
    stream.Position = 0;
    var read = stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
    for (var i = 0; i < read / SectorSize; ++i) {
      var sector = head.AsSpan(i * SectorSize, SectorSize);
      if (!sector.StartsWith(LabelId) || !sector.Slice(24, 8).SequenceEqual(LabelType))
        continue;
      if (BinaryPrimitives.ReadUInt64LittleEndian(sector[8..]) != (ulong)i)
        continue;
      if (BinaryPrimitives.ReadUInt32LittleEndian(sector[16..]) != Checksum(sector[20..]))
        continue;
      if (BinaryPrimitives.ReadUInt32LittleEndian(sector[20..]) is < 32 or > SectorSize - UuidLength - 8)
        continue;
      return sector.ToArray();
    }
    return null;
  }

  /// <summary>Takes the area's committed text when it is intact and newer than what is known.</summary>
  private void ReadArea(ulong start) {
    var stream = this.Stream;
    if (start > (ulong)Math.Max(0, stream.Length - SectorSize))
      return;

    var header = new byte[SectorSize];
    stream.Position = (long)start;
    stream.ReadExactly(header);
    if (BinaryPrimitives.ReadUInt32LittleEndian(header) != Checksum(header.AsSpan(4))
        || !header.AsSpan(4, 16).SequenceEqual(AreaMagic)
        || BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(20)) != 1
        || BinaryPrimitives.ReadUInt64LittleEndian(header.AsSpan(24)) != start)
      return;

    var areaSize = BinaryPrimitives.ReadUInt64LittleEndian(header.AsSpan(32));
    var offset = BinaryPrimitives.ReadUInt64LittleEndian(header.AsSpan(40));
    var size = BinaryPrimitives.ReadUInt64LittleEndian(header.AsSpan(48));
    var crc = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(56));
    var ignored = (BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(60)) & 1) != 0;
    if (ignored || areaSize > (ulong)stream.Length - start || areaSize < SectorSize
        || offset < SectorSize || offset >= areaSize || size == 0 || size > areaSize - SectorSize || size > MaxTextBytes)
      return;

    // The text area is circular: what does not fit behind the offset continues after the header.
    var text = new byte[size];
    var first = (int)Math.Min(size, areaSize - offset);
    stream.Position = (long)(start + offset);
    stream.ReadExactly(text, 0, first);
    stream.Position = (long)start + SectorSize;
    stream.ReadExactly(text, first, text.Length - first);
    if (Checksum(text) != crc)
      return;

    var decoded = Encoding.UTF8.GetString(text).TrimEnd('\0');
    var group = LvmVolumeGroup.GroupSection(LvmConfigSection.Parse(decoded)).Value;
    if (this.Metadata is { } known && known.Number("seqno", 0) >= group.Number("seqno", 0))
      return;
    this.Metadata = group;
    this.MetadataText = decoded;
  }

  /// <summary>
  /// lvm2's CRC-32: the usual reflected polynomial, started at <c>0xF597A6CF</c> and not inverted at
  /// the end. The four bytes put in front take the standard CRC register from its own start value
  /// to that one.
  /// </summary>
  internal static uint Checksum(ReadOnlySpan<byte> data) {
    var crc = new Crc32();
    crc.Update([0x2D, 0x7D, 0x2C, 0x51]);
    crc.Update(data);
    return ~crc.Value;
  }
}
