using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Compression.Registry;
using FileFormat.Zap;

namespace Compression.Tests.Zap;

[TestFixture]
public class ZapTests {
  private const string CwbFloppySha256 = "59c11eab0538310e808ccf254ab4c69d8aef25e6d515685e83676d771e9ff5c9";
  private const string DenseFloppySha256 = "c97af346fe0609d8afbe6c9fef9d6c763064631b698ee27fb74d52a1fe231a84";

  // What ZapWriter writes for DenseFloppy() + Banner; ZAP 1.41 unpacked exactly this file back to the floppy.
  private const string OurDenseArchiveSha256 = "7ad7693362d86a6af3a766efe93ba42a4c76b71004760991b3ed0cc1aacf16e4";

  private static readonly byte[] Banner = "CWB test banner\nsecond line\n"u8.ToArray();

  private static string VectorPath(string name)
    => Path.Combine(Documentation.FilesystemReadmeIsCurrentTests.RepositoryRoot(), "Compression.Tests", "Zap", "ReferenceVectors", name);

  private static string Sha(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));

  /// <summary>The not-a-volume test floppy of the dense vectors: text records, runs, noise and repeats.</summary>
  internal static byte[] DenseFloppy() {
    var output = new List<byte>(901_200);
    var x = 0x2545F491u;
    for (var i = 0; output.Count < 901_120; ++i) {
      x ^= x << 13; x ^= x >> 17; x ^= x << 5;
      switch (x % 4) {
        case 0:
          output.AddRange(Encoding.ASCII.GetBytes($"Record {i:D6}: value {x:x8} lorem ipsum dolor sit amet\n"));
          break;
        case 1:
          output.AddRange(Enumerable.Repeat((byte)(x >> 24), (int)(x >> 8 & 0x1FF)));
          break;
        case 2:
          for (var j = 0; j < (int)(x >> 16 & 0x3F); ++j) output.Add((byte)(((x >> (8 * (j % 4))) & 0xFF) ^ (uint)j));
          break;
        default:
          var back = Math.Min(output.Count, (int)(x >> 4 & 0x3FFF) + 1);
          var n = back == 0 ? 0 : (int)(x >> 20 & 0xFF);
          var start = output.Count - back;
          for (var j = 0; j < n; ++j) output.Add(output[start + j % back]);
          break;
      }
    }
    return [.. output.Take(901_120)];
  }

  [Test, Category("Spec")]
  public void DenseFloppy_IsTheMeasuredOne() => Assert.That(Sha(DenseFloppy()), Is.EqualTo(DenseFloppySha256));

  // ── Archives written by ZAP 1.41 ────────────────────────────────────────────

  [Test, Category("RealFiles")]
  public void ProducerArchive_Depth2_RebuildsTheFloppyExactly() {
    var r = new ZapReader(File.OpenRead(VectorPath("depth2.zap")));
    Assert.That(r.Identification, Is.EqualTo("ZAP V1.41 (C)1990 GREMLIN of MAYHEM"));
    Assert.That(r.Banner, Is.Null);
    Assert.That(Sha(r.ExtractDisk()), Is.EqualTo(CwbFloppySha256));
  }

  [Test, Category("RealFiles")]
  public void ProducerArchive_DenseWithBanner_RebuildsTheFloppyAndBanner() {
    var r = new ZapReader(File.OpenRead(VectorPath("dense-banner.zap")));
    // ZAP stores the text with a terminating NUL.
    Assert.That(r.Banner, Is.EqualTo((byte[])[.. Banner, 0]));
    Assert.That(r.StoredBlocks, Is.Zero);
    Assert.That(Sha(r.ExtractDisk()), Is.EqualTo(DenseFloppySha256));
  }

  [Test, Category("RealFiles")]
  public void ProducerArchive_VolumeFiles_MatchTheSource() {
    var image = new ZapReader(File.OpenRead(VectorPath("depth2.zap"))).ExtractDisk();
    var expected = XMash.XMashTests.TestFloppyFiles();
    using var adf = new FileSystem.Adf.AdfReader(new MemoryStream(image));
    Assert.That(adf.Entries.Select(e => e.FullPath), Is.EquivalentTo(expected.Keys));
    foreach (var entry in adf.Entries)
      Assert.That(adf.Extract(entry), Is.EqualTo(expected[entry.FullPath]), entry.FullPath);
  }

  [Test, Category("HappyPath")]
  public void Descriptor_ListsImageAndBanner_AndExtracts() {
    var d = new ZapFormatDescriptor();
    using var fs = File.OpenRead(VectorPath("dense-banner.zap"));
    var list = d.List(fs, null);
    Assert.That(list.Select(e => e.Name), Is.EqualTo(new[] { "disk.adf", "banner.txt" }));
    var dir = Path.Combine(Path.GetTempPath(), "cwb-zap-" + Guid.NewGuid().ToString("N"));
    try {
      fs.Position = 0;
      d.Extract(fs, dir, null, ["banner.txt"]);
      Assert.That(File.ReadAllBytes(Path.Combine(dir, "banner.txt")), Has.Length.EqualTo(29));
      Assert.That(File.Exists(Path.Combine(dir, "disk.adf")), Is.False);
    } finally {
      if (Directory.Exists(dir)) Directory.Delete(dir, true);
    }
  }

  [Test, Category("HappyPath")]
  public void Magic_IsDetectedAsZap() {
    var head = File.ReadAllBytes(VectorPath("depth2.zap"))[..64];
    Assert.That(Compression.Lib.FormatDetector.DetectByMagic(head).ToString(), Is.EqualTo("Zap"));
  }

  // ── Our writer ──────────────────────────────────────────────────────────────

  [Test, Category("RoundTrip")]
  public void OurArchive_RoundTrips_WithBanner() {
    var floppy = DenseFloppy();
    var archive = ZapWriter.Write(floppy, Banner);
    var r = new ZapReader(new MemoryStream(archive));
    Assert.That(r.ExtractDisk(), Is.EqualTo(floppy));
    Assert.That(r.Banner, Is.EqualTo((byte[])[.. Banner, 0]));
    Assert.That(archive.Length, Is.LessThan(176_644), "smaller than ZAP 1.41's own depth-0 archive of the same floppy");
  }

  [Test, Category("Compatibility")]
  public void OurArchive_IsTheOneZap141Unpacked() {
    var archive = ZapWriter.Write(DenseFloppy(), Banner);
    var outPath = Environment.GetEnvironmentVariable("CWB_ZAP_WRITE_OUT");
    if (!string.IsNullOrEmpty(outPath))
      File.WriteAllBytes(outPath, archive);
    Assert.That(Sha(archive), Is.EqualTo(OurDenseArchiveSha256));
  }

  [Test, Category("RoundTrip")]
  public void OurArchive_OfTheVolumeFloppy_RoundTrips_WithoutBanner() {
    var floppy = new ZapReader(File.OpenRead(VectorPath("depth2.zap"))).ExtractDisk();
    var r = new ZapReader(new MemoryStream(ZapWriter.Write(floppy)));
    Assert.That((r.Banner, Sha(r.ExtractDisk())), Is.EqualTo(((byte[]?)null, CwbFloppySha256)));
  }

  [Test, Category("Boundary")]
  public void OurArchive_OfAllZeros_RoundTrips() {
    var floppy = new byte[901_120];
    Assert.That(new ZapReader(new MemoryStream(ZapWriter.Write(floppy))).ExtractDisk(), Is.EqualTo(floppy));
  }

  [Test, Category("Exception")]
  public void Writer_RefusesNoise_ThatCannotShrink() {
    var noise = new byte[901_120];
    new Random(7).NextBytes(noise);
    Assert.Throws<NotSupportedException>(() => ZapWriter.Write(noise));
  }

  [Test, Category("Exception")]
  [TestCase(0)]
  [TestCase(901_119)]
  [TestCase(901_121)]
  public void Writer_RefusesOtherSizes(int size) => Assert.Throws<ArgumentException>(() => ZapWriter.Write(new byte[size]));

  [Test, Category("HappyPath")]
  public void Descriptor_Create_TakesImageAndBanner() {
    var floppy = DenseFloppy();
    using var ms = new MemoryStream();
    new ZapFormatDescriptor().Create(ms, [
      ArchiveInputInfo.InMemory("banner.txt", Banner),
      ArchiveInputInfo.InMemory("disk.adf", floppy),
    ], new FormatCreateOptions());
    var r = new ZapReader(new MemoryStream(ms.ToArray()));
    Assert.That(r.ExtractDisk(), Is.EqualTo(floppy));
    Assert.That(r.Banner, Has.Length.EqualTo(29));
  }

  // ── Malformed input ─────────────────────────────────────────────────────────

  [Test, Category("Exception")]
  public void FlippedBit_FailsTheChecksum() {
    var data = File.ReadAllBytes(VectorPath("dense-banner.zap"));
    data[^1000] ^= 0x10;
    Assert.Throws<InvalidDataException>(() => new ZapReader(new MemoryStream(data)).ExtractDisk());
  }

  [Test, Category("Exception")]
  public void Truncated_Throws_ButListFallsBack() {
    var data = File.ReadAllBytes(VectorPath("depth2.zap"))[..^10];
    Assert.Throws<InvalidDataException>(() => _ = new ZapReader(new MemoryStream(data)));
    Assert.That(new ZapFormatDescriptor().List(new MemoryStream(data), null).Single().Name, Is.EqualTo("FULL.zap"));
  }

  [Test, Category("Exception")]
  public void OversizedBlockLength_Throws() {
    var data = File.ReadAllBytes(VectorPath("depth2.zap"));
    var first = 4 + 36 + 4;
    BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(first), ZapReader.BlockSize + 1);
    Assert.Throws<InvalidDataException>(() => _ = new ZapReader(new MemoryStream(data)));
  }

  [Test, Category("Boundary")]
  public void StoredBlock_IsCopied() {
    // libxad treats a block of exactly 90,112 bytes as stored; ZAP 1.41 itself never writes one.
    var floppy = DenseFloppy();
    using var ms = new MemoryStream();
    var id = ZapWriter.Identification;
    ms.Write([0, 0, 0, (byte)id.Length]); ms.Write(id); ms.Write([0, 0, 0, 0]);
    for (var b = 0; b < ZapReader.Blocks; ++b) {
      ms.Write([0, 1, 0x60, 0]);
      ms.Write(floppy.AsSpan(b * ZapReader.BlockSize, ZapReader.BlockSize));
    }
    var r = new ZapReader(new MemoryStream(ms.ToArray()));
    Assert.That((r.StoredBlocks, r.ExtractDisk().SequenceEqual(floppy)), Is.EqualTo((10, true)));
  }
}
