using System.Buffers;
using System.Buffers.Binary;
using System.Text;
using Compression.Core.Deflate;
using Compression.Core.Dictionary.Lz4;
using Compression.Core.Streams;
using FileFormat.Bzip2;
using FileFormat.Xz;
using FileFormat.Zlib;
using FileFormat.Zstd;

namespace FileFormat.Dar;

/// <summary>
/// Writes a DAR archive in format 11.3 (<c>docs/DAR-ON-DISK.md</c>, section 10): one slice or a
/// slice set cut at <c>-s</c>/<c>-S</c> sizes, with or without tape marks, stored or compressed per
/// file. File data streams from its source to the slices, so memory stays bounded whatever the
/// input size; only the catalogue, which grows with the number of entries, is held in memory.
/// </summary>
internal static class DarWriter {
  /// <summary>What an <see cref="Item"/> is.</summary>
  public enum ItemKind { File, Directory, Symlink }

  /// <summary>One item to store. <see cref="Open"/> and <see cref="Length"/> describe a file's data;
  /// <see cref="LinkTarget"/> a symlink's target.</summary>
  public sealed record Item(string Path, ItemKind Kind, ushort Permissions, DateTime Modified, DateTime Accessed) {
    public Func<Stream>? Open { get; init; }
    public long Length { get; init; }
    public string? LinkTarget { get; init; }
    public ulong Uid { get; init; }
    public ulong Gid { get; init; }
    public DateTime? Changed { get; init; }

    /// <summary>
    /// Files with the same key are names of one hard-linked inode (section 9, <c>m</c> entries): the
    /// first name in catalogue order carries the inode, its data and attributes, the others refer to
    /// it. A key only one item carries is written as a plain file.
    /// </summary>
    public ulong? HardLink { get; init; }

    /// <summary>An entry carried over from an existing archive, written back exactly as it was stored.</summary>
    public Kept? Kept { get; init; }

    /// <summary>A regular file whose content is <paramref name="data"/>.</summary>
    public static Item FromBytes(string path, byte[] data, ushort permissions, DateTime modified, DateTime accessed)
      => new(path, ItemKind.File, permissions, modified, accessed) { Open = () => new MemoryStream(data, writable: false), Length = data.LongLength };
  }

  /// <summary>
  /// An entry carried over unchanged by an edit: its inode bytes as the catalogue stored them, and
  /// for a file its stored (compressed, unescaped) data, size, data flags, compression letter and
  /// checksum, copied rather than recompressed.
  /// </summary>
  public sealed record Kept(byte[] RawInode) {
    /// <summary>
    /// The inode's flag byte to its last date. When set, the inode is written as this head followed
    /// by the EA and FSA fields of <see cref="Ea"/>, <see cref="FsaFamilies"/> and <see cref="Fsa"/>
    /// at their new offsets, and <see cref="RawInode"/> is not used.
    /// </summary>
    public byte[]? InodeHead { get; init; }

    /// <summary>Saved extended attributes (EA status full), or <see langword="null"/>.</summary>
    public Attributes? Ea { get; init; }

    /// <summary>The FSA families of an inode whose FSA status is not none, or <see langword="null"/>.</summary>
    public ulong? FsaFamilies { get; init; }

    /// <summary>Saved file-system specific attributes (FSA status full), or <see langword="null"/>.</summary>
    public Attributes? Fsa { get; init; }

    public Func<Stream>? OpenStored { get; init; }
    public ulong Size { get; init; }
    public ulong StorageSize { get; init; }
    public byte DataFlags { get; init; }
    public char Algorithm { get; init; } = 'n';
    public byte[]? Checksum { get; init; }
  }

  /// <summary>An EA or FSA block carried over: the size the catalogue records, the clear bytes and their checksum.</summary>
  public sealed record Attributes(ulong Size, byte[] Clear, byte[] Checksum);

  /// <summary>How to write.</summary>
  /// <param name="Algorithm">Compression letter (<see cref="AlgorithmFor"/>).</param>
  /// <param name="Level">Compression level, or <see langword="null"/> for the codec's default.</param>
  /// <param name="TapeMarks">Whether to write the escape layer dar's sequential reading relies on.</param>
  /// <param name="SliceSize">Size of every slice file, 0 for one slice of any size.</param>
  /// <param name="FirstSliceSize">Size of the first slice when it differs, 0 otherwise.</param>
  /// <param name="BlockSize">Compress in dar's block mode, this many clear bytes per independently
  /// compressed block (dar's <c>-z algo:level:size</c>); 0 for streaming mode.</param>
  public sealed record Settings(char Algorithm = 'n', int? Level = null, bool TapeMarks = false, long SliceSize = 0, long FirstSliceSize = 0, int BlockSize = 0) {
    /// <summary>Files up to this size are compressed in memory first, so they can be stored as-is
    /// when compression would not shrink them; larger ones are compressed on the fly.</summary>
    public int InMemoryLimit { get; init; } = 4 << 20;

    /// <summary>Password encryption (dar's <c>-K</c>), or <see langword="null"/> for none.</summary>
    public Encryption? Encryption { get; init; }

    /// <summary>The in-place path the catalogue records (dar's <c>-R</c> root, or <c>.</c>).</summary>
    public string InPlace { get; init; } = ".";

    /// <summary>The root directory's inode bytes to record, or <see langword="null"/> for a fresh one.</summary>
    public byte[]? RootInode { get; init; }

    /// <summary>
    /// Keep <see cref="BlockSize"/> as given, as an edit must: carried-over data was compressed under
    /// it. An added xz or zstd file too large for one stream is then stored instead of switching
    /// the whole archive to block mode.
    /// </summary>
    public bool FixedBlockSize { get; init; }
  }

  /// <summary>
  /// Password encryption (section 12): the cipher letter (<see cref="DarCrypto.CipherFor"/>), the
  /// password, and for the block ciphers the key derivation (dar's <c>--kdf-param</c>: argon2 with
  /// 10 000 iterations by default, as dar 2.7 built with libargon2 writes) and the clear bytes per
  /// block (dar's <c>-#</c>).
  /// </summary>
  public sealed record Encryption(char Cipher, string Password, char KdfHash = 'a', ulong Iterations = 10000,
      int ClearBlockSize = DarCrypto.DefaultClearBlockSize) {
    /// <summary>
    /// For GnuPG recipients (section 12): the cipher key as it is, and <see cref="CryptedKey"/>,
    /// the OpenPGP message carrying it; <see cref="Password"/> is then not used.
    /// </summary>
    public byte[]? Key { get; init; }

    /// <summary>The OpenPGP message the header records under flag 0x04.</summary>
    public byte[]? CryptedKey { get; init; }

    /// <summary>Whether <see cref="CryptedKey"/> carries signatures (dar's <c>--sign</c>, header flag 0x0200).</summary>
    public bool Signed { get; init; }

    /// <summary>For a signed archive: makes the bytes that follow the catalogue (the signed hash of it) from its clear bytes.</summary>
    public Func<byte[], byte[]>? CatalogueTail { get; init; }
  }

  /// <summary>Compression letters this writer produces, by method name.</summary>
  public static char AlgorithmFor(string? method) => (method ?? "stored").Trim().ToLowerInvariant() switch {
    "" or "stored" or "store" or "none" => 'n',
    "gzip" or "zlib" or "deflate" => 'z',
    "bzip2" or "bz2" => 'y',
    "xz" or "lzma2" => 'x',
    "zstd" or "zstandard" => 'd',
    "lz4" => 'q',
    var other => throw new NotSupportedException($"DAR creation does not support the method '{other}'."),
  };

  private const int CopyBuffer = 1 << 20;

  /// <summary>Writes the archive into <paramref name="output"/>; fails if the slicing in
  /// <paramref name="settings"/> needs a second slice.</summary>
  public static void Write(Stream output, IReadOnlyList<Item> items, Settings settings)
    => Write(n => n == 1 ? output : throw new InvalidOperationException("This DAR archive needs more than one slice; give the writer somewhere to put them."),
      items, settings);

  /// <summary>Writes the archive, opening slice <c>n</c> (1-based) through <paramref name="openSlice"/>.</summary>
  public static void Write(Func<int, Stream> openSlice, IReadOnlyList<Item> items, Settings settings) {
    if (settings.BlockSize < 0 || settings.BlockSize > MaxBlockSize)
      throw new ArgumentOutOfRangeException(nameof(settings), $"DAR compression block size must be between 1 and {MaxBlockSize} bytes.");
    if (settings.Algorithm == 'n')
      settings = settings with { BlockSize = 0 };
    else if (settings.BlockSize == 0 && settings.Algorithm is 'x' or 'd' && !settings.FixedBlockSize
             && items.Any(i => i.Kind == ItemKind.File && i.Length > SingleUnitLimit))
      // The xz and zstd encoders end their stream or frame every 64 MiB and start another, and
      // dar stops reading a unit at the first end: a file that large goes into blocks instead.
      settings = settings with { BlockSize = AutoBlockSize };
    var root = BuildTree(items);
    AssignHardLinks(root);
    var name = NewLabel();
    using var sink = new DarArchiveSink(openSlice, name, settings.SliceSize, settings.FirstSliceSize, settings.TapeMarks);

    var headerFlags = (settings.TapeMarks ? DarArchive.FlagTapeMarks : 0) | (settings.BlockSize > 0 ? DarArchive.FlagCompressionBlockSize : 0);
    var header = new DarVersionHeader(11, 3, settings.Algorithm, "N/A", headerFlags, 0, (ulong)settings.BlockSize);
    DarBlockCipher? cipher = null;
    byte[]? scramble = null;
    if (settings.Encryption is { } encryption) {
      var password = Encoding.UTF8.GetBytes(encryption.Password);
      if (password.Length == 0 && encryption.CryptedKey is null)
        throw new ArgumentException("DAR encryption needs a non-empty password.");
      if (encryption.ClearBlockSize < 1)
        throw new ArgumentOutOfRangeException(nameof(settings), "The DAR encryption block size must be positive.");
      headerFlags |= DarArchive.FlagScrambled;
      if (encryption is { CryptedKey: { } crypted, Key: { } raw }) {
        // GnuPG recipients: the random key as it is, no key derivation (section 12)
        if (encryption.Cipher == 's' || raw.Length != DarCrypto.KeyLength(encryption.Cipher))
          throw new ArgumentException($"A GnuPG-encrypted DAR archive needs a block cipher and a {DarCrypto.KeyLength(encryption.Cipher)}-byte key.");
        cipher = DarCrypto.OpenCipher(encryption.Cipher, raw);
        headerFlags |= DarArchive.FlagCryptedKey | (encryption.Signed ? DarArchive.FlagSigned : 0);
        header = header with { CryptedKey = crypted };
      } else if (encryption.Cipher == 's')
        scramble = password;
      else {
        var (kdf, key) = DarCrypto.NewKey(password, encryption.Cipher, encryption.KdfHash, encryption.Iterations);
        cipher = DarCrypto.OpenCipher(encryption.Cipher, key);
        headerFlags |= DarArchive.FlagKdf;
        header = header with { Kdf = kdf };
      }
      header = header with { Flags = headerFlags, Cipher = encryption.Cipher };
    }
    // The header is written below the encryption and escape layers, in clear.
    sink.Raw(Bytes(header.Write));
    var initialOffset = (ulong)sink.Position;
    if (settings.Encryption is { } begin)
      sink.BeginEncryption(cipher, scramble, begin.ClearBlockSize);
    if (settings.TapeMarks) {
      // Section 6: the data name and the in-place path open the sequential stream.
      sink.Mark((byte)'D');
      sink.Data(name);
      sink.Mark((byte)'P');
      sink.Data(Bytes(s => DarPrimitives.WriteString(s, settings.InPlace)));
    }

    WriteChildren(sink, root, settings);

    var catalogue = new MemoryStream();
    catalogue.Write(name);
    DarPrimitives.WriteString(catalogue, settings.InPlace);
    root.RootInode = settings.RootInode;
    WriteCatalogueDirectory(catalogue, root, "root");
    DarPrimitives.WriteChecksum(catalogue, DarPrimitives.Checksum(catalogue.GetBuffer().AsSpan(0, (int)catalogue.Length), 4));

    if (settings.TapeMarks)
      sink.Mark((byte)'C');
    var catalogueAt = (ulong)sink.Position;
    var catalogueBytes = catalogue.ToArray();
    // a signed GnuPG archive: the signed catalogue hash follows the catalogue in its unit (section 12)
    if (settings.Encryption?.CatalogueTail is { } tail)
      catalogueBytes = [.. catalogueBytes, .. tail(catalogueBytes)];
    sink.Data(settings.Algorithm == 'n' ? catalogueBytes : Compress(settings.Algorithm, catalogueBytes, settings.Level, settings.BlockSize));
    sink.Raw(Bytes(s => DarPrimitives.WriteTerminator(s, catalogueAt)));
    // An encrypted zone ends after the first terminator; the trailer and the last terminator are clear.
    sink.EndEncryption();
    var trailerAt = (ulong)sink.Position;
    var trailerFlags = DarArchive.FlagInitialOffset | headerFlags;
    sink.Raw(Bytes((header with { Flags = trailerFlags, InitialOffset = initialOffset }).Write));
    sink.Raw(Bytes(s => DarPrimitives.WriteTerminator(s, trailerAt)));
    sink.Finish();
  }

  private static byte[] Bytes(Action<Stream> write) {
    using var ms = new MemoryStream();
    write(ms);
    return ms.ToArray();
  }

  private static byte[] NewLabel() {
    // dar fills the label with its clock and process id; any value unique to the archive works.
    var label = new byte[DarSliceHeader.NameLength];
    BinaryPrimitives.WriteInt64LittleEndian(label, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
    Random.Shared.NextBytes(label.AsSpan(8));
    return label;
  }

  // ── Data and tape marks ────────────────────────────────────────────────────

  private static void WriteChildren(DarArchiveSink sink, Node dir, Settings settings) {
    foreach (var child in dir.Children.Values) {
      switch (child.Kind) {
        case ItemKind.File when child.LinkLabel is not null && !child.LinkFirst:
          // a further name of a hard-linked inode: only the reference, inline
          if (settings.TapeMarks)
            InlineEntry(sink, child);
          break;
        case ItemKind.File:
          WriteFile(sink, child, settings);
          WriteAttributes(sink, child, settings);
          break;
        case ItemKind.Directory:
          if (settings.TapeMarks)
            InlineEntry(sink, child);
          WriteAttributes(sink, child, settings);
          WriteChildren(sink, child, settings);
          if (settings.TapeMarks) {
            // End of directory, as its own inline entry.
            sink.Mark((byte)'F');
            sink.Data(WithInlineChecksum([Signature('z')]));
          }
          break;
        case ItemKind.Symlink:
          if (settings.TapeMarks)
            InlineEntry(sink, child);
          WriteAttributes(sink, child, settings);
          break;
      }
    }
  }

  /// <summary>
  /// A carried-over entry's EA and FSA blocks (section 9), after its data: the EAs through the
  /// compression layer as their own unit, the FSAs as they are; with tape marks each between its
  /// mark (<c>E</c>, <c>S</c>) and its checksum mark (<c>r</c>, <c>s</c>).
  /// </summary>
  private static void WriteAttributes(DarArchiveSink sink, Node node, Settings settings) {
    if (node.Item?.Kept is not { } kept)
      return;
    if (kept.Ea is { } ea) {
      if (settings.TapeMarks)
        sink.Mark((byte)'E');
      node.EaOffset = (ulong)sink.Position;
      sink.Data(settings.Algorithm == 'n' ? ea.Clear : Compress(settings.Algorithm, ea.Clear, settings.Level, settings.BlockSize));
      if (settings.TapeMarks) {
        sink.Mark((byte)'r');
        sink.Data(DarPrimitives.EncodeChecksum(ea.Checksum));
      }
    }
    if (kept.Fsa is { } fsa) {
      if (settings.TapeMarks)
        sink.Mark((byte)'S');
      node.FsaOffset = (ulong)sink.Position;
      sink.Data(fsa.Clear);
      if (settings.TapeMarks) {
        sink.Mark((byte)'s');
        sink.Data(DarPrimitives.EncodeChecksum(fsa.Checksum));
      }
    }
  }

  /// <summary>
  /// Numbers the hard-link groups with two or more names, in catalogue order, and marks each
  /// group's first name as the one that carries the inode; a group left with one name is a plain file.
  /// </summary>
  private static void AssignHardLinks(Node root) {
    var names = new List<Node>();
    void Walk(Node dir) {
      foreach (var child in dir.Children.Values)
        if (child.Kind == ItemKind.Directory)
          Walk(child);
        else if (child.Kind == ItemKind.File && child.Item?.HardLink is not null)
          names.Add(child);
    }
    Walk(root);
    ulong next = 0;
    foreach (var group in names.GroupBy(n => n.Item!.HardLink!.Value).Where(g => g.Count() > 1)) {
      var label = next++;
      var first = true;
      foreach (var node in group) {
        node.LinkLabel = label;
        node.LinkFirst = first;
        first = false;
      }
    }
  }

  /// <summary>
  /// A tape mark <c>F</c> and the entry's inline copy (section 6): the catalogue entry without the
  /// fields only known once the data is written — offset, stored size and data checksum — and a
  /// directory with an empty child list, then a 2-byte checksum of those bytes.
  /// </summary>
  private static void InlineEntry(DarArchiveSink sink, Node node) {
    using var ms = new MemoryStream();
    switch (WriteEntryHead(ms, node, node.Name, inline: true) ? node.Kind : (ItemKind?)null) {
      case ItemKind.File:
        DarPrimitives.WriteInfinint(ms, (ulong)node.Size);
        ms.WriteByte(node.DataFlags);
        ms.WriteByte((byte)node.Algorithm);
        break;
      case ItemKind.Directory:
        ms.WriteByte(Signature('z'));
        break;
      case ItemKind.Symlink:
        DarPrimitives.WriteString(ms, node.LinkTarget!);
        break;
    }
    sink.Mark((byte)'F');
    sink.Data(WithInlineChecksum(ms.ToArray()));
  }

  private static byte[] WithInlineChecksum(byte[] entry) {
    using var ms = new MemoryStream(entry.Length + 7);
    ms.Write(entry);
    DarPrimitives.WriteChecksum(ms, DarPrimitives.Checksum(entry, 2));
    return ms.ToArray();
  }

  private static void WriteFile(DarArchiveSink sink, Node node, Settings settings) {
    if (node.Item!.Kept is { } kept) {
      WriteKeptFile(sink, node, kept, settings);
      return;
    }
    var algorithm = settings.Algorithm;
    var declared = node.Item!.Length;
    if (settings.FixedBlockSize && settings.BlockSize == 0 && algorithm is 'x' or 'd' && declared > SingleUnitLimit)
      algorithm = 'n'; // one stream or frame cannot hold it, and the archive's mode stays as it is
    using var source = node.Item.Open?.Invoke() ?? new MemoryStream([], writable: false);
    var checksum = new DarChecksum(DarPrimitives.DataChecksumWidth((ulong)declared));

    if (algorithm != 'n' && declared <= settings.InMemoryLimit) {
      // Small enough to try compressing first and keep whichever is smaller, as dar does.
      var data = ReadExactly(source, declared, node.Path);
      checksum.Update(data);
      var stored = data;
      var used = 'n';
      if (data.Length > 0) {
        var compressed = Compress(algorithm, data, settings.Level, settings.BlockSize);
        if (compressed.Length < data.Length) {
          stored = compressed;
          used = algorithm;
        }
      }
      node.Size = data.LongLength;
      node.Algorithm = used;
      if (settings.TapeMarks)
        InlineEntry(sink, node);
      node.Offset = (ulong)sink.Position;
      sink.Data(stored);
      node.StorageSize = (ulong)stored.LongLength;
    } else {
      // Stored, or too large to hold: stream it, compressed on the fly whatever the outcome.
      node.Size = declared;
      node.Algorithm = declared == 0 ? 'n' : algorithm;
      if (settings.TapeMarks)
        InlineEntry(sink, node);
      node.Offset = (ulong)sink.Position;
      var counter = new SinkStream(sink);
      // Disposing the counter itself is harmless; disposing an encoder ends its unit.
      using (var encoder = node.Algorithm == 'n' ? counter : OpenEncoder(algorithm, counter, settings.Level, settings.BlockSize)) {
        var buffer = ArrayPool<byte>.Shared.Rent(CopyBuffer);
        try {
          int read;
          while ((read = source.Read(buffer, 0, buffer.Length)) > 0) {
            checksum.Update(buffer.AsSpan(0, read));
            if (checksum.Length > declared)
              break;
            encoder.Write(buffer, 0, read);
          }
        } finally {
          ArrayPool<byte>.Shared.Return(buffer);
        }
      }
      if (checksum.Length != declared)
        throw new IOException($"'{node.Path}' changed size while it was being archived ({checksum.Length} bytes read, {declared} expected).");
      node.StorageSize = (ulong)counter.Count;
    }
    node.Checksum = checksum.Value;
    if (settings.TapeMarks) {
      sink.Mark((byte)'R');
      sink.Data(DarPrimitives.EncodeChecksum(node.Checksum));
    }
  }

  /// <summary>A carried-over file: its stored bytes copied as they are, under its own letter, flags and checksum.</summary>
  private static void WriteKeptFile(DarArchiveSink sink, Node node, Kept kept, Settings settings) {
    node.Size = (long)kept.Size;
    node.Algorithm = kept.Algorithm;
    node.DataFlags = kept.DataFlags;
    node.Checksum = kept.Checksum;
    if (settings.TapeMarks)
      InlineEntry(sink, node);
    node.Offset = (ulong)sink.Position;
    var counter = new SinkStream(sink);
    if (kept.OpenStored is { } open) {
      using var stored = open();
      stored.CopyTo(counter, CopyBuffer);
    }
    if ((ulong)counter.Count != kept.StorageSize)
      throw new InvalidDataException($"'{node.Path}' gave {counter.Count} stored bytes, its catalogue entry says {kept.StorageSize}.");
    node.StorageSize = kept.StorageSize;
    if (settings.TapeMarks) {
      sink.Mark((byte)'R');
      sink.Data(DarPrimitives.EncodeChecksum(node.Checksum!));
    }
  }

  private static byte[] ReadExactly(Stream source, long length, string path) {
    if (length > Array.MaxLength)
      throw new NotSupportedException($"'{path}' is too large to hold in memory.");
    var data = new byte[length];
    var at = 0;
    while (at < data.Length) {
      var read = source.Read(data, at, data.Length - at);
      if (read <= 0)
        throw new IOException($"'{path}' ended after {at} of {length} bytes while it was being archived.");
      at += read;
    }
    if (source.ReadByte() >= 0)
      throw new IOException($"'{path}' grew while it was being archived.");
    return data;
  }

  /// <summary>A write-only view of the sink that counts what passes through it, for the codecs.</summary>
  private sealed class SinkStream(DarArchiveSink sink) : Stream {
    public long Count { get; private set; }
    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => this.Count;
    public override long Position { get => this.Count; set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => this.Write(buffer.AsSpan(offset, count));

    public override void Write(ReadOnlySpan<byte> buffer) {
      sink.Data(buffer);
      this.Count += buffer.Length;
    }

    public override void WriteByte(byte value) => this.Write([value]);
  }

  // ── Compression ────────────────────────────────────────────────────────────

  /// <summary>Compresses one unit (a file or the catalogue) in memory.</summary>
  internal static byte[] Compress(char algorithm, byte[] data, int? level, int blockSize = 0) {
    using var output = new MemoryStream();
    using (var encoder = OpenEncoder(algorithm, output, level, blockSize))
      encoder.Write(data);
    return output.ToArray();
  }

  /// <summary>
  /// A streaming encoder for one unit, writing into <paramref name="target"/> (left open). gzip is
  /// a zlib stream, bzip2 a .bz2 stream, xz an .xz stream, zstd a zstd frame sequence, and lz4
  /// dar's block framing with 246 660 clear bytes per block (section 7).
  /// </summary>
  internal static Stream OpenEncoder(char algorithm, Stream target, int? level, int blockSize = 0) => blockSize > 0
    ? new BlockFramingStream(target, blockSize, block => CompressBlock(algorithm, block, level))
    : algorithm switch {
    'z' => new ZlibStream(target, CompressionStreamMode.Compress, (level ?? 6) switch {
      <= 0 => DeflateCompressionLevel.None,
      <= 3 => DeflateCompressionLevel.Fast,
      <= 7 => DeflateCompressionLevel.Default,
      _ => DeflateCompressionLevel.Best,
    }, leaveOpen: true),
    'y' => new Bzip2Stream(target, CompressionStreamMode.Compress, Math.Clamp(level ?? 9, 1, 9), leaveOpen: true),
    'x' => new XzStream(target, CompressionStreamMode.Compress, leaveOpen: true),
    'd' => new ZstdStream(target, CompressionStreamMode.Compress, Math.Clamp(level ?? 3, 1, 19), leaveOpen: true),
    'q' => new BlockFramingStream(target, DarArchive.StreamingBlockSize, block => Lz4BlockCompressor.Compress(block)),
    _ => throw new NotSupportedException($"DAR compression '{algorithm}' cannot be written."),
  };

  /// <summary>One block of block mode (section 7): a whole zlib stream, .bz2, .xz or zstd frame, or a raw LZ4 block.</summary>
  private static byte[] CompressBlock(char algorithm, ReadOnlySpan<byte> block, int? level) {
    if (algorithm == 'q')
      return Lz4BlockCompressor.Compress(block);
    using var output = new MemoryStream();
    using (var encoder = OpenEncoder(algorithm, output, level))
      encoder.Write(block);
    return output.ToArray();
  }

  // The xz and zstd encoders' stream / frame length (XzStream, ZstdStream).
  private const long SingleUnitLimit = 64L << 20;
  private const int AutoBlockSize = 8 << 20;
  private const int MaxBlockSize = 64 << 20;

  /// <summary>dar's block framing: <c>01</c>, an infinint size and the compressed block, per
  /// <paramref name="blockSize"/> clear bytes; <c>02 0</c> at the end.</summary>
  private sealed class BlockFramingStream(Stream target, int blockSize, Func<ReadOnlySpan<byte>, byte[]> compress) : Stream {
    private readonly byte[] _block = new byte[blockSize];
    private int _filled;
    private bool _closed;

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => this.Write(buffer.AsSpan(offset, count));

    public override void Write(ReadOnlySpan<byte> buffer) {
      while (!buffer.IsEmpty) {
        var n = Math.Min(buffer.Length, this._block.Length - this._filled);
        buffer[..n].CopyTo(this._block.AsSpan(this._filled));
        this._filled += n;
        buffer = buffer[n..];
        if (this._filled == this._block.Length)
          this.EmitBlock();
      }
    }

    private void EmitBlock() {
      var block = compress(this._block.AsSpan(0, this._filled));
      target.WriteByte(1);
      DarPrimitives.WriteInfinint(target, (ulong)block.Length);
      target.Write(block);
      this._filled = 0;
    }

    protected override void Dispose(bool disposing) {
      if (disposing && !this._closed) {
        this._closed = true;
        if (this._filled > 0)
          this.EmitBlock();
        target.WriteByte(2);
        DarPrimitives.WriteInfinint(target, 0);
      }
      base.Dispose(disposing);
    }
  }

  // ── Catalogue ──────────────────────────────────────────────────────────────

  private static void WriteCatalogueDirectory(Stream cat, Node dir, string name) {
    WriteEntryHead(cat, dir, name);
    foreach (var child in dir.Children.Values) {
      switch (child.Kind) {
        case ItemKind.Directory:
          WriteCatalogueDirectory(cat, child, child.Name);
          continue;
        case ItemKind.Symlink:
          WriteEntryHead(cat, child, child.Name);
          DarPrimitives.WriteString(cat, child.LinkTarget!);
          continue;
        default:
          if (!WriteEntryHead(cat, child, child.Name))
            continue; // a further name of a hard-linked inode
          DarPrimitives.WriteInfinint(cat, (ulong)child.Size);
          DarPrimitives.WriteInfinint(cat, child.Offset);
          DarPrimitives.WriteInfinint(cat, child.StorageSize);
          cat.WriteByte(child.DataFlags); // holes, dirty; never a delta signature
          cat.WriteByte((byte)child.Algorithm);
          DarPrimitives.WriteChecksum(cat, child.Checksum!);
          continue;
      }
    }
    cat.WriteByte(Signature('z'));
  }

  /// <summary>
  /// Signature, name and inode (section 9) — what every saved entry starts with; a hard-linked
  /// name wrapped in its <c>m</c> entry. Returns <see langword="false"/> for a further name of a
  /// hard-linked inode, which is only the reference (<c>X</c>) and takes nothing after it.
  /// </summary>
  /// <param name="inline">The tape-mark copy (section 6): the EA and FSA fields without offsets and checksums.</param>
  private static bool WriteEntryHead(Stream s, Node node, string name, bool inline = false) {
    if (node.LinkLabel is { } label) {
      s.WriteByte(Signature('m'));
      DarPrimitives.WriteString(s, name);
      DarPrimitives.WriteInfinint(s, label);
      if (!node.LinkFirst) {
        s.WriteByte((byte)'X');
        return false;
      }
      s.WriteByte((byte)'>');
    }
    s.WriteByte(Signature(node.Kind switch { ItemKind.Directory => 'd', ItemKind.Symlink => 'l', _ => 'f' }));
    DarPrimitives.WriteString(s, name);
    if (node.Item?.Kept is { InodeHead: { } head } kept) {
      s.Write(head);
      if (kept.Ea is { } ea) {
        DarPrimitives.WriteInfinint(s, ea.Size);
        if (!inline) {
          DarPrimitives.WriteInfinint(s, node.EaOffset);
          DarPrimitives.WriteChecksum(s, ea.Checksum);
        }
      }
      if (kept.FsaFamilies is { } families)
        DarPrimitives.WriteInfinint(s, families);
      if (kept.Fsa is { } fsa) {
        DarPrimitives.WriteInfinint(s, fsa.Size);
        if (!inline) {
          DarPrimitives.WriteInfinint(s, node.FsaOffset);
          DarPrimitives.WriteChecksum(s, fsa.Checksum);
        }
      }
      return true;
    }
    if ((node.Item?.Kept?.RawInode ?? node.RootInode) is { } raw) {
      s.Write(raw);
      return true;
    }
    s.WriteByte(0x03); // EA none, FSA none
    DarPrimitives.WriteInfinint(s, node.Uid);
    DarPrimitives.WriteInfinint(s, node.Gid);
    Span<byte> perm = stackalloc byte[2];
    BinaryPrimitives.WriteUInt16BigEndian(perm, node.Permissions);
    s.Write(perm);
    WriteDate(s, node.Accessed);
    WriteDate(s, node.Modified);
    WriteDate(s, node.Changed);
    return true;
  }

  // Saved status 3 ("saved") in the top three bits, the type letter's low five bits below.
  private static byte Signature(char type) => (byte)((3 << 5) | (type & 0x1F));

  private static void WriteDate(Stream cat, DateTime value) {
    var ticks = Math.Max(0, (value.ToUniversalTime() - DateTime.UnixEpoch).Ticks);
    cat.WriteByte((byte)'n');
    DarPrimitives.WriteInfinint(cat, (ulong)(ticks / TimeSpan.TicksPerSecond));
    DarPrimitives.WriteInfinint(cat, (ulong)(ticks % TimeSpan.TicksPerSecond) * 100);
  }

  // ── Tree ───────────────────────────────────────────────────────────────────

  private static Node BuildTree(IReadOnlyList<Item> items) {
    // dar records the root with permissions 0 and never restores them onto the target directory.
    var now = DateTime.UtcNow;
    var root = new Node("", "", ItemKind.Directory, null) { Modified = now, Accessed = now, Changed = now };
    foreach (var item in items) {
      var parts = item.Path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
      if (parts.Length == 0)
        continue;
      foreach (var part in parts)
        if (part is "." or ".." || part.Contains('\0'))
          throw new ArgumentException($"DAR entry name '{item.Path}' is not a relative path.");
      if (item.Kind == ItemKind.Symlink && string.IsNullOrEmpty(item.LinkTarget))
        throw new ArgumentException($"DAR symlink '{item.Path}' has no target.");
      var dir = root;
      var skip = false;
      for (var i = 0; i < parts.Length - 1; ++i) {
        if (!dir.Children.TryGetValue(parts[i], out var next)) {
          next = new Node(parts[i], string.Join('/', parts[..(i + 1)]), ItemKind.Directory, null) {
            Permissions = 0x1ED, Modified = item.Modified, Accessed = item.Accessed, Changed = item.Changed ?? item.Modified,
          };
          dir.Children.Add(parts[i], next);
        } else if (next.Kind == ItemKind.Symlink) {
          // Something listed below a symlinked directory: reachable through the link already.
          skip = true;
          break;
        } else if (next.Kind != ItemKind.Directory)
          throw new ArgumentException($"'{string.Join('/', parts[..(i + 1)])}' is both a file and a directory.");
        dir = next;
      }
      if (skip)
        continue;
      var leaf = parts[^1];
      var node = new Node(leaf, string.Join('/', parts), item.Kind, item) {
        Permissions = item.Permissions, Modified = item.Modified, Accessed = item.Accessed, Changed = item.Changed ?? item.Modified,
        Uid = item.Uid, Gid = item.Gid, LinkTarget = item.LinkTarget,
      };
      if (dir.Children.TryGetValue(leaf, out var existing)) {
        if (existing.Kind == ItemKind.Directory && item.Kind == ItemKind.Directory) {
          existing.Permissions = item.Permissions;
          existing.Modified = item.Modified;
          existing.Accessed = item.Accessed;
          existing.Changed = node.Changed;
          existing.Uid = item.Uid;
          existing.Gid = item.Gid;
          continue;
        }
        if ((existing.Kind == ItemKind.Directory) != (item.Kind == ItemKind.Directory))
          throw new ArgumentException($"'{item.Path}' is both a file and a directory.");
      }
      dir.Children[leaf] = node;
    }
    return root;
  }

  private sealed class Node(string name, string path, ItemKind kind, Item? item) {
    public string Name { get; } = name;
    public string Path { get; } = path;
    public ItemKind Kind { get; } = kind;
    public Item? Item { get; } = item;
    public ushort Permissions { get; set; }
    public DateTime Modified { get; set; }
    public DateTime Accessed { get; set; }
    public DateTime Changed { get; set; }
    public ulong Uid { get; set; }
    public ulong Gid { get; set; }
    public string? LinkTarget { get; init; }
    public SortedDictionary<string, Node> Children { get; } = new(StringComparer.Ordinal);
    public long Size { get; set; }
    public ulong Offset { get; set; }
    public ulong StorageSize { get; set; }
    public char Algorithm { get; set; } = 'n';
    public byte DataFlags { get; set; }
    public byte[]? Checksum { get; set; }
    public byte[]? RootInode { get; set; }
    public ulong EaOffset { get; set; }
    public ulong FsaOffset { get; set; }
    public ulong? LinkLabel { get; set; }
    public bool LinkFirst { get; set; }
  }
}
