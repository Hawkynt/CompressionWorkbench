#pragma warning disable CS1591
using System.Buffers.Binary;
using System.Text;
using Compression.Core.Dictionary.Lz4;
using Compression.Core.Dictionary.Lzo;
using Compression.Core.DiskImage;
using Compression.Core.Streams;

namespace FileSystem.F2fs;

/// <summary>
/// Reads F2FS volumes in the state of their newest checkpoint: folders in inodes and in blocks, files
/// in inodes, in blocks, with holes, and compressed (LZO, LZ4, zstd).
/// </summary>
public sealed class F2fsReader : IDisposable {
  private const int DirectoryEntrySize = 11;
  private const int CompressedHeaderSize = 24;

  private readonly ImageAccessor _data;
  private readonly List<F2fsEntry> _entries = [];

  /// <summary>
  /// Gets the entries.
  /// </summary>
  public IReadOnlyList<F2fsEntry> Entries => this._entries;

  /// <summary>
  /// Initializes a new instance of <see cref="F2fsReader"/>.
  /// </summary>
  public F2fsReader(Stream stream, bool leaveOpen = true) {
    ArgumentNullException.ThrowIfNull(stream);
    if (stream.CanSeek) stream.Position = 0;
    // Blocks are pulled on demand: the metadata a walk touches is a small
    // fraction of a volume whose data area may run to gigabytes.
    this._data = new ImageAccessor(stream, leaveOpen);
    this.Volume = new(this._data);
    this.Unsupported = this.Volume.Unsupported;
    this.ReadTree();
  }

  internal F2fsVolume Volume { get; }

  /// <summary>What is wrong with the volume or its folders, or null. A damaged file is reported when it is read;
  /// reading the files may show more damage of the volume.</summary>
  internal string? Damage => this.Volume.Damage ?? this._damage;

  private string? _damage;

  /// <summary>What of the volume is not listed although nothing is wrong with it, or null.</summary>
  internal string? Unsupported { get; private set; }

  /// <summary>Total size of the backing image in bytes.</summary>
  public long Length => this._data.Length;

  /// <summary>Block size of the volume, from the superblock.</summary>
  public int BlockSize => F2fsVolume.BlockSize;

  /// <summary>First block of the main area; everything below it is metadata.</summary>
  public long MainAreaStart => (long)this.Volume.MainBlock * F2fsVolume.BlockSize;

  #region folders

  private void ReadTree() {
    var folders = new HashSet<uint> { F2fsWriter.RootIno };
    var inodes = new HashSet<uint> { F2fsWriter.RootIno };
    var waiting = new Stack<F2fsEntry>();
    this.ReadFolder(F2fsWriter.RootIno, "", waiting);
    while (waiting.TryPop(out var entry)) {
      this._entries.Add(entry);
      inodes.Add(entry.NodeId);
      if (!entry.IsDirectory) continue;
      if (folders.Add(entry.NodeId)) this.ReadFolder(entry.NodeId, entry.Name + "/", waiting);
      else this._damage ??= $"the folder '{entry.Name}' has a second name";
    }
    if (this.Damage is not null || this.Unsupported is not null || this.Volume.HasOrphans) return;
    // A name that was lost leaves its inode behind.
    var known = inodes.Count + this.Volume.QuotaInodes.Count(i => !inodes.Contains(i));
    if (known != this.Volume.InodeCount)
      this._damage = $"it counts {this.Volume.InodeCount:N0} files and folders, but {known:N0} were found";
  }

  /// <summary>Puts the entries of a folder on the stack, the first one on top.</summary>
  private void ReadFolder(uint nid, string path, Stack<F2fsEntry> waiting) {
    var found = new List<F2fsEntry>();
    try {
      var inode = new F2fsInode(this.Volume, nid);
      if (!inode.IsDirectory) throw new InvalidDataException($"F2FS: inode {nid} is no folder.");
      if (inode.IsEncrypted) {
        this.Unsupported ??= $"the folder '/{path.TrimEnd('/')}' is encrypted";
        return;
      }
      if (inode.HasInlineFolder) {
        var (area, slots) = inode.InlineEntries();
        this.ParseEntries(area, slots, inode, path, found);
      } else {
        foreach (var block in inode.Blocks())
          if (!block.IsNode)
            this.ParseEntries(this.Volume.ReadBlock(block.Address)!, F2fsWriter.NrDentryInBlock, inode, path, found);
      }
    } catch (InvalidDataException e) {
      this._damage ??= $"the folder '/{path.TrimEnd('/')}' cannot be read whole ({Reason(e)})";
    } catch (NotSupportedException e) {
      this.Unsupported ??= $"the folder '/{path.TrimEnd('/')}' cannot be read whole ({Reason(e)})";
    } finally {
      for (var i = found.Count - 1; i >= 0; --i) waiting.Push(found[i]);
    }
  }

  private static string Reason(Exception e) => e.Message.Replace("F2FS: ", "", StringComparison.Ordinal).TrimEnd('.');

  /// <summary>
  /// Reads a set of folder entries, in an inode or in a block of their own: a bitmap of the slots in
  /// use, a gap, the entries, and the names, which take a slot for every eight bytes.
  /// </summary>
  private void ParseEntries(byte[] area, int slots, F2fsInode folder, string path, List<F2fsEntry> found) {
    var names = area.Length - slots * F2fsWriter.SlotLen;
    var entries = names - slots * DirectoryEntrySize;
    for (var i = 0; i < slots;) {
      if ((area[i / 8] & 1 << i % 8) == 0) {
        ++i;
        continue;
      }
      var entry = area.AsSpan(entries + i * DirectoryEntrySize, DirectoryEntrySize);
      var hash = BinaryPrimitives.ReadUInt32LittleEndian(entry);
      var nid = BinaryPrimitives.ReadUInt32LittleEndian(entry[4..]);
      var length = BinaryPrimitives.ReadUInt16LittleEndian(entry[8..]);
      var type = entry[10];
      if (length is 0 or > 255 || i * F2fsWriter.SlotLen + length > slots * F2fsWriter.SlotLen) {
        this._damage ??= $"the folder '/{path.TrimEnd('/')}' has a name of an impossible length";
        ++i;
        continue;
      }
      var bytes = area.AsSpan(names + i * F2fsWriter.SlotLen, length);
      i += (length + F2fsWriter.SlotLen - 1) / F2fsWriter.SlotLen;
      if (bytes.SequenceEqual("."u8) || bytes.SequenceEqual(".."u8)) continue;

      var name = Encoding.UTF8.GetString(bytes);
      if (bytes.ContainsAny((byte)0, (byte)'/') || !folder.IsCaseFolded && F2fsWriter.F2fsNameHash(bytes) != hash)
        this._damage ??= $"the name '{path}{name}' does not match its hash";
      if (bytes.ContainsAny((byte)0, (byte)'/')) continue;
      found.Add(this.ToEntry(path + name, nid, type));
    }
  }

  private F2fsEntry ToEntry(string name, uint nid, byte type) {
    var isFolder = type == F2fsWriter.FtDir;
    try {
      var inode = new F2fsInode(this.Volume, nid);
      if (inode.IsDirectory != isFolder) this._damage ??= $"'{name}' is a folder in one place and a file in another";
      return new() { Name = name, Size = inode.IsDirectory ? 0 : inode.Size, IsDirectory = inode.IsDirectory, LastModified = inode.Modified, NodeId = nid };
    } catch (Exception e) when (e is InvalidDataException or NotSupportedException) {
      // Whoever reads the entry is told what is wrong with it.
      return new() { Name = name, IsDirectory = isFolder, NodeId = nid };
    }
  }

  #endregion

  #region places

  /// <summary>
  /// The blocks the root directory occupies: its inode and, when its dentries
  /// do not fit inline, the blocks holding them. Nothing in the listing points
  /// at these, so they have to be claimed on their own account.
  /// </summary>
  public IEnumerable<long> RootBlocks() {
    var inode = new F2fsInode(this.Volume, F2fsWriter.RootIno);
    return inode.Blocks().Select(b => (long)b.Address).Prepend(inode.Block);
  }

  /// <summary>
  /// Where an entry's blocks are: its data blocks, and the node blocks that
  /// address them. Both have to survive a wipe — the node blocks are what turn
  /// the data back into a file.
  /// </summary>
  public IEnumerable<(long Block, bool IsData)> EnumerateBlocks(F2fsEntry entry) {
    ArgumentNullException.ThrowIfNull(entry);
    var inode = new F2fsInode(this.Volume, entry.NodeId);
    return inode.Blocks().Where(b => !F2fsInode.StartsCompressedCluster(b))
      .Select(b => ((long)b.Address, !b.IsNode && !entry.IsDirectory)).Prepend((inode.Block, false));
  }

  /// <summary>Whether blocks of the file hold packed content, so that its size says nothing about them.</summary>
  internal bool IsPacked(F2fsEntry entry) => new F2fsInode(this.Volume, entry.NodeId).IsCompressed;

  /// <summary>Every block of file content and the place in the image of the address that names it.</summary>
  internal IEnumerable<(long Block, long AddressField)> DataAddresses()
    => this._entries.Where(e => !e.IsDirectory).SelectMany(e => new F2fsInode(this.Volume, e.NodeId).Blocks())
      .Where(b => !b.IsNode && b.Field != 0).Select(b => ((long)b.Address, b.Field));

  /// <summary>Why the volume cannot be changed in place, or null.</summary>
  internal string? EditObstacle {
    get {
      if ((this.Damage ?? this.Unsupported ?? this.Volume.EditObstacle) is { } reason) return reason;
      try {
        return this._entries.Select(e => e.NodeId).Append(F2fsWriter.RootIno).All(n => new F2fsInode(this.Volume, n).IsPlain)
          ? null : "only volumes this library wrote can be changed in place";
      } catch (InvalidDataException e) {
        return Reason(e);
      }
    }
  }

  #endregion

  #region files

  /// <summary>
  /// Decodes the supplied input.
  /// </summary>
  public byte[] Extract(F2fsEntry entry) {
    ArgumentNullException.ThrowIfNull(entry);
    var size = this.SizeOf(entry);
    if (size > Array.MaxLength)
      throw new IOException(
        $"F2FS: '{entry.Name}' is {size:N0} bytes, past the array limit; use ExtractTo.");
    this.EnsureReadable(entry);

    using var target = new MemoryStream((int)size);
    this.ExtractTo(entry, target);
    return target.ToArray();
  }

  /// <summary>The file's logical size, straight from its inode.</summary>
  public long SizeOf(F2fsEntry entry) {
    ArgumentNullException.ThrowIfNull(entry);
    return entry.IsDirectory ? 0 : this.Open(entry).Size;
  }

  /// <summary>Follows a file to every block of it, so that nothing is written of one that is not whole.</summary>
  /// <exception cref="InvalidDataException">A part of the file is missing.</exception>
  /// <exception cref="NotSupportedException">The file is encrypted, or packed in a way that is not known.</exception>
  internal void EnsureReadable(F2fsEntry entry) {
    var inode = this.Open(entry);
    Named(entry, () => {
      if (inode.HasInlineData) {
        _ = inode.InlineContent;
        return 0;
      }
      if (!inode.IsCompressed) return inode.Blocks().Count();
      foreach (var _ in this.Pieces(inode)) { }
      return 0;
    });
  }

  private F2fsInode Open(F2fsEntry entry) => Named(entry, () => {
    var inode = new F2fsInode(this.Volume, entry.NodeId);
    if (inode.IsEncrypted) throw new NotSupportedException("F2FS: the file is encrypted.");
    if (inode.Size < 0 || inode.Size > inode.MaximumSize) throw new InvalidDataException("F2FS: the file has an impossible size.");
    return inode;
  });

  /// <summary>Says which file it is that something is wrong with.</summary>
  private static T Named<T>(F2fsEntry entry, Func<T> read) {
    try {
      return read();
    } catch (InvalidDataException e) {
      throw new InvalidDataException($"F2FS: '{entry.Name}' cannot be read: {Reason(e)}.", e);
    } catch (NotSupportedException e) {
      throw new NotSupportedException($"F2FS: '{entry.Name}' cannot be read: {Reason(e)}.", e);
    }
  }

  /// <summary>
  /// Writes <paramref name="entry" />'s contents into <paramref name="destination" />
  /// block by block, following the inode's node tree. Returns the byte count.
  /// </summary>
  public long ExtractTo(F2fsEntry entry, Stream destination) {
    ArgumentNullException.ThrowIfNull(entry);
    ArgumentNullException.ThrowIfNull(destination);
    if (entry.IsDirectory) return 0;

    var inode = this.Open(entry);
    return Named(entry, () => {
      if (inode.HasInlineData) {
        destination.Write(inode.InlineContent);
        return inode.Size;
      }
      long written = 0;
      foreach (var (at, bytes) in this.Pieces(inode)) {
        if (at >= inode.Size) break;
        WriteHole(destination, at - written);
        var length = (int)Math.Min(bytes.Length, inode.Size - at);
        destination.Write(bytes, 0, length);
        written = at + length;
      }
      WriteHole(destination, inode.Size - written);
      return inode.Size;
    });
  }

  /// <summary>Writes zeros, or leaves the hole a hole where the target is a file that ends here.</summary>
  private static void WriteHole(Stream destination, long length) {
    if (length <= 0) return;
    if (destination is FileStream { CanSeek: true } file && file.Position == file.Length) {
      file.SetLength(file.Length + length);
      file.Position = file.Length;
      return;
    }
    var zeros = new byte[64 * 1024];
    for (; length > 0; length -= zeros.Length) destination.Write(zeros, 0, (int)Math.Min(zeros.Length, length));
  }

  /// <summary>The content of a file with its place there; what is left out is a hole.</summary>
  private IEnumerable<(long At, byte[] Bytes)> Pieces(F2fsInode inode) {
    var packed = new MemoryStream();
    long cluster = -1;
    foreach (var block in inode.Blocks()) {
      if (block.IsNode) continue;
      if (cluster >= 0 && block.Index / inode.ClusterBlocks != cluster) {
        yield return (cluster * inode.ClusterBlocks * F2fsVolume.BlockSize, Unpack(inode, packed));
        cluster = -1;
      }
      if (F2fsInode.StartsCompressedCluster(block)) {
        cluster = block.Index / inode.ClusterBlocks;
        packed.SetLength(0);
        continue;
      }
      var bytes = this.Volume.ReadBlock(block.Address)!;
      if (cluster < 0) yield return (block.Index * F2fsVolume.BlockSize, bytes);
      else packed.Write(bytes);
    }
    if (cluster >= 0) yield return (cluster * inode.ClusterBlocks * F2fsVolume.BlockSize, Unpack(inode, packed));
  }

  /// <summary>Unpacks a cluster: the packed length, a checksum, reserved space, and the packed bytes.</summary>
  private static byte[] Unpack(F2fsInode inode, MemoryStream packed) {
    var bytes = packed.GetBuffer().AsSpan(0, (int)packed.Length);
    if (bytes.Length < CompressedHeaderSize) throw new InvalidDataException("F2FS: a compressed cluster is empty.");
    var length = BinaryPrimitives.ReadUInt32LittleEndian(bytes);
    if (length > bytes.Length - CompressedHeaderSize) throw new InvalidDataException("F2FS: a compressed cluster is longer than its blocks.");
    var data = bytes.Slice(CompressedHeaderSize, (int)length);
    if (inode.HasCompressionChecksum && F2fsWriter.F2fsCrc32(F2fsWriter.F2fsMagic, data) != BinaryPrimitives.ReadUInt32LittleEndian(bytes[4..]))
      throw new InvalidDataException("F2FS: a compressed cluster has a wrong checksum.");

    var size = inode.ClusterBlocks * F2fsVolume.BlockSize;
    byte[] result;
    switch (inode.CompressionMethod) {
      case 0: result = Lzo1xDecompressor.Decompress(data, size); break;
      case 1: result = Lz4BlockDecompressor.Decompress(data, size); break;
      case 2:
        using (var input = new MemoryStream(data.ToArray(), writable: false))
        using (var zstd = new FileFormat.Zstd.ZstdStream(input, CompressionStreamMode.Decompress, leaveOpen: true))
        using (var output = new MemoryStream(size)) {
          zstd.CopyTo(output);
          result = output.ToArray();
        }
        break;
      case 3: throw new NotSupportedException("F2FS: the file is packed with LZO-RLE, which is not supported.");
      default: throw new InvalidDataException($"F2FS: the file is packed with an unknown method ({inode.CompressionMethod}).");
    }
    return result.Length == size ? result : throw new InvalidDataException("F2FS: a compressed cluster has a wrong length.");
  }

  #endregion

  /// <summary>
  /// Releases resources held by this instance.
  /// </summary>
  public void Dispose() => this._data.Dispose();
}
