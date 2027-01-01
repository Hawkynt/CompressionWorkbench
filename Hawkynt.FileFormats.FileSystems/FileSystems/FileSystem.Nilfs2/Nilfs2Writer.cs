#pragma warning disable CS1591
using System.Buffers.Binary;
using System.Numerics;
using Compression.Registry;
using Compression.Registry.Streaming;

namespace FileSystem.Nilfs2;

/// <summary>
/// Creates NILFS2 volumes that Linux mounts and writes to: one checkpoint with all files, in as many
/// segments as they take, written by the same code that changes a volume later.
/// </summary>
public sealed class Nilfs2Writer {
  /// <summary>
  /// Marks the directory that volumes of this library had behind the superblock before 2027, beside
  /// the log. They are still read.
  /// </summary>
  internal static readonly byte[] WriterMagic =
    [0x8F, 0xD3, 0x1A, 0xE7, 0x05, 0xBC, 0x92, 0x14];

  /// <summary>Marks the changes such a volume had behind its files.</summary>
  internal static readonly byte[] SegmentMagic =
    [0xA6, 0x0E, 0xF1, 0x83, 0x1D, 0xC5, 0x7F, 0x9B];

  /// <summary>Where that directory begins.</summary>
  internal const int SegmentStart = 2048;

  /// <summary>Bytes ahead of its entries: magic, length, and where the files begin and how long they are.</summary>
  internal const int PrivateHeaderBytes = 8 + 8 + 8 + 8;

  private const long SmallestVolume = 16L << 20;

  // The driver wants 16 blocks at least; mkfs.nilfs2 makes 2048 unless told otherwise.
  private const long FewestBlocksPerSegment = 16, MostBlocksPerSegment = 2048;
  private const long SegmentsToAimFor = 128;

  private readonly List<(string Name, bool IsFolder, long Size, Func<Stream> Open, DateTime? Modified)> _entries = [];
  private byte[] _uuid = NewUuid();
  private uint _crcSeed = NewCrcSeed();
  private ulong _ctime = (ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds();

  /// <summary>The length the volume has at least.</summary>
  internal long MinimumLength { get; init; } = SmallestVolume;

  /// <summary>Fixes the volume's identity and creation time, for a build that has to come out the same twice.</summary>
  /// <param name="uuid">The volume's identity, sixteen bytes.</param>
  /// <param name="crcSeed">The seed the volume's checksums are salted with.</param>
  /// <param name="createdAt">When the volume claims it was made.</param>
  public void SetIdentity(ReadOnlySpan<byte> uuid, uint crcSeed, DateTimeOffset createdAt) {
    if (uuid.Length != 16)
      throw new ArgumentException("A NILFS2 volume identity is sixteen bytes.", nameof(uuid));

    this._uuid = uuid.ToArray();
    this._crcSeed = crcSeed;
    this._ctime = (ulong)createdAt.ToUnixTimeSeconds();
  }

  private static byte[] NewUuid() {
    var uuid = new byte[16];
    System.Security.Cryptography.RandomNumberGenerator.Fill(uuid);
    return uuid;
  }

  private static uint NewCrcSeed() {
    Span<byte> bytes = stackalloc byte[4];
    System.Security.Cryptography.RandomNumberGenerator.Fill(bytes);
    return BinaryPrimitives.ReadUInt32LittleEndian(bytes);
  }

  /// <summary>Adds a file to the image. Of two with the same name the last counts.</summary>
  public void AddFile(string name, byte[] data) {
    ArgumentException.ThrowIfNullOrEmpty(name);
    ArgumentNullException.ThrowIfNull(data);
    this._entries.Add((name, false, data.LongLength, () => new MemoryStream(data, writable: false), null));
  }

  /// <summary>
  /// Adds a file whose bytes are copied straight from <paramref name="opener"/> into the image at
  /// write time, so it may be larger than memory.
  /// </summary>
  public void AddStreamingFile(string name, long size, Func<Stream> opener) => this.AddStreamingFile(name, size, opener, null);

  internal void AddStreamingFile(string name, long size, Func<Stream> opener, DateTime? modified) {
    ArgumentException.ThrowIfNullOrEmpty(name);
    ArgumentNullException.ThrowIfNull(opener);
    ArgumentOutOfRangeException.ThrowIfNegative(size);
    this._entries.Add((name, false, size, opener, modified));
  }

  /// <summary>Adds a folder. Those on the way to a file need not be added.</summary>
  public void AddDirectory(string name) => this.AddDirectory(name, null);

  internal void AddDirectory(string name, DateTime? modified) {
    ArgumentException.ThrowIfNullOrEmpty(name);
    this._entries.Add((name, true, 0, () => Stream.Null, modified));
  }

  /// <summary>
  /// Builds the NILFS2 image in memory. <paramref name="blockSize"/> must be a power of two in
  /// [1024, 65536]; Linux mounts only those whose blocks are no larger than a page.
  /// Use <see cref="Build(Stream, int, string?)"/> for volumes past the array limit.
  /// </summary>
  public byte[] Build(int blockSize = 4096, string? volumeLabel = null) {
    using var buffer = new MemoryStream();
    this.Build(buffer, blockSize, volumeLabel);
    return buffer.ToArray();
  }

  /// <summary>Writes the assembled image to a stream.</summary>
  public void WriteTo(Stream output) => this.Build(output);

  /// <summary>
  /// Writes the NILFS2 image into <paramref name="output"/> from its current position. Files are
  /// copied through, so the volume may be larger than memory.
  /// </summary>
  public void Build(Stream output, int blockSize = 4096, string? volumeLabel = null) {
    ArgumentNullException.ThrowIfNull(output);
    if (!output.CanSeek)
      throw new ArgumentException("Nilfs2 needs a seekable stream to place the tail superblock.", nameof(output));
    if (blockSize < 1024 || blockSize > 65536 || (blockSize & (blockSize - 1)) != 0)
      throw new ArgumentException("blockSize must be a power of two in [1024, 65536].", nameof(blockSize));
    if (output.Position != 0) {
      using var whole = RebuildVerb.CreateScratchStream();
      this.Build(whole, blockSize, volumeLabel);
      whole.Position = 0;
      whole.CopyTo(output);
      return;
    }

    var bytes = Math.Max(this.MinimumLength, this._entries.Sum(e => e.Size));
    var perSegment = Math.Clamp((long)BitOperations.RoundUpToPowerOf2((ulong)(bytes / blockSize / SegmentsToAimFor)), FewestBlocksPerSegment, MostBlocksPerSegment);
    var geometry = Nilfs2Geometry.ForNewVolume(blockSize, perSegment, this._crcSeed);
    var superblock = new byte[Nilfs2Superblock.Size];
    Nilfs2Superblock.Encode(superblock, (uint)BitOperations.Log2((uint)blockSize) - 10, 0, 0, (uint)perSegment, lastCno: 0, lastPseg: 0, lastSeq: 0, freeBlocks: 0,
      ctime: this._ctime, state: Nilfs2Superblock.StateValid, crcSeed: this._crcSeed, uuid: this._uuid, volumeLabel: volumeLabel);
    BinaryPrimitives.WriteInt64LittleEndian(superblock.AsSpan(0x28), geometry.FirstBlock);

    var editor = new Nilfs2Editor(new Nilfs2Transaction(geometry, superblock, this._ctime) { MinimumLength = this.MinimumLength });
    // Folders last, or the files put into them would renew their time.
    foreach (var (name, _, size, open, modified) in this._entries.Where(e => !e.IsFolder)) editor.Add(name, size, open, Seconds(modified));
    foreach (var (name, _, _, _, modified) in this._entries.Where(e => e.IsFolder).OrderByDescending(e => e.Name.Length)) editor.AddFolder(name, Seconds(modified));
    output.SetLength(0);
    editor.Commit(output);
    output.Position = output.Length;
  }

  private static ulong? Seconds(DateTime? time) => time is { } given ? (ulong)Math.Max(0, new DateTimeOffset(DateTime.SpecifyKind(given, DateTimeKind.Utc)).ToUnixTimeSeconds()) : null;

  /// <summary>
  /// Writes the files of a volume that only this library has written to into a new one with the same
  /// name and identity. Earlier checkpoints stay behind.
  /// </summary>
  internal static void Rebuild(Stream source, Stream target, long minimumLength = SmallestVolume, int blockSize = 0) {
    using var reader = new Nilfs2Reader(source);
    if (!reader.CanBeRebuilt) throw new NotSupportedException("NILFS2: the volume was left unchanged: only its files would be kept, and another driver has written to it, which may have left links, owners and snapshots.");
    if (reader.FindEditObstacle() is { } obstacle) throw new NotSupportedException($"NILFS2: the volume was left unchanged: {obstacle}.");

    var writer = new Nilfs2Writer { MinimumLength = Math.Max(SmallestVolume, minimumLength), _uuid = Convert.FromHexString(reader.Uuid), _crcSeed = reader.CrcSeed };
    // A file is read by writing it out, so they all wait in a scratch file.
    using var scratch = RebuildVerb.CreateScratchStream();
    foreach (var entry in reader.Entries.Where(e => !e.IsSynthetic)) {
      if (entry.IsDirectory) {
        writer.AddDirectory(entry.Name, entry.LastModified);
        continue;
      }
      var start = scratch.Position;
      reader.ExtractTo(entry, scratch);
      writer.AddStreamingFile(entry.Name, entry.Size, () => {
        scratch.Position = start;
        return new BoundedEntryStream(scratch, entry.Size, leaveOpen: true);
      }, entry.LastModified);
    }
    target.Position = 0;
    writer.Build(target, blockSize > 0 ? blockSize : 1024 << (int)reader.LogBlockSize, reader.VolumeLabel.Length == 0 ? null : reader.VolumeLabel);
  }
}
