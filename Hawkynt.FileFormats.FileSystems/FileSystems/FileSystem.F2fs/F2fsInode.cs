using System.Buffers.Binary;

namespace FileSystem.F2fs;

/// <summary>
/// An inode as it stands on disk. How many block addresses it holds, and from where, depends on
/// what else shares their space: the extra attributes in front and the extended attributes behind.
/// </summary>
internal sealed class F2fsInode {
  private const int AddressesOffset = 360;
  private const int NodeIdsOffset = F2fsWriter.INidOffset;
  private const int ChecksumOffset = 368;
  private const int DirectoryEntrySize = 11;
  private const uint HoleAddress = 0, ReservedAddress = 0xFFFFFFFF, CompressedAddress = 0xFFFFFFFE;

  private const byte InlineAttributes = 0x01, InlineData = 0x02, InlineFolder = 0x04, ExtraAttributes = 0x20;
  private const byte AdviceEncrypted = 0x04;
  private const uint FlagCompressed = 0x4, FlagCaseFolded = 0x40000000;

  private readonly F2fsVolume _volume;
  private readonly byte[] _bytes;
  private readonly int _extra;
  private readonly int _addresses;
  private readonly int _addressesPerNode;

  public F2fsInode(F2fsVolume volume, uint nid) {
    this._volume = volume;
    this.Nid = nid;
    (this.Block, this._bytes) = volume.ReadNode(nid, nid);

    if ((this.Inline & ExtraAttributes) != 0) {
      var size = this.U16(AddressesOffset);
      if (size is < 4 or > 1024 || size % 4 != 0) throw this.Damaged("extra attributes of an impossible size");
      this._extra = size / 4;
    }
    if ((volume.Features & F2fsVolume.FeatureInodeChecksum) != 0 && this._extra * 4 >= ChecksumOffset + 4 - AddressesOffset && !this.HasChecksum())
      throw this.Damaged("a wrong checksum");

    var attributes = (volume.Features & F2fsVolume.FeatureFlexibleInlineAttributes) != 0 && this._extra > 0 ? this.U16(AddressesOffset + 2)
      : (this.Inline & (InlineAttributes | InlineFolder)) != 0 ? F2fsWriter.InlineXattrAddrSlots : 0;
    this._addresses = F2fsWriter.AddrsPerInode - this._extra - attributes;
    if (this._addresses < 1) throw this.Damaged("no room for its addresses");
    this._addressesPerNode = F2fsWriter.AddrsPerBlock;

    if (!this.IsCompressed) return;
    if (this._extra * 4 < 36) throw this.Damaged("compression but no parameters for it");
    if (this.ClusterBlocks is < 4 or > 256) throw this.Damaged("clusters of an impossible size");
    // A cluster never spans two nodes.
    this._addresses -= this._addresses % this.ClusterBlocks;
    this._addressesPerNode -= this._addressesPerNode % this.ClusterBlocks;
  }

  public uint Nid { get; }
  public uint Block { get; }
  public ushort Mode => this.U16(0);
  public bool IsDirectory => (this.Mode & 0xF000) == 0x4000;
  public long Size => (long)BinaryPrimitives.ReadUInt64LittleEndian(this._bytes.AsSpan(16));
  public DateTime Modified => FromUnix((long)BinaryPrimitives.ReadUInt64LittleEndian(this._bytes.AsSpan(48)), this.U32(64));
  public bool IsEncrypted => (this._bytes[2] & AdviceEncrypted) != 0;
  public bool IsCaseFolded => (this.U32(80) & FlagCaseFolded) != 0;
  public bool HasInlineData => (this.Inline & InlineData) != 0;
  public bool HasInlineFolder => (this.Inline & InlineFolder) != 0;
  public bool IsCompressed => (this.U32(80) & FlagCompressed) != 0 && !this.IsDirectory && this._extra > 0;
  public int ClusterBlocks => this._bytes[393] is var log && log < 16 ? 1 << log : int.MaxValue;
  public byte CompressionMethod => this._bytes[392];
  public bool HasCompressionChecksum => (this.U16(394) & 1) != 0;

  /// <summary>Whether the inode uses only what this library writes itself, which is all the in-place edits know.</summary>
  public bool IsPlain
    => this._bytes[2] == 0 && (this.Inline & ~(InlineFolder | F2fsWriter.F2fsDataExist | F2fsWriter.F2fsInlineDots)) == 0
       && this.U32(76) == 0 && this.U32(80) == 0 && (this.IsDirectory || (this.Mode & 0xF000) == 0x8000 && this.U32(12) == 1);

  private byte Inline => this._bytes[3];
  private ushort U16(int at) => BinaryPrimitives.ReadUInt16LittleEndian(this._bytes.AsSpan(at));
  private uint U32(int at) => BinaryPrimitives.ReadUInt32LittleEndian(this._bytes.AsSpan(at));
  private InvalidDataException Damaged(string what) => new($"F2FS: inode {this.Nid} has {what}.");

  private static DateTime FromUnix(long seconds, uint nanoseconds)
    => seconds is >= -62135596800 and <= 253402300799
      ? DateTime.UnixEpoch.AddSeconds(seconds).AddTicks(Math.Min(nanoseconds, 999_999_999) / 100)
      : DateTime.UnixEpoch;

  /// <summary>The checksum covers the whole block with its own field as zero, seeded by the volume and the inode.</summary>
  private bool HasChecksum() {
    var sum = F2fsWriter.F2fsCrc32(uint.MaxValue, this._volume.Uuid);
    sum = F2fsWriter.F2fsCrc32(sum, this._bytes.AsSpan(F2fsVolume.BlockSize - 20, 4));
    sum = F2fsWriter.F2fsCrc32(sum, this._bytes.AsSpan(68, 4));
    sum = F2fsWriter.F2fsCrc32(sum, this._bytes.AsSpan(0, ChecksumOffset));
    sum = F2fsWriter.F2fsCrc32(sum, stackalloc byte[4]);
    sum = F2fsWriter.F2fsCrc32(sum, this._bytes.AsSpan(ChecksumOffset + 4));
    return sum == this.U32(ChecksumOffset);
  }

  /// <summary>What the inode holds in place of addresses; the first address stays unused.</summary>
  private Span<byte> InlineArea => this._bytes.AsSpan(AddressesOffset + (this._extra + 1) * 4, (this._addresses - 1) * 4);

  public ReadOnlySpan<byte> InlineContent
    => this.Size <= this.InlineArea.Length ? this.InlineArea[..(int)this.Size] : throw this.Damaged("more content than fits into it");

  /// <summary>The entries of a folder that is small enough to stand in its inode.</summary>
  public (byte[] Area, int Slots) InlineEntries() {
    var area = this.InlineArea.ToArray();
    return (area, area.Length * 8 / ((DirectoryEntrySize + F2fsWriter.SlotLen) * 8 + 1));
  }

  /// <summary>
  /// All blocks the inode leads to: nodes when they are reached, data in the order of the file. Holes
  /// and space that is only reserved are left out.
  /// </summary>
  /// <exception cref="InvalidDataException">An address does not lead to a block of this inode.</exception>
  public IEnumerable<F2fsBlock> Blocks() {
    if (this.U32(76) is not 0 and var attributes) yield return new(-1, this._volume.ReadNode(attributes, this.Nid).Block, 0);
    // The inode of a device holds its number where others have addresses.
    if (this.HasInlineData || this.HasInlineFolder || (this.Mode & 0xF000) is not (0x4000 or 0x8000 or 0xA000)) yield break;

    foreach (var block in this.Addresses(this._bytes, this.Block, this.Nid, this._extra, this._addresses, 0)) yield return block;

    long next = this._addresses;
    for (var slot = 0; slot < 5; ++slot) {
      var levels = slot < 2 ? 1 : slot < 4 ? 2 : 3;
      if (this.U32(NodeIdsOffset + slot * 4) is not 0 and var nid)
        foreach (var block in this.Below(nid, levels, next)) yield return block;
      next += this.Span(levels);
    }
  }

  /// <summary>How many blocks of the file a node of that height covers.</summary>
  private long Span(int levels) => levels == 1 ? this._addressesPerNode : F2fsWriter.NidsPerBlock * this.Span(levels - 1);

  private IEnumerable<F2fsBlock> Below(uint nid, int levels, long first) {
    var (place, node) = this._volume.ReadNode(nid, this.Nid);
    yield return new(-1, place, 0);
    if (levels == 1) {
      foreach (var block in this.Addresses(node, place, nid, -AddressesOffset / 4, this._addressesPerNode, first)) yield return block;
      yield break;
    }
    for (var i = 0; i < F2fsWriter.NidsPerBlock; ++i)
      if (BinaryPrimitives.ReadUInt32LittleEndian(node.AsSpan(i * 4)) is not 0 and var child)
        foreach (var block in this.Below(child, levels - 1, first + i * this.Span(levels - 1))) yield return block;
  }

  private IEnumerable<F2fsBlock> Addresses(byte[] node, uint place, uint nid, int skipped, int count, long first) {
    for (var i = 0; i < count; ++i) {
      var at = AddressesOffset + (skipped + i) * 4;
      var address = BinaryPrimitives.ReadUInt32LittleEndian(node.AsSpan(at));
      if (address is HoleAddress or ReservedAddress) continue;
      if (address == CompressedAddress && this.IsCompressed && i % this.ClusterBlocks == 0) {
        yield return new(first + i, address, 0);
        continue;
      }
      this._volume.CheckData(address, nid, i, this.Nid, first + i);
      yield return new(first + i, address, (long)place * F2fsVolume.BlockSize + at);
    }
  }

  /// <summary>Marks the start of a cluster whose following blocks hold it compressed.</summary>
  public static bool StartsCompressedCluster(F2fsBlock block) => block.Address == CompressedAddress;

  /// <summary>The largest file the addresses reach.</summary>
  public long MaximumSize => (this._addresses + 2 * this.Span(1) + 2 * this.Span(2) + this.Span(3)) * F2fsVolume.BlockSize;
}
