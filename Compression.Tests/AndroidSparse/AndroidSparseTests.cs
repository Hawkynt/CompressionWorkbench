using System.Buffers.Binary;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Compression.Registry;
using Compression.Registry.Streaming;
using FileFormat.AndroidSparse;

namespace Compression.Tests.AndroidSparse;

/// <summary>
/// Android sparse images against AOSP's own tools: what we create equals <c>img2simg</c>'s output byte for byte, what
/// we read equals <c>simg2img</c>'s. See ReferenceVectors/README.md; the layout is in docs/ANDROID-SUPER-ON-DISK.md.
/// </summary>
[TestFixture]
public sealed class AndroidSparseTests {
  private const int Block = 4096;
  private const ushort Raw = 0xCAC1, Fill = 0xCAC2, DontCare = 0xCAC3;

  private static readonly AndroidSparseFormatDescriptor Descriptor = new();
  private string _dir = null!;

  [SetUp]
  public void SetUp() => this._dir = Directory.CreateTempSubdirectory("cwb_simg_").FullName;

  [TearDown]
  public void TearDown() => Directory.Delete(this._dir, true);

  // ── the recipes of make.sh ───────────────────────────────────────────

  private static readonly byte[] Words = MemoryMarshal.AsBytes(Enumerable.Range(0, 1024).Select(j => unchecked((uint)j * 0x01000193)).ToArray().AsSpan()).ToArray();

  /// <summary>A block of data: its number, then words that all differ.</summary>
  private static byte[] Data(long block) {
    var result = (byte[])Words.Clone();
    BinaryPrimitives.WriteInt64LittleEndian(result, block);
    return result;
  }

  private static byte[] Filled(uint word) {
    var result = new uint[Block / 4];
    Array.Fill(result, word);
    return MemoryMarshal.AsBytes(result.AsSpan()).ToArray();
  }

  /// <summary>A raw image of runs of blocks (a fill word, or null for data) and a partial last block, never held in memory.</summary>
  private static BlockStream RawImage((uint? Word, int Blocks)[] runs, byte[]? tail = null) {
    var blocks = runs.Sum(r => (long)r.Blocks);
    var fills = runs.Select(r => r.Word is { } word ? Filled(word) : null).ToArray();
    return new(blocks * Block + (tail?.Length ?? 0), block => {
      if (block == blocks) return tail!;
      var first = 0L;
      for (var i = 0; ; first += runs[i++].Blocks)
        if (block < first + runs[i].Blocks) return fills[i] ?? Data(block);
    });
  }

  private static BlockStream Small() => RawImage([(null, 3), (0, 5), (null, 1), (0xA5A5A5A5, 2), (0x04030201, 3), (0, 1), (null, 2)], Data(17)[..1000]);
  private static BlockStream ZeroTail() => RawImage([(0, 2)], new byte[100]);
  private static BlockStream Large() => RawImage([(null, 1), (0, 1048581), (null, 16387), (0xFFFFFFFF, 2), (null, 1)]);

  private static byte[] Bytes(Stream stream) {
    using var result = new MemoryStream();
    stream.CopyTo(result);
    return result.ToArray();
  }

  private static string Hash(Stream stream) {
    stream.Position = 0;
    return Convert.ToHexStringLower(SHA256.HashData(stream));
  }

  private static byte[] Create(params (string Name, byte[] Data)[] inputs) {
    using var output = new MemoryStream();
    Descriptor.Create(output, [.. inputs.Select(i => ArchiveInputInfo.InMemory(i.Name, i.Data))], new());
    return output.ToArray();
  }

  private static byte[] Header(uint blocks, uint chunks, ushort major = 1) {
    var result = new byte[28];
    var words = result.AsSpan();
    BinaryPrimitives.WriteUInt32LittleEndian(words, 0xED26FF3A);
    BinaryPrimitives.WriteUInt16LittleEndian(words[4..], major);
    BinaryPrimitives.WriteUInt16LittleEndian(words[8..], 28);
    BinaryPrimitives.WriteUInt16LittleEndian(words[10..], 12);
    BinaryPrimitives.WriteUInt32LittleEndian(words[12..], Block);
    BinaryPrimitives.WriteUInt32LittleEndian(words[16..], blocks);
    BinaryPrimitives.WriteUInt32LittleEndian(words[20..], chunks);
    return result;
  }

  private static byte[] Chunk(ushort type, uint blocks, uint payload) {
    var result = new byte[12];
    BinaryPrimitives.WriteUInt16LittleEndian(result, type);
    BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(4), blocks);
    BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(8), 12 + payload);
    return result;
  }

  private static byte[] Vector(string name) {
    using var file = typeof(AndroidSparseTests).Assembly.GetManifestResourceStream($"AndroidSparseVectors.{name}.simg.gz")
      ?? throw new FileNotFoundException(name);
    using var gzip = new GZipStream(file, CompressionMode.Decompress);
    return Bytes(gzip);
  }

  private static Stream Open(Stream image, string name) => ((IArchiveFormatOperations)Descriptor).OpenEntry(image, name, null);
  private static string Metadata(Stream image) => Encoding.UTF8.GetString(Bytes(Open(image, "metadata.ini")));

  [Test]
  public void Descriptor_Properties() => Assert.Multiple(() => {
    Assert.That(Descriptor.Id, Is.EqualTo("AndroidSparse"));
    Assert.That(Descriptor.Extensions, Contains.Item(".simg"));
    Assert.That(Descriptor.MagicSignatures.Single().Bytes, Is.EqualTo(new byte[] { 0x3A, 0xFF, 0x26, 0xED }));
  });

  // ── creating ─────────────────────────────────────────────────────────

  [TestCase("small", "afd9aabe799e3c80a0c78d86104606bd1171d51b765b0426c829f06c8e956cd7")]
  [TestCase("zerotail", "08d9094feecf7ccd0ba9b4053f66485d7dad72d1e6e0632676bbdd65b8ba3f18")]
  public void Create_EqualsImg2Simg(string name, string expected) {
    var raw = Bytes(name == "small" ? Small() : ZeroTail());
    Assert.That(Hash(new MemoryStream(Create(("disk.raw", raw)))), Is.EqualTo(expected));
  }

  /// <summary>Over 4 GiB of image, a fill and a data run beyond the 64 MiB a chunk may hold, and nothing held in memory.</summary>
  [Test]
  public void Create_LargeImage_EqualsImg2Simg() {
    using var output = File.Create(Path.Combine(this._dir, "large.simg"));
    ((IArchiveCreatable)Descriptor).CreateFromStreams(output, [new StreamingArchiveInput("large.raw", Large().Length, false, Large)], new());
    Assert.That(Hash(output), Is.EqualTo("831936685ce61b15ab90c79348dfe756cdb7dc7d4f6d8e800a1dfb093d06af92"));

    using var image = Open(output, "image.raw");
    using var raw = Large();
    Assert.That(image.Length, Is.EqualTo(raw.Length));
    foreach (var block in new long[] { 0, 1, 1048581, 1048582, 1048582 + 16383, 1048582 + 16384, 1048582 + 16387, raw.Length / Block - 1 }) {
      image.Position = raw.Position = block * Block;
      byte[] actual = new byte[Block], expected = new byte[Block];
      image.ReadExactly(actual);
      raw.ReadExactly(expected);
      Assert.That(actual, Is.EqualTo(expected), $"block {block}");
    }
  }

  /// <summary>A streaming input may be opened only once, and it need not seek.</summary>
  [TestCase(true)]
  [TestCase(false)]
  public void Create_OpensItsInputOnce(bool canSeek) {
    var opened = 0;
    using var output = new MemoryStream();
    ((IArchiveCreatable)Descriptor).CreateFromStreams(output, [new StreamingArchiveInput("small.raw", Small().Length, false, () => {
      ++opened;
      return canSeek ? Small() : new BufferedStream(new GZipStream(new MemoryStream(Gzipped(Small())), CompressionMode.Decompress));
    })], new());
    Assert.Multiple(() => {
      Assert.That(opened, Is.EqualTo(1));
      Assert.That(Hash(output), Is.EqualTo("afd9aabe799e3c80a0c78d86104606bd1171d51b765b0426c829f06c8e956cd7"));
    });
  }

  private static byte[] Gzipped(Stream stream) {
    using var result = new MemoryStream();
    using (var gzip = new GZipStream(result, CompressionLevel.Fastest))
      stream.CopyTo(gzip);
    return result.ToArray();
  }

  /// <summary>What was extracted builds the same image again: metadata.ini gives the block size and is not the contents.</summary>
  [Test]
  public void Create_TakesTheBlockSizeFromMetadata() {
    var raw = Bytes(Small());
    var simg = Create(("metadata.ini", "[AndroidSparse]\nblock_size=1024\n"u8.ToArray()), ("image.raw", raw));
    Assert.That(Hash(new MemoryStream(simg)), Is.EqualTo("b099f2286272bdb38d24d0933dacde2ffa32c4dedfe9a63061cbb32cb42ba76e"));

    var metadata = Encoding.UTF8.GetBytes(Metadata(new MemoryStream(simg)));
    var image = Bytes(Open(new MemoryStream(simg), "image.raw"));
    Assert.That(Create(("metadata.ini", metadata), ("image.raw", image)), Is.EqualTo(simg));
  }

  [TestCase("0")]
  [TestCase("1022")]
  [TestCase("134217728")]
  [TestCase("many")]
  public void Create_RefusesAnImpossibleBlockSize(string size)
    => Assert.Throws<ArgumentException>(() => Create(("metadata.ini", Encoding.UTF8.GetBytes($"block_size={size}\n")), ("image.raw", new byte[Block])));

  // ── reading ──────────────────────────────────────────────────────────

  /// <summary>The image is rounded up to whole blocks, as simg2img's.</summary>
  [Test]
  public void Extract_RoundTrips() {
    var raw = Bytes(Small());
    using var simg = new MemoryStream(Create(("small.raw", raw)));
    Descriptor.Extract(simg, this._dir, null, null);
    var padded = new byte[18 * Block];
    raw.CopyTo(padded, 0);
    Assert.Multiple(() => {
      Assert.That(File.ReadAllBytes(Path.Combine(this._dir, "image.raw")), Is.EqualTo(padded));
      Assert.That(File.ReadAllText(Path.Combine(this._dir, "metadata.ini")), Does.Contain("block_size=4096\n").And.Contain("parse_status=ok\n"));
      Assert.That(Descriptor.List(simg, null).Select(e => (e.Name, e.OriginalSize)), Is.EqualTo(new[] {
        ("metadata.ini", new FileInfo(Path.Combine(this._dir, "metadata.ini")).Length), ("image.raw", (long)padded.Length),
      }));
    });
  }

  /// <summary>ext2simg's image: data, skipped blocks and a CRC32 chunk.</summary>
  [Test]
  public void Extract_Ext2SimgImage_EqualsSimg2Img() {
    using var simg = new MemoryStream(Vector("ext4"));
    Descriptor.Extract(simg, this._dir, null, null);
    using var image = File.OpenRead(Path.Combine(this._dir, "image.raw"));
    Assert.Multiple(() => {
      Assert.That(Hash(image), Is.EqualTo("0017f241f9b1e3d0f277a6a5e72a3b290a31f79eea1ba7b6d1e1ed2043ab73e8"));
      Assert.That(Metadata(simg), Does.Contain("total_chunks=9\n").And.Contain("parse_status=ok\n"));
    });
  }

  /// <summary>Older libsparse wrote data runs whole, so a chunk may hold almost 4 GiB; what follows it lies past 2 GiB.</summary>
  [Test]
  public void Read_DataChunkOver2GiB() {
    const uint blocks = 0x80000 + 3;
    const long payload = (long)blocks * Block, payloadAt = 28 + 12;
    var tail = (byte[])[.. Chunk(DontCare, 0x200000, 0), .. Chunk(Raw, 1, Block), .. Data(99)];
    using var simg = new PatchedStream(payloadAt + payload + tail.Length,
      (0, [.. Header(blocks + 0x200000 + 1, 3), .. Chunk(Raw, blocks, (uint)payload)]),
      (payloadAt + payload - 8, "the end."u8.ToArray()),
      (payloadAt + payload, tail));

    using var image = Open(simg, "image.raw");
    var last = new byte[Block];
    var end = new byte[16];
    image.Position = image.Length - Block;
    image.ReadExactly(last);
    image.Position = payload - 8;
    image.ReadExactly(end);
    Assert.Multiple(() => {
      Assert.That(image.Length, Is.EqualTo((blocks + 0x200000L + 1) * Block));
      Assert.That(last, Is.EqualTo(Data(99)));
      Assert.That(end, Is.EqualTo("the end.\0\0\0\0\0\0\0\0"u8.ToArray()));
      Assert.That(Metadata(simg), Does.Contain("parse_status=ok\n"));
    });
  }

  [Test]
  public void Extract_ImageOver2GiB() {
    using var simg = new MemoryStream([.. Header(0xC0001, 2), .. Chunk(Raw, 1, Block), .. Data(5), .. Chunk(DontCare, 0xC0000, 0)]);
    Descriptor.Extract(simg, this._dir, null, null);
    using var image = File.OpenRead(Path.Combine(this._dir, "image.raw"));
    var first = new byte[Block];
    image.ReadExactly(first);
    Assert.Multiple(() => {
      Assert.That(image.Length, Is.EqualTo(0xC0001L * Block));
      Assert.That(first, Is.EqualTo(Data(5)));
    });
  }

  // ── damage ───────────────────────────────────────────────────────────

  private static IEnumerable<TestCaseData> Damaged() {
    byte[] good = [.. Header(4, 2), .. Chunk(Raw, 1, Block), .. Data(0)];
    yield return new TestCaseData((byte[])[.. good, .. Chunk(Raw, 3, 3 * Block), .. Data(1), .. "cut"u8], 2 * Block + 3).SetArgDisplayNames("data cut short");
    yield return new TestCaseData((byte[])[.. good, .. Chunk(Raw, 3, 3 * Block)[..7]], Block).SetArgDisplayNames("chunk header cut short");
    yield return new TestCaseData((byte[])[.. good, .. Chunk(Fill, 3, 4), 1, 2], Block).SetArgDisplayNames("fill value cut short");
    yield return new TestCaseData((byte[])[.. good, .. Chunk(Fill, uint.MaxValue, 4), 1, 2, 3, 4], Block).SetArgDisplayNames("more blocks than the image");
    yield return new TestCaseData((byte[])[.. good, .. Chunk(Raw, 3, Block), .. Data(1)], Block).SetArgDisplayNames("sizes that disagree");
    yield return new TestCaseData((byte[])[.. Header(1, 2), .. good[28..], .. Chunk(0xCAC4, 0, 8), .. new byte[8]], Block).SetArgDisplayNames("a CRC of the wrong size");
    yield return new TestCaseData((byte[])[.. good, .. Chunk(DontCare, 2, 0)], 3 * Block).SetArgDisplayNames("fewer blocks than the image");
  }

  /// <summary>A damaged image gives what lies before the damage, and is reported.</summary>
  [TestCaseSource(nameof(Damaged))]
  public void Damaged_GivesWhatLiesBeforeTheDamage(byte[] bytes, int length) {
    using var simg = new MemoryStream(bytes);
    var error = Assert.Throws<InvalidDataException>(() => Descriptor.Extract(simg, this._dir, null, null));
    var image = File.ReadAllBytes(Path.Combine(this._dir, "image.raw"));
    Assert.Multiple(() => {
      Assert.That(error!.Message, Does.Contain("image.raw"));
      Assert.That(image, Has.Length.EqualTo(length));
      Assert.That(image[..Block], Is.EqualTo(Data(0)));
      Assert.That(Metadata(simg), Does.Contain("valid=1\n").And.Contain("parse_status=partial\n"));
      Assert.That(Descriptor.List(simg, null)[1].OriginalSize, Is.EqualTo(length));
    });
  }

  /// <summary>metadata.ini is sound whatever the image is, and says what is wrong.</summary>
  [Test]
  public void Damaged_MetadataAlone_IsNoError() {
    using var simg = new MemoryStream(Vector("fills")[..5000]);
    Assert.DoesNotThrow(() => Descriptor.Extract(simg, this._dir, null, ["metadata.ini"]));
    Assert.That(File.ReadAllText(Path.Combine(this._dir, "metadata.ini")), Does.Contain("parse_status=partial\n"));
  }

  private Compression.Lib.ArchiveTestResult Test(byte[] image) {
    var path = Path.Combine(this._dir, "tested.simg");
    File.WriteAllBytes(path, image);
    return Compression.Lib.ArchiveOperations.TestDetailed(path, null);
  }

  /// <summary>The verdicts of simg2img, see ReferenceVectors/README.md.</summary>
  [TestCase("ext4", 10)]
  [TestCase("ext4", 28)]
  [TestCase("ext4", 34)]
  [TestCase("ext4", 5000)]
  [TestCase("ext4", -16)]
  [TestCase("ext4", -4)]
  [TestCase("ext4", -1)]
  [TestCase("fills", 10)]
  [TestCase("fills", 28)]
  [TestCase("fills", 34)]
  [TestCase("fills", 5000)]
  [TestCase("fills", -16)]
  [TestCase("fills", -4)]
  [TestCase("fills", -1)]
  public void ArchiveTest_CutShort_IsCorrupt(string vector, int length) {
    var bytes = Vector(vector);
    Assert.That(this.Test(bytes[..(length < 0 ? bytes.Length + length : length)]), Is.EqualTo(Compression.Lib.ArchiveTestResult.Corrupt));
  }

  [TestCase(16, 2, Compression.Lib.ArchiveTestResult.Corrupt, TestName = "ArchiveTest_FewerBlocksThanStated_IsCorrupt")]
  [TestCase(16, -1, Compression.Lib.ArchiveTestResult.Corrupt, TestName = "ArchiveTest_MoreBlocksThanStated_IsCorrupt")]
  [TestCase(20, -1, Compression.Lib.ArchiveTestResult.Ok, TestName = "ArchiveTest_WithoutItsCrcChunk_IsOk")]
  [TestCase(4, 1, Compression.Lib.ArchiveTestResult.NotTestable, TestName = "ArchiveTest_LaterMajorVersion_IsNotTestable")]
  public void ArchiveTest_ChangedHeader(int at, int change, Compression.Lib.ArchiveTestResult expected) {
    var bytes = Vector("fills");
    bytes[at] = (byte)(bytes[at] + change);
    Assert.That(this.Test(bytes), Is.EqualTo(expected));
  }

  [Test]
  public void ArchiveTest_BytesAfterTheEnd_AreOk()
    => Assert.That(this.Test([.. Vector("fills"), .. "extra"u8]), Is.EqualTo(Compression.Lib.ArchiveTestResult.Ok));

  /// <summary>img2simg makes one of an empty file.</summary>
  [Test]
  public void ArchiveTest_NoBlocks_IsOk()
    => Assert.That(this.Test(Create(("empty.raw", []))), Is.EqualTo(Compression.Lib.ArchiveTestResult.Ok));

  // ── CRC32 chunks ─────────────────────────────────────────────────────

  /// <summary>A CRC32 chunk; libsparse puts one at the end.</summary>
  private static byte[] Crc(uint value) => [.. Chunk(0xCAC4, 0, 4), .. BitConverter.GetBytes(value)];

  /// <summary>libsparse's fills.simg with another CRC in its last four bytes.</summary>
  private static byte[] Fills(uint crc) => [.. Vector("fills")[..^4], .. BitConverter.GetBytes(crc)];

  /// <summary>The CRC libsparse's writer leaves, and the one its reader asks for (what lpmake accepts): they count fills and holes differently.</summary>
  [TestCase(0xAF2D5AA3u, TestName = "Crc_AsLibsparseWritesIt_IsRight")]
  [TestCase(0x885F6181u, TestName = "Crc_AsLibsparseReadsIt_IsRight")]
  public void Crc_OfEitherRule_IsRight(uint crc) {
    using var simg = new MemoryStream(Fills(crc));
    Assert.DoesNotThrow(() => Descriptor.Extract(simg, this._dir, null, null));
    byte[] text = [.. Enumerable.Range(0, Block).Select(i => (byte)"libsparse "[i % 10])];
    Assert.That(File.ReadAllBytes(Path.Combine(this._dir, "image.raw")).AsSpan().SequenceEqual(
      (byte[])[.. text, .. Enumerable.Repeat((byte)0xA5, 3 * Block), .. new byte[4 * Block], .. text]), Is.True);
  }

  [Test]
  public void Crc_VectorHoldsWhatTheWriterLeft() => Assert.That(Fills(0xAF2D5AA3), Is.EqualTo(Vector("fills")));

  /// <summary>The image is written all the same: damage in one block leaves the others worth having.</summary>
  [TestCase("ext4", 5000)]
  [TestCase("fills", 100)]
  [TestCase("fills", 28 + 12 + Block + 12, TestName = "Crc_DamagedFillWord_IsReported")]
  public void Crc_DamagedContents_AreReported(string vector, int at) {
    var bytes = Vector(vector);
    bytes[at] ^= 1;
    using var simg = new MemoryStream(bytes);
    var error = Assert.Throws<InvalidDataException>(() => Descriptor.Extract(simg, this._dir, null, null));
    Assert.That(error!.Message, Does.Contain("CRC-32"));
    Assert.That(new FileInfo(Path.Combine(this._dir, "image.raw")).Length, Is.EqualTo(Descriptor.List(simg, null)[1].OriginalSize));
  }

  /// <summary>Each CRC32 chunk covers the image so far.</summary>
  [TestCase(0u, true)]
  [TestCase(1u, false)]
  public void Crc_BetweenChunks_CoversWhatPrecedesIt(uint damage, bool sound) {
    var first = System.IO.Hashing.Crc32.HashToUInt32(Data(0));
    var both = System.IO.Hashing.Crc32.HashToUInt32([.. Data(0), .. Data(1)]);
    using var simg = new MemoryStream([.. Header(2, 4), .. Chunk(Raw, 1, Block), .. Data(0), .. Crc(first ^ damage), .. Chunk(Raw, 1, Block), .. Data(1), .. Crc(both)]);
    Assert.That(() => Descriptor.Extract(simg, this._dir, null, null), sound ? Throws.Nothing : Throws.InstanceOf<InvalidDataException>());
  }

  /// <summary>The CRC of 15 TiB of hole is worked out, not read.</summary>
  [Test, CancelAfter(20_000)]
  public void Crc_OfAHugeHole_TakesNoTime() {
    using var simg = new MemoryStream([.. Header(0xF0000000, 2), .. Chunk(DontCare, 0xF0000000, 0), .. Crc(1)]);
    Assert.That(new AndroidSparseImage(simg).CopyTo(Stream.Null), Is.False);
  }

  [Test]
  public void ArchiveTest_SeesTheDamage() {
    string good = Path.Combine(this._dir, "good.simg"), bad = Path.Combine(this._dir, "bad.simg");
    var bytes = Vector("ext4");
    File.WriteAllBytes(good, bytes);
    bytes[5000] ^= 1;
    File.WriteAllBytes(bad, bytes);
    Assert.Multiple(() => {
      Assert.That(Compression.Lib.ArchiveOperations.TestDetailed(good, null), Is.EqualTo(Compression.Lib.ArchiveTestResult.Ok));
      Assert.That(Compression.Lib.ArchiveOperations.TestDetailed(bad, null), Is.EqualTo(Compression.Lib.ArchiveTestResult.Corrupt));
    });
  }

  private static IEnumerable<TestCaseData> Unreadable() {
    yield return new TestCaseData(Enumerable.Repeat((byte)0x44, 64).ToArray()).SetArgDisplayNames("not a sparse image");
    yield return new TestCaseData(Header(1, 1)[..20]).SetArgDisplayNames("header cut short");
    yield return new TestCaseData((byte[])[.. Header(1, 1, major: 2), .. Chunk(DontCare, 1, 0)]).SetArgDisplayNames("a later major version");
  }

  [TestCaseSource(nameof(Unreadable))]
  public void Unreadable_GivesOnlyMetadata(byte[] bytes) {
    using var simg = new MemoryStream(bytes);
    Assert.That(() => Descriptor.Extract(simg, this._dir, null, null), Throws.InstanceOf<InvalidDataException>().Or.InstanceOf<NotSupportedException>());
    Assert.Multiple(() => {
      Assert.That(Directory.GetFiles(this._dir).Select(Path.GetFileName), Is.EqualTo(new[] { "metadata.ini" }));
      Assert.That(File.ReadAllText(Path.Combine(this._dir, "metadata.ini")), Does.Contain("valid=0\n").And.Contain("parse_status=partial\n"));
      Assert.That(Descriptor.List(simg, null).Select(e => e.Name), Is.EqualTo(new[] { "metadata.ini" }));
    });
  }

  // ── AOSP's tools, where they are installed ───────────────────────────

  [Test, Category("ExternalInterop")]
  public void HostTools_AgreeWithUs() {
    foreach (var tool in new[] { "img2simg", "simg2img" })
      if (!FsInteropToolbox.HostPathHasTool(tool))
        Assert.Ignore($"{tool} not installed (android-tools, or android-sdk-libsparse-utils on Debian and Ubuntu).");
    string raw = Path.Combine(this._dir, "in.raw"), theirs = Path.Combine(this._dir, "theirs.simg"),
      ours = Path.Combine(this._dir, "ours.simg"), back = Path.Combine(this._dir, "back.raw");
    var data = Bytes(Small());
    File.WriteAllBytes(raw, data);
    File.WriteAllBytes(ours, Create(("in.raw", data)));

    var packed = FsInteropToolbox.RunPath("img2simg", $"\"{raw}\" \"{theirs}\"");
    var unpacked = FsInteropToolbox.RunPath("simg2img", $"\"{ours}\" \"{back}\"");
    Assert.Multiple(() => {
      Assert.That(packed.ExitCode, Is.Zero, packed.StdErr);
      Assert.That(unpacked.ExitCode, Is.Zero, unpacked.StdErr);
    });
    Assert.Multiple(() => {
      Assert.That(File.ReadAllBytes(ours), Is.EqualTo(File.ReadAllBytes(theirs)));
      Assert.That(File.ReadAllBytes(back).AsSpan(0, data.Length).SequenceEqual(data));
    });
  }

  // ── streams that are larger than memory ──────────────────────────────

  private abstract class VirtualStream(long length) : Stream {
    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length => length;
    public override long Position { get; set; }
    public override long Seek(long offset, SeekOrigin origin) => this.Position = offset + origin switch {
      SeekOrigin.Begin => 0, SeekOrigin.Current => this.Position, _ => length,
    };
    public override int Read(byte[] buffer, int offset, int count) => this.Read(buffer.AsSpan(offset, count));
    public override int Read(Span<byte> buffer) {
      buffer = buffer[..(int)Math.Clamp(length - this.Position, 0, buffer.Length)];
      this.Fill(this.Position, buffer);
      this.Position += buffer.Length;
      return buffer.Length;
    }
    protected abstract void Fill(long position, Span<byte> buffer);
    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
  }

  private sealed class BlockStream(long length, Func<long, byte[]> block) : VirtualStream(length) {
    protected override void Fill(long position, Span<byte> buffer) {
      while (buffer.Length > 0) {
        var part = block(position / Block).AsSpan((int)(position % Block));
        part = part[..Math.Min(part.Length, buffer.Length)];
        part.CopyTo(buffer);
        buffer = buffer[part.Length..];
        position += part.Length;
      }
    }
  }

  /// <summary>Zeros with a few byte runs in them.</summary>
  private sealed class PatchedStream(long length, params (long At, byte[] Bytes)[] patches) : VirtualStream(length) {
    protected override void Fill(long position, Span<byte> buffer) {
      buffer.Clear();
      foreach (var (at, bytes) in patches) {
        long from = Math.Max(at, position), to = Math.Min(at + bytes.Length, position + buffer.Length);
        if (from < to) bytes.AsSpan((int)(from - at), (int)(to - from)).CopyTo(buffer[(int)(from - position)..]);
      }
    }
  }
}
