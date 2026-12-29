using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;

namespace FileFormat.BochsDisk;

/// <summary>
/// The header and extent catalog of a Bochs "Growing" redolog, as Bochs'
/// <c>iodev/hdimage/hdimage.h</c> lays them out. All numbers are little-endian.
/// </summary>
/// <remarks>
/// A header or catalog the guest disk cannot be mapped with is refused; defects that leave the
/// mapping usable are reported by <see cref="Damage"/>.
/// </remarks>
internal sealed class BochsImage {
  internal const int SectorSize = 512;
  private const int HeaderSize = 512;
  private const uint Version1 = 0x00010000;
  private const uint Version2 = 0x00020000;
  private const uint NotAllocated = 0xFFFFFFFF;
  private const long MaxCatalogBytes = 256L * 1024 * 1024;

  private readonly uint[] _catalog;
  private readonly long _dataStart;
  private readonly long _bitmapLength;
  private readonly long _sourceLength;

  /// <summary>Reads the header and the catalog of <paramref name="source"/>.</summary>
  /// <exception cref="InvalidDataException">This is no Bochs redolog, or its guest disk cannot be mapped.</exception>
  /// <exception cref="NotSupportedException">The image has an unknown version, a catalog over 256 MiB, or holds only the changes to another disk.</exception>
  public BochsImage(Stream source) {
    var h = new byte[HeaderSize];
    source.Position = 0;
    if (source.ReadAtLeast(h, HeaderSize, throwOnEndOfStream: false) < HeaderSize)
      throw new InvalidDataException("Bochs: the file is shorter than the 512-byte header.");
    if (Text(h, 0, 32) != "Bochs Virtual HD Image")
      throw new InvalidDataException("Bochs: the file does not start with the Bochs signature.");

    this.Type = Text(h, 32, 16);
    if (this.Type != "Redolog")
      throw new InvalidDataException($"Bochs: the image type is \"{this.Type}\", not \"Redolog\".");

    this.Subtype = Text(h, 48, 16);
    if (this.Subtype is "Undoable" or "Volatile")
      throw new NotSupportedException($"Bochs: this \"{this.Subtype}\" image holds only the changes to another disk image, so there is no whole disk in it.");
    if (this.Subtype != "Growing")
      throw new InvalidDataException($"Bochs: the image subtype \"{this.Subtype}\" is unknown.");

    this.Version = U32(64);
    if (this.Version is not (Version1 or Version2))
      throw new NotSupportedException($"Bochs: image version 0x{this.Version:X8} is not supported, only 1.0 and 2.0.");
    if (U32(68) != HeaderSize)
      throw new InvalidDataException($"Bochs: the header says it is {U32(68)} bytes long, not 512.");

    var catalogEntries = U32(72);
    this.BitmapBytes = U32(76);
    this.ExtentBytes = U32(80);

    if (this.ExtentBytes < SectorSize || !BitOperations.IsPow2(this.ExtentBytes))
      throw new InvalidDataException($"Bochs: an extent cannot be {this.ExtentBytes} bytes long.");
    if (this.BitmapBytes * 8L * SectorSize < this.ExtentBytes)
      throw new InvalidDataException($"Bochs: a bitmap of {this.BitmapBytes} bytes is too small for an extent of {this.ExtentBytes} bytes.");

    var capacity = (ulong)catalogEntries * this.ExtentBytes;
    // Version 1 has no field in front of the disk size, so a 32-bit Bochs put it at 84 and a 64-bit
    // one at 88. Read at the wrong place, it is zero, no whole sectors, or far more than the catalog holds.
    var diskSize = this.Version == Version1 && (IsPossible(U64(84)) || !IsPossible(U64(88))) ? U64(84) : U64(88);
    if (diskSize > long.MaxValue || diskSize % SectorSize != 0)
      throw new InvalidDataException($"Bochs: the disk size of {diskSize} bytes is not possible.");
    if (diskSize > capacity)
      throw new InvalidDataException($"Bochs: the catalog has {catalogEntries} entries, too few for a disk of {diskSize} bytes.");
    if (catalogEntries * 4L > MaxCatalogBytes)
      throw new NotSupportedException($"Bochs: a catalog of {catalogEntries} entries is over the supported 256 MiB.");

    this.DiskLength = (long)diskSize;
    this._bitmapLength = ((long)this.BitmapBytes + SectorSize - 1) / SectorSize * SectorSize;
    this._sourceLength = source.Length;
    // The first extent follows the catalog directly, also where that is no sector boundary.
    this._dataStart = HeaderSize + catalogEntries * 4L;
    if (this._dataStart > this._sourceLength)
      throw new InvalidDataException("Bochs: the image is cut short inside its catalog.");

    this._catalog = new uint[catalogEntries];
    source.ReadExactly(MemoryMarshal.AsBytes(this._catalog.AsSpan()));
    if (!BitConverter.IsLittleEndian)
      BinaryPrimitives.ReverseEndianness(this._catalog, this._catalog);

    this.Damage = this.FindDamage();
    return;

    uint U32(int offset) => BinaryPrimitives.ReadUInt32LittleEndian(h.AsSpan(offset));
    bool IsPossible(ulong size) => size != 0 && size % SectorSize == 0 && size <= capacity;
    ulong U64(int offset) => BinaryPrimitives.ReadUInt64LittleEndian(h.AsSpan(offset));
  }

  public string Type { get; }
  public string Subtype { get; }
  public uint Version { get; }
  public uint BitmapBytes { get; }
  public uint ExtentBytes { get; }
  public long DiskLength { get; }
  public int CatalogEntries => this._catalog.Length;
  public int ExtentsInUse => this._catalog.Length - this._catalog.AsSpan().Count(NotAllocated);

  /// <summary>What contradicts the format, or <see langword="null"/> when the image is sound.</summary>
  public string? Damage { get; }

  /// <summary>
  /// Where the bitmap and the sectors of a guest extent start in the file; <see langword="null"/>
  /// when the extent is not allocated and reads as zeros. Both may lie past the end of a cut image.
  /// </summary>
  public (long Bitmap, long Data)? PlaceOf(long extent) {
    var slot = this._catalog[extent];
    if (slot == NotAllocated)
      return null;
    // Below 2^32 slots of below 2^33 bytes each can exceed a long; such a place is past any file.
    var place = this._dataStart + (Int128)slot * (this._bitmapLength + this.ExtentBytes);
    var bitmap = (long)Int128.Min(place, this._sourceLength);
    return (bitmap, bitmap + this._bitmapLength);
  }

  // The first defect only: one is enough for a verdict.
  private string? FindDamage() {
    for (var i = 0; i < this._catalog.Length; ++i)
      // Bochs writes the last byte of an extent as soon as it allocates it, so a sound file holds all of it.
      if (this.PlaceOf(i) is { } place && place.Data > this._sourceLength - this.ExtentBytes)
        return $"extent {i} lies past the end of the file";

    var sorted = (uint[])this._catalog.Clone();
    Array.Sort(sorted);
    for (var i = 1; i < sorted.Length; ++i)
      if (sorted[i] != NotAllocated && sorted[i] == sorted[i - 1])
        return $"extents {Array.IndexOf(this._catalog, sorted[i])} and {Array.LastIndexOf(this._catalog, sorted[i])} share the same data";

    return null;
  }

  private static string Text(byte[] header, int offset, int length) {
    var field = header.AsSpan(offset, length);
    var end = field.IndexOf((byte)0);
    return Encoding.ASCII.GetString(end < 0 ? field : field[..end]);
  }
}
