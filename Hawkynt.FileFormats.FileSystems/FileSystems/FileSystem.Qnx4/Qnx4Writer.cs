#pragma warning disable CS1591
using System.Buffers.Binary;
using System.Text;
using Compression.Core.DiskImage;
using FileSystem.MinixFs;
using static FileSystem.Qnx4.Qnx4Layout;

namespace FileSystem.Qnx4;

/// <summary>
/// Writes QNX4 volumes as the <c>dinit</c> of QNX lays them out: boot block (empty here), superblock,
/// bitmap, root folder, inode file, files. Folders come from the paths of the files.
/// </summary>
/// <remarks>The layout is in <c>docs/QNX4-ON-DISK.md</c>.</remarks>
public sealed class Qnx4Writer {
  private const uint BitmapStart = 2;
  private const uint RootBlocks = 8;
  private const uint InodeFileBlocks = 16;
  private const uint LostFoundBlocks = 16;
  private const uint BitsPerBlock = BlockSize * 8;

  /// <summary>A file's payload: held inline, or opened on demand when it is too large to hold.</summary>
  private readonly record struct FileEntry(string Name, long Size, byte[]? Data, Func<Stream>? Opener, uint Time);

  private readonly List<FileEntry> _files = [];
  private readonly uint _now = (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds();

  /// <summary>Adds a file under a path. Names hold up to 505 bytes.</summary>
  public void AddFile(string name, byte[] data) {
    ArgumentNullException.ThrowIfNull(data);
    this.AddFile(name, data, this._now);
  }

  internal void AddFile(string name, byte[] data, uint time) => this.Add(new FileEntry(name, data.LongLength, data, null, time));

  /// <summary>
  /// Adds a file whose bytes are produced on demand. <paramref name="size" /> must
  /// match what <paramref name="openStream" /> yields; the layout is settled from
  /// it before a byte is read.
  /// </summary>
  public void AddStreamingFile(string name, long size, Func<Stream> openStream) {
    ArgumentNullException.ThrowIfNull(openStream);
    ArgumentOutOfRangeException.ThrowIfNegative(size);
    this.Add(new FileEntry(name, size, null, openStream, this._now));
  }

  private void Add(FileEntry file) {
    ArgumentNullException.ThrowIfNull(file.Name);
    if (MinixName.Split(file.Name, LongNameBytes).Count > 0) this._files.Add(file);
  }

  /// <summary>Writes the volume with all files.</summary>
  public void WriteTo(Stream output) {
    ArgumentNullException.ThrowIfNull(output);
    if (!output.CanSeek || !output.CanRead || output.Position != 0 || output.Length != 0) {
      using var image = new MemoryStream();
      this.WriteTo(image);
      image.WriteTo(output);
      return;
    }

    var places = this.LayOut(output);
    // A name that is there twice belongs to the last one.
    var last = new Dictionary<string, int>(StringComparer.Ordinal);
    for (var i = 0; i < places.Count; ++i) last[FullName(places[i].File.Name)] = i;
    foreach (var index in last.Values) {
      var (file, runs) = places[index];
      using var source = file.Data is { } data ? new MemoryStream(data, writable: false) : file.Opener!();
      var left = file.Size;
      foreach (var run in runs) {
        output.Position = (long)run.Block * BlockSize;
        left -= Copy(source, output, Math.Min(left, (long)run.Count * BlockSize));
      }
    }
    output.Position = output.Length;
    output.Flush();
  }

  /// <summary>
  /// Writes everything but the content of the files. The bitmap has to be just as long as the
  /// volume needs, and that shows only once all is placed.
  /// </summary>
  private List<(FileEntry File, IReadOnlyList<Qnx4Run> Runs)> LayOut(Stream output) {
    (List<(FileEntry File, IReadOnlyList<Qnx4Run> Runs)> Places, uint End) Try(uint bitmapBlocks, uint atLeast) {
      output.SetLength(0);
      this.WriteEmpty(output, bitmapBlocks);
      return Qnx4Editor.Edit(output, editor => {
        var result = this._files.ConvertAll(f => (File: f, Runs: editor.Add(f.Name, f.Size, f.Time)));
        return (result, editor.GrowTo(atLeast));
      }, grows: true);
    }

    var bitmap = this.BitmapBlocks();
    var (places, end) = Try(bitmap, 0);
    var needed = (end + BitsPerBlock - 1) / BitsPerBlock;
    if (needed == bitmap) return places;
    try {
      (places, end) = Try(needed, 0);
      if ((end + BitsPerBlock - 1) / BitsPerBlock == needed) return places;
    } catch (IOException) {
      // The files fit one bitmap less only without what the longer bitmap took.
    }
    return Try(needed + 1, needed * BitsPerBlock + 8).Places;
  }

  private static string FullName(string name) => string.Join('/', MinixName.Split(name, LongNameBytes));

  private static long Copy(Stream source, Stream output, long length) {
    var buffer = new byte[64 * 1024];
    var done = 0L;
    while (done < length) {
      var count = source.Read(buffer, 0, (int)Math.Min(buffer.Length, length - done));
      if (count <= 0) throw new EndOfStreamException("QNX4: a file ended before its length.");
      output.Write(buffer, 0, count);
      done += count;
    }
    return done;
  }

  /// <summary>The length of a bitmap that reaches every block the files can need.</summary>
  private uint BitmapBlocks() {
    var blocks = BitmapStart + RootBlocks + InodeFileBlocks + LostFoundBlocks;
    var total = (long)blocks;
    var folders = new HashSet<string>(StringComparer.Ordinal);
    foreach (var file in this._files) {
      var parts = MinixName.Split(file.Name, LongNameBytes);
      for (var i = 1; i < parts.Count; ++i) folders.Add(string.Join('/', parts[..i]));
      // Its blocks, a block for a long name, a record in a folder and one in .inodes.
      total += (file.Size + BlockSize - 1) / BlockSize + (Encoding.UTF8.GetByteCount(parts[^1]) > LinkNameBytes ? 1 : 0);
    }
    total += folders.Count * 10L + (this._files.Count + folders.Count) / 2 + 64;
    return (uint)Math.Min(int.MaxValue / BitsPerBlock, total / BitsPerBlock + 1);
  }

  /// <summary>What <c>dinit</c> leaves behind, but for its boot program.</summary>
  private void WriteEmpty(Stream output, uint bitmapBlocks) {
    var root = BitmapStart + bitmapBlocks;
    var inodes = root + RootBlocks;
    var used = inodes + InodeFileBlocks + LostFoundBlocks;
    var blocks = (used + 7) / 8 * 8;
    var image = new SparseBlockImage(BlockSize, (long)blocks * BlockSize);

    void Inode(long at, string name, ushort mode, byte status, uint first, uint count, uint size, ushort names = 1) {
      var inode = Qnx4Inode.Create(mode, status, this._now);
      Encoding.ASCII.GetBytes(name).CopyTo(inode.Bytes, 0);
      inode.Names = names;
      inode.Size = size;
      if (count > 0) Qnx4Extents.Write(inode, [new Qnx4Run(first, count)], [], static (_, _) => { });
      image.Write(at, inode.Bytes);
    }
    void Link(long at, ReadOnlySpan<byte> name, int index, byte status = FileLink, uint block = SuperBlock) {
      var record = new byte[InodeSize];
      name.CopyTo(record);
      BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(LinkBlock), ExtentValueFor(block));
      record[LinkIndex] = (byte)index;
      record[InStatus] = status;
      image.Write(at, record);
    }

    const ushort readOnly = 0x8124;
    const ushort ownerOnly = 0x8180;
    Inode(RootAt, "/", FolderMode, FileUsed | FileClean, root, RootBlocks, RootBlocks * BlockSize, names: 3);
    Inode(InodeFileAt, "", readOnly, FileUsed | FileInode, inodes, InodeFileBlocks, InodeFileBlocks * BlockSize);
    Inode(RootAt + 2 * InodeSize, "", ownerOnly, FileUsed | FileInode, 0, 0, 0);
    Inode(RootAt + 3 * InodeSize, "", ownerOnly, FileUsed | FileInode, 0, 0, 0);

    var at = (long)root * BlockSize;
    Link(at, SelfName(RootBlocks), 0);
    Link(at + InodeSize, ".."u8, 0);
    Inode(at + 2 * InodeSize, BitmapName, readOnly, FileUsed, BitmapStart, bitmapBlocks, blocks / 8);
    Link(at + 3 * InodeSize, Encoding.ASCII.GetBytes(InodesName), 1);
    Link(at + 4 * InodeSize, Encoding.ASCII.GetBytes(BootName), 2);
    Link(at + 5 * InodeSize, Encoding.ASCII.GetBytes(AlternateBootName), 3);
    Link(at + 6 * InodeSize, Encoding.ASCII.GetBytes(LostFoundName), LostFoundIndex, FileBusy);
    image[at + 6 * InodeSize + LinkHiddenStatus] = FileLink;
    // The next record is free; with nothing but zeros in it QNX would not see the one behind it.
    image[at + 7 * InodeSize + InStatus] = FileModified;
    Inode(at + 8 * InodeSize, LongNamesName, readOnly, FileUsed, 0, 0, 0);
    image.Write((long)inodes * BlockSize, InodeFileMark);

    var lostFound = inodes + InodeFileBlocks;
    Inode(RootAt + LostFoundIndex * InodeSize, "", FolderMode, FileUsed | FileInode, lostFound, LostFoundBlocks, LostFoundBlocks * BlockSize, names: 2);
    Link((long)lostFound * BlockSize, SelfName(LostFoundBlocks), LostFoundIndex);
    Link((long)lostFound * BlockSize + InodeSize, ".."u8, 0, block: root);

    // The editor, which puts the files in, writes the other bits.
    for (var block = 0u; block < used; ++block) image[(long)BitmapStart * BlockSize + (block >> 3)] |= (byte)(1 << (int)(block & 7));
    image.WriteTo(output);
  }
}
