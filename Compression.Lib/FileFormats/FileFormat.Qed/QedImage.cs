using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;

namespace FileFormat.Qed;

/// <summary>
/// The header and the two levels of tables of a QED image, checked against QEMU's
/// <c>docs/interop/qed_spec.rst</c>. All numbers are little-endian.
/// </summary>
/// <remarks>
/// A header or L1 table the guest disk cannot be mapped with is refused; defects that leave the
/// mapping usable are reported by <see cref="Damage"/>.
/// </remarks>
internal sealed class QedImage {
  private const int SectorSize = 512;
  private const int HeaderLength = 64;
  private const uint MinClusterSize = 1 << 12;
  private const uint MaxClusterSize = 1 << 26;
  private const uint MaxTableSize = 16;
  private const int MaxTableBytes = 256 * 1024 * 1024;
  private const ulong BackingFileFeature = 1;
  private const ulong NeedCheckFeature = 2;
  private const ulong KnownFeatures = 7;
  /// <summary>A data cluster offset that stands for a cluster of zeros without data in the file.</summary>
  private const ulong ZeroCluster = 1;

  private readonly Stream _source;
  private readonly long _sourceLength;
  private readonly ulong[] _l1;
  private readonly ulong[] _l2;

  /// <summary>Reads the header and the tables of <paramref name="source"/>, which stays in use.</summary>
  /// <exception cref="InvalidDataException">This is no QED image, or its guest disk cannot be mapped.</exception>
  /// <exception cref="NotSupportedException">The image uses an unknown feature, or tables over 256 MiB.</exception>
  public QedImage(Stream source) {
    Span<byte> h = stackalloc byte[HeaderLength];
    source.Position = 0;
    if (source.ReadAtLeast(h, HeaderLength, throwOnEndOfStream: false) < HeaderLength)
      throw new InvalidDataException("QED: the file is shorter than the 64-byte header.");
    if (!h.StartsWith("QED\0"u8))
      throw new InvalidDataException("QED: the file does not start with the QED signature.");

    this._source = source;
    this._sourceLength = source.Length;
    this.ClusterSize = BinaryPrimitives.ReadUInt32LittleEndian(h[4..]);
    this.TableSize = BinaryPrimitives.ReadUInt32LittleEndian(h[8..]);
    this.HeaderSize = BinaryPrimitives.ReadUInt32LittleEndian(h[12..]);
    this.Features = BinaryPrimitives.ReadUInt64LittleEndian(h[16..]);
    this.L1TableOffset = BinaryPrimitives.ReadUInt64LittleEndian(h[40..]);
    var diskSize = BinaryPrimitives.ReadUInt64LittleEndian(h[48..]);

    if ((this.Features & ~KnownFeatures) != 0)
      throw new NotSupportedException($"QED: the image uses the unknown features 0x{this.Features & ~KnownFeatures:X}.");
    if (this.ClusterSize is < MinClusterSize or > MaxClusterSize || !BitOperations.IsPow2(this.ClusterSize))
      throw new InvalidDataException($"QED: a cluster cannot be {this.ClusterSize} bytes long.");
    if (this.TableSize is 0 or > MaxTableSize || !BitOperations.IsPow2(this.TableSize))
      throw new InvalidDataException($"QED: a table cannot be {this.TableSize} clusters long.");

    var tableBytes = (long)this.TableSize * this.ClusterSize;
    var tableEntries = tableBytes / sizeof(ulong);
    if (diskSize > long.MaxValue || diskSize % SectorSize != 0)
      throw new InvalidDataException($"QED: the disk size of {diskSize} bytes is not possible.");
    if (diskSize > (UInt128)(tableEntries * tableEntries) * this.ClusterSize)
      throw new InvalidDataException($"QED: the tables are too small for a disk of {diskSize} bytes.");
    this.DiskLength = (long)diskSize;

    if ((this.Features & BackingFileFeature) != 0)
      this.BackingFile = this.ReadBackingFile(
        BinaryPrimitives.ReadUInt32LittleEndian(h[56..]), BinaryPrimitives.ReadUInt32LittleEndian(h[60..]));

    var clustersInUse = new ClusterMap(this._sourceLength, this.ClusterSize, this.HeaderSize);
    if (clustersInUse.Take(this.L1TableOffset, this.TableSize) is { } fault)
      throw new InvalidDataException($"QED: the L1 table {fault}.");
    if (tableBytes > MaxTableBytes)
      throw new NotSupportedException($"QED: tables of {tableBytes} bytes are over the supported 256 MiB.");

    this._l1 = new ulong[tableEntries];
    this._l2 = new ulong[tableEntries];
    this.ReadTable(this.L1TableOffset, this._l1);
    this.Damage = this.FindDamage(clustersInUse);
  }

  public uint ClusterSize { get; }
  /// <summary>Clusters per table.</summary>
  public uint TableSize { get; }
  /// <summary>Clusters in front of the first regular one.</summary>
  public uint HeaderSize { get; }
  public ulong Features { get; }
  public ulong L1TableOffset { get; }
  public long DiskLength { get; }
  /// <summary>The image was opened for writing and never closed. This says nothing about its contents.</summary>
  public bool NeedsCheck => (this.Features & NeedCheckFeature) != 0;
  /// <summary>The disk whose changes this image holds, or <see langword="null"/> when it holds a whole disk.</summary>
  public string? BackingFile { get; }

  /// <summary>What contradicts the format, or <see langword="null"/> when the image is sound.</summary>
  public string? Damage { get; }

  /// <summary>
  /// Writes the whole guest disk to an empty stream. Clusters that are not allocated, or lost with
  /// the end of the image, are skipped, so that they become holes in a file.
  /// </summary>
  public void CopyTo(Stream target) {
    var buffer = new byte[(int)Math.Min(this.ClusterSize, 1024 * 1024)];
    var clusters = (this.DiskLength - 1) / this.ClusterSize + 1;
    for (var first = 0L; first < clusters; first += this._l2.Length) {
      if (!this.LoadL2(first / this._l2.Length))
        continue;
      for (var i = 0; i < this._l2.Length && first + i < clusters; ++i) {
        var offset = this.WithoutReservedBits(this._l2[i]);
        if (offset == 0 || offset >= (ulong)this._sourceLength)
          continue;
        this._source.Position = (long)offset;
        target.Position = (first + i) * this.ClusterSize;
        for (var left = Math.Min(this.ClusterSize, this.DiskLength - target.Position); left > 0;) {
          var n = this._source.Read(buffer, 0, (int)Math.Min(buffer.Length, left));
          if (n == 0)
            break;
          target.Write(buffer, 0, n);
          left -= n;
        }
      }
    }
    target.SetLength(this.DiskLength);
  }

  private ulong WithoutReservedBits(ulong offset) => offset & ~(ulong)(this.ClusterSize - 1);

  // False when the table is not allocated or not in the file at all.
  private bool LoadL2(long index) {
    var offset = this.WithoutReservedBits(this._l1[index]);
    if (offset == 0 || offset >= (ulong)this._sourceLength)
      return false;
    this.ReadTable(offset, this._l2);
    return true;
  }

  // What a cut image lacks of a table reads as "not allocated".
  private void ReadTable(ulong offset, ulong[] table) {
    this._source.Position = (long)offset;
    var bytes = MemoryMarshal.AsBytes(table.AsSpan());
    var got = this._source.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
    bytes[got..].Clear();
    if (!BitConverter.IsLittleEndian)
      BinaryPrimitives.ReverseEndianness(table, table);
  }

  // As in QEMU, a name ends at its first NUL and an empty one means that there is no backing file.
  private string? ReadBackingFile(uint offset, uint length) {
    const int longestShown = 4096;
    if ((long)offset + length > Math.Min((long)this.HeaderSize * this.ClusterSize, this._sourceLength))
      throw new InvalidDataException("QED: the name of the backing file lies outside the header.");
    var name = new byte[Math.Min(length, longestShown)];
    this._source.Position = offset;
    this._source.ReadExactly(name);
    var end = Array.IndexOf(name, (byte)0);
    return end == 0 || name.Length == 0 ? null : Encoding.UTF8.GetString(name, 0, end < 0 ? name.Length : end);
  }

  // The first defect only: one is enough for a verdict. Entries behind the disk's end count, too.
  private string? FindDamage(ClusterMap clustersInUse) {
    for (var i = 0; i < this._l1.Length; ++i) {
      if (this._l1[i] == 0)
        continue;
      if (clustersInUse.Take(this._l1[i], this.TableSize) is { } tableFault)
        return $"L2 table {i} {tableFault}";
      this.LoadL2(i);
      for (var j = 0; j < this._l2.Length; ++j)
        if (this._l2[j] > ZeroCluster && clustersInUse.Take(this._l2[j], 1) is { } fault)
          return $"cluster {(long)i * this._l2.Length + j} {fault}";
    }
    return null;
  }

  /// <summary>Marks which clusters of the file have an owner; the format allows each only one.</summary>
  private sealed class ClusterMap {
    private const long MaxMapBytes = 256L * 1024 * 1024;
    private readonly byte[] _taken;
    private readonly uint _clusterSize;
    private readonly ulong _headerClusters;
    private readonly ulong _clusters;

    public ClusterMap(long fileLength, uint clusterSize, uint headerClusters) {
      this._clusterSize = clusterSize;
      this._headerClusters = Math.Max(headerClusters, 1);
      // A cluster that is only partly there does not count.
      this._clusters = (ulong)(fileLength / clusterSize);
      var bytes = ((long)this._clusters + 7) / 8;
      if (bytes > MaxMapBytes)
        throw new NotSupportedException($"QED: a file of {this._clusters} clusters is over the supported size.");
      this._taken = new byte[bytes];
    }

    /// <summary>Gives clusters to an owner; returns what is wrong with that, or <see langword="null"/>.</summary>
    public string? Take(ulong offset, uint count) {
      var (first, within) = Math.DivRem(offset, this._clusterSize);
      if (within != 0)
        return "does not start at a cluster boundary";
      if (first < this._headerClusters)
        return "lies inside the header";
      if (first + count > this._clusters)
        return "lies past the end of the file";
      for (var i = first; i < first + count; ++i) {
        var bit = (byte)(1 << (int)(i % 8));
        if ((this._taken[i / 8] & bit) != 0)
          return "shares its place with another cluster or table";
        this._taken[i / 8] |= bit;
      }
      return null;
    }
  }
}
