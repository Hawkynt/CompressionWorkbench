#pragma warning disable CS1591
using System.Buffers.Binary;
using System.Text;
using Compression.Core.Checksums;
using Compression.Core.DiskImage;

namespace FileSystem.Erofs;

/// <summary>
/// Reads EROFS (Enhanced Read-Only File System) images as used by Android system/APEX
/// partitions and produced by <c>mkfs.erofs</c>. Handles the uncompressed inode layouts
/// (flat, flat with an inline tail, and chunk-based) for both compact (32-byte) and
/// extended (64-byte) inodes. Compressed files are listed, but not decoded.
/// <para>
/// The superblock lives at file offset 1024; on-disk magic is the little-endian word
/// <c>0xE0F5E1E2</c> (bytes <c>E2 E1 F5 E0</c>). Block size is <c>2^sb.blkszbits</c>
/// (almost always 4096). A node id (<c>nid</c>) addresses a 32-byte granule measured
/// from <c>meta_blkaddr * blockSize</c>, i.e. the inode lives at
/// <c>meta_blkaddr * blockSize + nid * 32</c>. Its extended attributes follow it, and the
/// inline tail or the chunk table follows those.
/// </para>
/// <para>
/// An image that lacks something still opens as long as its root folder can be read:
/// <see cref="Damage" /> and <see cref="Unsupported" /> tell what the listing misses.
/// </para>
/// </summary>
/// <remarks>Field offsets and constants: <c>fs/erofs/erofs_fs.h</c> of the Linux kernel.</remarks>
public sealed class ErofsReader {
  /// <summary>
  /// Represents an entry.
  /// </summary>
  public sealed record Entry(string Path, long Size, bool IsDirectory, ulong Nid,
    bool IsSymlink = false, string? LinkTarget = null);

  /// <summary>On-disk superblock magic, little-endian word <c>0xE0F5E1E2</c>.</summary>
  public const uint Magic = 0xE0F5E1E2u;

  internal const int SuperblockOffset = 1024;
  private const int SuperblockSize = 128;
  private const uint CompatChecksum = 0x1;
  private const uint Incompat48Bit = 0x80;
  private const uint IncompatKnown = 0x1FF;

  // EROFS datalayouts (see erofs_inode datalayout field == (i_format >> 1) & 7).
  private const int LayoutFlatPlain = 0;
  private const int LayoutFlatInline = 2;
  private const int LayoutChunkBased = 4;

  private const int DirentSize = 12;
  private const ulong DirentNidMetabox = 1ul << 63;
  private const ulong NullAddress32 = uint.MaxValue;
  private const ulong NullAddress48 = (1ul << 48) - 1;

  /// <summary>Linux allows a path of 4,096 bytes; far longer ones only come from folders that are nested without end.</summary>
  private const int MaxPathLength = 64 * 1024;

  /// <summary>
  /// Random-access view over the image. Copying it into a byte[] capped the
  /// reader at the array limit, which EROFS's block addresses do not.
  /// </summary>
  private readonly ImageAccessor _data;
  private int _blockSize;
  private uint _metaBlkAddr;
  private int _extraDevices;
  private readonly List<Entry> _entries = [];

  /// <summary>
  /// Gets the entries.
  /// </summary>
  public IReadOnlyList<Entry> Entries => this._entries;

  /// <summary>Volume label from the superblock <c>volume_name</c> field (16 bytes, NUL-trimmed ASCII).</summary>
  public string VolumeName { get; private set; } = "";

  /// <summary>
  /// The first thing found wrong with the image's structure, or <see langword="null" />. Lost
  /// contents of a listed file are not part of it; <see cref="CopyTo" /> reports those.
  /// </summary>
  public string? Damage { get; private set; }

  /// <summary>The first part of the folder tree this reader cannot decode, or <see langword="null" />.</summary>
  public string? Unsupported { get; private set; }

  /// <summary>Reads an image straight from a seekable stream.</summary>
  public ErofsReader(Stream stream) {
    ArgumentNullException.ThrowIfNull(stream);
    if (stream.CanSeek) stream.Position = 0;
    this._data = new ImageAccessor(stream, leaveOpen: true);
    this.Parse();
  }

  /// <summary>
  /// Initializes a new instance of <see cref="ErofsReader"/>.
  /// </summary>
  public ErofsReader(byte[] data) {
    ArgumentNullException.ThrowIfNull(data);
    this._data = ImageAccessor.FromBytes(data);
    this.Parse();
  }

  private void Parse() {
    if (this._data.Length < SuperblockOffset + SuperblockSize)
      throw new InvalidDataException("EROFS image too small for superblock.");

    // erofs_super_block at offset 1024:
    //   magic@0, checksum@4, feature_compat@8, blkszbits@12, sb_extslots@13,
    //   root_nid@14 (u16; the high half of blocks when rootnid_8b is used), inos@16 (u64), epoch@24 (u64),
    //   fixed_nsec@32 (u32), blocks@36 (u32), meta_blkaddr@40 (u32),
    //   xattr_blkaddr@44 (u32), uuid@48[16], volume_name@64[16],
    //   feature_incompat@80 (u32), extra_devices@86 (u16), rootnid_8b@112 (u64, with 48BIT)
    var sb = this._data.Read(SuperblockOffset, SuperblockSize).AsSpan();
    var magic = BinaryPrimitives.ReadUInt32LittleEndian(sb);
    if (magic != Magic)
      throw new InvalidDataException($"EROFS: bad superblock magic 0x{magic:X8} (want 0x{Magic:X8}).");

    var blkszbits = sb[12];
    if (blkszbits is < 9 or > 16)
      throw new InvalidDataException($"EROFS: implausible blkszbits {blkszbits}.");
    this._blockSize = 1 << blkszbits;

    if ((BinaryPrimitives.ReadUInt32LittleEndian(sb[8..]) & CompatChecksum) != 0
        && BinaryPrimitives.ReadUInt32LittleEndian(sb[4..]) != ComputeChecksum(this._data, this._blockSize))
      this.Damaged("the checksum of the superblock is wrong");

    var incompat = BinaryPrimitives.ReadUInt32LittleEndian(sb[80..]);
    if ((incompat & ~IncompatKnown) != 0)
      throw new NotSupportedException($"EROFS: the image needs features this reader does not know (0x{incompat & ~IncompatKnown:X}).");
    this._extraDevices = BinaryPrimitives.ReadUInt16LittleEndian(sb[86..]);

    ulong rootNid = BinaryPrimitives.ReadUInt16LittleEndian(sb[14..]);
    ulong blocks = BinaryPrimitives.ReadUInt32LittleEndian(sb[36..]);
    // Small 48BIT images keep the root in the old field and leave the new one zero.
    if ((incompat & Incompat48Bit) != 0 && BinaryPrimitives.ReadUInt64LittleEndian(sb[112..]) is not 0 and var wideRootNid) {
      blocks |= rootNid << 32;
      rootNid = wideRootNid;
    }
    this._metaBlkAddr = BinaryPrimitives.ReadUInt32LittleEndian(sb[40..]);
    if (blocks > (ulong)(this._data.Length / this._blockSize))
      this.Damaged($"it ends after {this._data.Length / this._blockSize} of its {blocks} blocks");

    // volume_name @64[16] — NUL-trimmed ASCII label.
    var nameSpan = sb.Slice(64, 16);
    var nameLen = nameSpan.IndexOf((byte)0);
    if (nameLen < 0) nameLen = 16;
    this.VolumeName = nameLen == 0 ? "" : Encoding.ASCII.GetString(nameSpan[..nameLen]);

    this.WalkTree(rootNid);
  }

  /// <summary>
  /// The CRC-32C of the superblock: from byte 1024 to the end of its block, its own field taken as
  /// zero, without the final inversion.
  /// </summary>
  internal static uint ComputeChecksum(ImageAccessor image, int blockSize) {
    var covered = image.Read(SuperblockOffset, blockSize > SuperblockOffset ? blockSize - SuperblockOffset : blockSize);
    covered.AsSpan(4, 4).Clear();
    return ~Crc32.Compute(covered, Crc32.Castagnoli);
  }

  private void Damaged(string what) => this.Damage ??= what;

  /// <summary>Lists the tree in the order its folders give, without recursion: a crafted image may nest without end.</summary>
  private void WalkTree(ulong rootNid) {
    var folders = new HashSet<ulong>();
    var pending = new Stack<(ulong Nid, string Path)>();
    pending.Push((rootNid, ""));
    while (pending.TryPop(out var next)) {
      var (nid, path) = next;
      try {
        this.Visit(nid, path, folders, pending);
      } catch (InvalidDataException e) when (path.Length > 0) {
        this.Damaged($"'{Shorten(path)}': {e.Message}");
      } catch (NotSupportedException e) when (path.Length > 0) {
        this.Unsupported ??= $"'{Shorten(path)}': {e.Message}";
      } catch (Exception e) when (e is InvalidDataException or NotSupportedException) {
        var message = $"EROFS: the root folder cannot be read: {this.Damage ?? e.Message}.";
        throw e is NotSupportedException ? new NotSupportedException(message, e) : new InvalidDataException(message, e);
      }
    }
  }

  private static string Shorten(string path) => path.Length <= 200 ? path : "..." + path[^200..];

  private void Visit(ulong nid, string path, HashSet<ulong> folders, Stack<(ulong Nid, string Path)> pending) {
    if (path.Length > MaxPathLength)
      throw new InvalidDataException("the folders are nested without end");

    var inode = this.ReadInode(nid);
    // Linux refuses such a file. Its bytes are all there, though, and older versions of our
    // own writer made such images, so it is read all the same.
    if (inode.Layout == LayoutFlatInline && inode.Body % this._blockSize + inode.Size % this._blockSize > this._blockSize)
      this.Damaged($"the inline data of '{Shorten(path)}' crosses a block");
    switch (inode.Mode & 0xF000) {
      case 0x4000: // S_IFDIR
        if (!folders.Add(nid))
          throw new InvalidDataException("the folder appears twice in the tree");
        var children = this.ReadDirectory(this.ReadSmall(inode), path);
        for (var i = children.Count - 1; i >= 0; --i)
          pending.Push((children[i].Nid, path.Length == 0 ? children[i].Name : path + "/" + children[i].Name));
        break;
      case var _ when path.Length == 0:
        throw new InvalidDataException("it is not a folder");
      case 0x8000: // S_IFREG
        this._entries.Add(new Entry(path, inode.Size, IsDirectory: false, nid));
        break;
      case 0xA000: // S_IFLNK: the target path is the inode's data
        this._entries.Add(new Entry(path, inode.Size, IsDirectory: false, nid,
          IsSymlink: true, LinkTarget: Encoding.UTF8.GetString(this.ReadSmall(inode))));
        break;
      case 0x1000 or 0x2000 or 0x6000 or 0xC000: // pipes, devices and sockets have no contents
        break;
      default:
        throw new InvalidDataException("its inode is of no known type");
    }
  }

  /// <param name="Body">Where the inline tail or the chunk table goes: behind the inode and its attributes.</param>
  /// <param name="StartBlock">The first data block, or <see langword="null" /> when the file is one hole.</param>
  private readonly record struct Inode(long Offset, long Body, ushort Mode, long Size, int Layout, uint RawAddress, ulong? StartBlock);

  private Inode ReadInode(ulong nid) {
    if ((nid & DirentNidMetabox) != 0)
      throw new NotSupportedException("its inode is in the metadata box, which is not supported");

    var meta = (long)this._metaBlkAddr * this._blockSize;
    if (nid >= (ulong)Math.Max(0, this._data.Length - meta) / 32)
      throw new InvalidDataException("its inode lies past the end of the image");

    var offset = meta + (long)nid * 32;
    var raw = this._data.Read(offset, 64).AsSpan();
    var format = BinaryPrimitives.ReadUInt16LittleEndian(raw);
    var isExtended = (format & 0x01) != 0;       // EROFS_I_VERSION_BIT
    var layout = (format >> 1) & 0x07;           // EROFS_I_DATALAYOUT
    if (format > 0x1F || layout > LayoutChunkBased)
      throw new NotSupportedException($"its inode has the unknown format 0x{format:X}");
    var headerSize = isExtended ? 64 : 32;
    if (offset + headerSize > this._data.Length)
      throw new InvalidDataException("its inode lies past the end of the image");

    // The attributes sit between the inode and its inline data: a 12-byte header that
    // counts as one, and four bytes for each further unit.
    var attributeUnits = BinaryPrimitives.ReadUInt16LittleEndian(raw[2..]);
    var mode = BinaryPrimitives.ReadUInt16LittleEndian(raw[4..]);
    var size = isExtended ? BinaryPrimitives.ReadInt64LittleEndian(raw[8..]) : BinaryPrimitives.ReadUInt32LittleEndian(raw[8..]);
    if (size < 0)
      throw new InvalidDataException("its size is negative");

    // Bytes 6 and 7 extend the block address, except in a compact inode that keeps its link
    // count there: every folder, and files without EROFS_I_NLINK_1_BIT.
    var address = BinaryPrimitives.ReadUInt32LittleEndian(raw[16..]);
    var isWide = isExtended || ((format & 0x10) != 0 && (mode & 0xF000) != 0x4000);
    var start = isWide ? address | (ulong)BinaryPrimitives.ReadUInt16LittleEndian(raw[6..]) << 32 : address;
    // Before 48-bit addresses, the all-ones address of an extended inode had zeros above it.
    var isHole = layout == LayoutFlatPlain && (start == NullAddress32 || (isWide && start == NullAddress48));

    return new(offset, offset + headerSize + (attributeUnits == 0 ? 0 : 12 + 4L * (attributeUnits - 1)),
      mode, size, layout, address, isHole ? null : start);
  }

  /// <summary>
  /// Where an entry's full data blocks live: EROFS lays them out contiguously
  /// from the inode's raw block address. A residual tail stored inline with the
  /// inode is part of the metadata region, not of this run. Returns false when
  /// the inode has no such run: no out-of-line data at all, or chunks that may be
  /// scattered and shared.
  /// </summary>
  public bool TryGetDataExtent(Entry entry, out long offset, out long length) {
    ArgumentNullException.ThrowIfNull(entry);
    offset = 0;
    length = 0;
    if (entry.IsDirectory || entry.Size <= 0) return false;

    Inode inode;
    try {
      inode = this.ReadInode(entry.Nid);
    } catch (Exception e) when (e is InvalidDataException or NotSupportedException) {
      return false;
    }
    if (inode.Layout is not (LayoutFlatPlain or LayoutFlatInline)) return false;
    if (inode.StartBlock is not { } start || start >= NullAddress32) return false;

    var blocks = inode.Size / this._blockSize;
    if (inode.Layout == LayoutFlatPlain && inode.Size % this._blockSize != 0) ++blocks;
    offset = (long)start * this._blockSize;
    if (blocks <= 0 || offset >= this._data.Length) return false;
    length = blocks > (this._data.Length - offset) / this._blockSize
      ? this._data.Length - offset
      : blocks * this._blockSize;
    return length > 0;
  }

  /// <summary>
  /// The pieces a file's contents are made of, in file order; a <see langword="null" /> offset is a hole.
  /// </summary>
  /// <exception cref="InvalidDataException">A piece is not, or not wholly, in the image.</exception>
  /// <exception cref="NotSupportedException">The contents are compressed or in another file.</exception>
  private IEnumerable<(long? Offset, long Length)> Pieces(Inode inode) {
    if (inode.Size == 0) yield break;

    switch (inode.Layout) {
      case LayoutFlatPlain:
        yield return this.Piece(inode.StartBlock, inode.Size);
        break;
      case LayoutFlatInline:
        var tail = inode.Size % this._blockSize;
        if (inode.Size > tail)
          yield return this.Piece(inode.StartBlock, inode.Size - tail);
        if (tail == 0) break;
        if (inode.Body + tail > this._data.Length)
          throw new InvalidDataException("its contents lie past the end of the image");
        yield return (inode.Body, tail);
        break;
      case LayoutChunkBased:
        foreach (var piece in this.Chunks(inode))
          yield return piece;
        break;
      default:
        throw new NotSupportedException("its contents are compressed, which is not supported");
    }
  }

  private (long? Offset, long Length) Piece(ulong? startBlock, long length) {
    if (startBlock is not { } start) return (null, length);

    var available = (ulong)(this._data.Length / this._blockSize);
    if (start <= available && length <= this._data.Length - (long)start * this._blockSize)
      return ((long)start * this._blockSize, length);
    if (this._extraDevices > 0)
      throw new NotSupportedException("its contents are on another device, which is not supported");
    throw new InvalidDataException("its contents lie past the end of the image");
  }

  /// <summary>
  /// The chunks of a file: 4-byte block numbers, or 8-byte entries of high half, device and
  /// low half, in a table that is aligned to its entry size.
  /// </summary>
  private IEnumerable<(long? Offset, long Length)> Chunks(Inode inode) {
    var format = inode.RawAddress & 0xFFFF;
    if ((format & ~0x7Fu) != 0)
      throw new NotSupportedException($"its chunks have the unknown format 0x{format:X}");

    var chunkSize = (long)this._blockSize << (int)(format & 0x1F);
    var hasIndexes = (format & 0x20) != 0;
    var addressMask = hasIndexes && (format & 0x40) != 0 ? NullAddress48 : NullAddress32;
    var entrySize = hasIndexes ? 8 : 4;
    var table = (inode.Body + entrySize - 1) / entrySize * entrySize;
    var count = (inode.Size - 1) / chunkSize + 1;
    if (table > this._data.Length || count > (this._data.Length - table) / entrySize)
      throw new InvalidDataException("its chunk table lies past the end of the image");

    for (var i = 0L; i < count; ++i) {
      var at = table + i * entrySize;
      var length = Math.Min(chunkSize, inode.Size - i * chunkSize);
      ulong block;
      if (hasIndexes) {
        block = (this._data.ReadUInt32(at + 4) | (ulong)this._data.ReadUInt16(at) << 32) & addressMask;
        if (block != addressMask && this._data.ReadUInt16(at + 2) != 0)
          throw new NotSupportedException("its contents are on another device, which is not supported");
      } else {
        block = this._data.ReadUInt32(at);
      }
      yield return this.Piece(block == addressMask ? null : block, length);
    }
  }

  /// <summary>The contents of a folder or a link, which have to fit into memory.</summary>
  private byte[] ReadSmall(Inode inode) {
    var pieces = this.Pieces(inode).ToList();
    if (inode.Size > this._data.Length || pieces.Any(p => p.Offset is null))
      throw new InvalidDataException("its contents are missing");
    return this.ReadAll(inode, pieces);
  }

  private byte[] ReadAll(Inode inode, List<(long? Offset, long Length)> pieces) {
    if (inode.Size > Array.MaxLength)
      throw new NotSupportedException($"its {inode.Size:N0} bytes do not fit into memory");

    var result = new byte[inode.Size];
    var at = 0;
    foreach (var (offset, length) in pieces) {
      if (offset is { } from)
        this._data.Read(from, result.AsSpan(at, (int)length));
      at += (int)length;
    }
    return result;
  }

  // Each directory block is packed as: [erofs_dirent[] headers][name bytes].
  // erofs_dirent is 12 bytes: nid (u64) @0, nameoff (u16) @8, file_type (u8) @10,
  // reserved (u8) @11. The first entry's nameoff equals the header-array byte length,
  // so the entry count is firstNameOff / 12. A name extends from its nameoff to the
  // next entry's nameoff (or the block end for the last entry), trimmed at NUL.
  // A large directory restarts this in every block.
  private List<(ulong Nid, string Name)> ReadDirectory(byte[] contents, string path) {
    var result = new List<(ulong, string)>();
    ReadOnlySpan<byte> previous = [];
    for (var start = 0; start < contents.Length; start += this._blockSize) {
      var block = contents.AsSpan(start, Math.Min(this._blockSize, contents.Length - start));
      var headers = block.Length < DirentSize ? 0 : BinaryPrimitives.ReadUInt16LittleEndian(block[8..]);
      if (headers < DirentSize || headers % DirentSize != 0 || headers > block.Length)
        throw new InvalidDataException("the list of its entries is damaged");

      for (var at = 0; at < headers; at += DirentSize) {
        var nameStart = BinaryPrimitives.ReadUInt16LittleEndian(block[(at + 8)..]);
        var nameEnd = at + DirentSize < headers ? BinaryPrimitives.ReadUInt16LittleEndian(block[(at + DirentSize + 8)..]) : block.Length;
        if (nameStart < headers || nameEnd < nameStart || nameEnd > block.Length)
          throw new InvalidDataException("the list of its entries is damaged");

        var name = block[nameStart..nameEnd];
        if (name.IndexOf((byte)0) is >= 0 and var end)
          name = name[..end];
        if (name.IsEmpty || name.Contains((byte)'/'))
          throw new InvalidDataException("the list of its entries is damaged");
        // Every entry can still be read, but Linux, which searches by halves, misses some.
        if (name.SequenceCompareTo(previous) <= 0)
          this.Damaged($"the entries of '{Shorten(path)}/' are not in order");
        previous = name;
        if (name.SequenceEqual("."u8) || name.SequenceEqual(".."u8)) continue;

        result.Add((BinaryPrimitives.ReadUInt64LittleEndian(block[at..]), Encoding.UTF8.GetString(name)));
      }
    }
    return result;
  }

  /// <summary>
  /// Checks that the contents of <paramref name="entry" /> can be read whole.
  /// </summary>
  /// <exception cref="InvalidDataException">The image does not hold them, or not all of them.</exception>
  /// <exception cref="NotSupportedException">They are compressed or on another device.</exception>
  public void EnsureReadable(Entry entry) => _ = this.Locate(entry);

  private (Inode Inode, List<(long? Offset, long Length)> Pieces) Locate(Entry entry) {
    ArgumentNullException.ThrowIfNull(entry);
    try {
      var inode = this.ReadInode(entry.Nid);
      return (inode, this.Pieces(inode).ToList());
    } catch (InvalidDataException e) {
      throw new InvalidDataException($"EROFS: '{entry.Path}': {e.Message}.", e);
    } catch (NotSupportedException e) {
      throw new NotSupportedException($"EROFS: '{entry.Path}': {e.Message}.", e);
    }
  }

  /// <summary>
  /// Extracts the raw bytes of a given entry.
  /// </summary>
  /// <exception cref="InvalidDataException">The image does not hold all of them.</exception>
  /// <exception cref="NotSupportedException">They are compressed, on another device, or too many for an array.</exception>
  public byte[] ExtractFile(Entry entry) {
    var (inode, pieces) = this.Locate(entry);
    return this.ReadAll(inode, pieces);
  }

  /// <summary>
  /// Writes the contents of <paramref name="entry" /> to an empty, seekable <paramref name="output" />;
  /// holes stay holes where the file system allows it.
  /// </summary>
  /// <exception cref="InvalidDataException">The image does not hold all of them; nothing is written.</exception>
  /// <exception cref="NotSupportedException">They are compressed or on another device; nothing is written.</exception>
  public void CopyTo(Entry entry, Stream output) {
    ArgumentNullException.ThrowIfNull(output);
    var (inode, pieces) = this.Locate(entry);
    var at = 0L;
    foreach (var (offset, length) in pieces) {
      if (offset is { } from) {
        output.Position = at;
        this._data.CopyTo(from, output, length);
      }
      at += length;
    }
    if (output.Length < inode.Size)
      output.SetLength(inode.Size);
  }
}
