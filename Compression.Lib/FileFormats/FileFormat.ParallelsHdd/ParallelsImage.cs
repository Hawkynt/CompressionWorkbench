using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace FileFormat.ParallelsHdd;

/// <summary>
/// The header and block allocation table (BAT) of a Parallels expandable image, checked against
/// QEMU's <c>docs/interop/parallels.rst</c>. All numbers are little-endian.
/// </summary>
/// <remarks>
/// A header or BAT the guest disk cannot be mapped with is refused; defects that leave the
/// mapping usable are reported by <see cref="Damage"/>.
/// </remarks>
internal sealed class ParallelsImage {
  internal const int SectorSize = 512;
  private const int HeaderSize = 64;
  private const uint SupportedVersion = 2;
  private const uint InUseMark = 0x746F6E59;
  private const long MaxSectors = long.MaxValue / SectorSize;
  private const long MaxBatBytes = 256L * 1024 * 1024;

  private readonly uint[] _bat;
  private readonly uint _sectorsPerBatUnit;
  private readonly long _sourceLength;

  /// <summary>Reads the header and the BAT of <paramref name="source"/>.</summary>
  /// <exception cref="InvalidDataException">This is no Parallels image, or its guest disk cannot be mapped.</exception>
  /// <exception cref="NotSupportedException">The image has a version other than 2, or a BAT over 256 MiB.</exception>
  public ParallelsImage(Stream source) {
    Span<byte> h = stackalloc byte[HeaderSize];
    source.Position = 0;
    if (source.ReadAtLeast(h, HeaderSize, throwOnEndOfStream: false) < HeaderSize)
      throw new InvalidDataException("Parallels: the file is shorter than the 64-byte header.");

    var isExtended = h.StartsWith(ExtendedMagic);
    if (!isExtended && !h.StartsWith(PlainMagic))
      throw new InvalidDataException("Parallels: the file does not start with a Parallels signature.");

    this.Magic = isExtended ? "WithouFreSpacExt" : "WithoutFreeSpace";
    this.Version = BinaryPrimitives.ReadUInt32LittleEndian(h[16..]);
    if (this.Version != SupportedVersion)
      throw new NotSupportedException($"Parallels: image version {this.Version} is not supported, only version 2.");

    this.Heads = BinaryPrimitives.ReadUInt32LittleEndian(h[20..]);
    this.Cylinders = BinaryPrimitives.ReadUInt32LittleEndian(h[24..]);
    this.ClusterSectors = BinaryPrimitives.ReadUInt32LittleEndian(h[28..]);
    var batEntries = BinaryPrimitives.ReadUInt32LittleEndian(h[32..]);
    // Only the low half of the disk size counts in a "WithoutFreeSpace" image.
    var diskSectors = isExtended ? BinaryPrimitives.ReadUInt64LittleEndian(h[36..]) : BinaryPrimitives.ReadUInt32LittleEndian(h[36..]);
    this.InUse = BinaryPrimitives.ReadUInt32LittleEndian(h[44..]);
    this.DataSector = BinaryPrimitives.ReadUInt32LittleEndian(h[48..]);
    this.Flags = BinaryPrimitives.ReadUInt32LittleEndian(h[52..]);

    if (this.ClusterSectors == 0)
      throw new InvalidDataException("Parallels: the cluster size is zero.");
    if (diskSectors > MaxSectors || diskSectors > (ulong)batEntries * this.ClusterSectors)
      throw new InvalidDataException($"Parallels: the block table has {batEntries} entries, too few for a disk of {diskSectors} sectors.");
    if (batEntries * 4L > MaxBatBytes)
      throw new NotSupportedException($"Parallels: a block table of {batEntries} entries is over the supported 256 MiB.");

    this.DiskLength = (long)diskSectors * SectorSize;
    this._sectorsPerBatUnit = isExtended ? this.ClusterSectors : 1;
    this._sourceLength = source.Length;
    var batEnd = HeaderSize + batEntries * 4L;
    if (batEnd > this._sourceLength)
      throw new InvalidDataException("Parallels: the image is cut short inside its block table.");

    this._bat = new uint[batEntries];
    source.ReadExactly(MemoryMarshal.AsBytes(this._bat.AsSpan()));
    if (!BitConverter.IsLittleEndian)
      BinaryPrimitives.ReverseEndianness(this._bat, this._bat);

    this.Damage = this.FindDamage((batEnd + SectorSize - 1) / SectorSize, isExtended);
  }

  private static ReadOnlySpan<byte> PlainMagic => "WithoutFreeSpace"u8;
  private static ReadOnlySpan<byte> ExtendedMagic => "WithouFreSpacExt"u8;

  public string Magic { get; }
  public uint Version { get; }
  public uint Heads { get; }
  public uint Cylinders { get; }
  /// <summary>Sectors per cluster; the header calls this field "tracks".</summary>
  public uint ClusterSectors { get; }
  public uint DataSector { get; }
  public uint Flags { get; }
  public uint InUse { get; }
  /// <summary>The image was opened for writing and never closed. This says nothing about its contents.</summary>
  public bool WasLeftOpen => this.InUse == InUseMark;
  public long DiskLength { get; }
  public long ClusterLength => (long)this.ClusterSectors * SectorSize;
  public int BatEntries => this._bat.Length;
  public int ClustersInUse => this._bat.Length - this._bat.AsSpan().Count(0u);

  /// <summary>What contradicts the format, or <see langword="null"/> when the image is sound.</summary>
  public string? Damage { get; }

  /// <summary>Where a guest cluster starts in the file, or 0 when it is not allocated and reads as zeros. The offset may lie past the end of a cut image.</summary>
  public long OffsetOf(long cluster) {
    var sectors = (ulong)this._bat[cluster] * this._sectorsPerBatUnit;
    return sectors >= (ulong)(this._sourceLength / SectorSize) + 1 ? this._sourceLength : (long)sectors * SectorSize;
  }

  // The first defect only: one is enough for a verdict.
  private string? FindDamage(long firstFreeSector, bool isExtended) {
    // Zero is allowed in a "WithoutFreeSpace" image and stands for the first sector after the BAT.
    var isDataSectorGiven = this.DataSector != 0;
    var canStartThere = isDataSectorGiven
      ? this.DataSector >= firstFreeSector && (!isExtended || this.DataSector % this.ClusterSectors == 0)
      : !isExtended;
    if (!canStartThere)
      return $"the data area cannot start at sector {this.DataSector}";

    var dataStart = (isDataSectorGiven ? this.DataSector : firstFreeSector) * SectorSize;
    for (var i = 0; i < this._bat.Length; ++i) {
      if (this._bat[i] == 0)
        continue;
      var offset = this.OffsetOf(i);
      if (offset < dataStart)
        return $"cluster {i} lies in front of the data area";
      if (offset > this._sourceLength - this.ClusterLength)
        return $"cluster {i} lies past the end of the file";
    }

    var sorted = (uint[])this._bat.Clone();
    Array.Sort(sorted);
    for (var i = 1; i < sorted.Length; ++i)
      if (sorted[i] != 0 && sorted[i] == sorted[i - 1])
        return $"clusters {Array.IndexOf(this._bat, sorted[i])} and {Array.LastIndexOf(this._bat, sorted[i])} share the same data";

    return null;
  }
}
