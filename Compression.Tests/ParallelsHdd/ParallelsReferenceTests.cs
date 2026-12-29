using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Compression.Lib;
using FileFormat.ParallelsHdd;

namespace Compression.Tests.ParallelsHdd;

/// <summary>Images as other tools write them; see <c>ReferenceVectors/README.md</c>.</summary>
[TestFixture]
public class ParallelsReferenceTests {
  private const int VersionField = 16;
  private const int ClusterSizeField = 28;
  private const int BatEntriesField = 32;
  private const int DiskSizeHighField = 40;
  private const int InUseField = 44;
  private const int DataStartField = 48;
  private const int Bat = 64;
  private const int ClusterSectors = 128;
  private const int LastCluster = 16;

  private string _dir = null!;

  [SetUp]
  public void SetUp() {
    FormatRegistration.EnsureInitialized();
    this._dir = Directory.CreateTempSubdirectory("cwb_hds_").FullName;
  }

  [TearDown]
  public void TearDown() => Directory.Delete(this._dir, recursive: true);

  /// <summary>1 MiB and 3 sectors: data in the clusters 0, 5 and 16, zeros in between.</summary>
  private static byte[] GuestDisk() {
    var disk = new byte[1024 * 1024 + 3 * 512];
    Fill(0, 4096, 'a');
    Fill(5 * 65536 + 512, 1024, 'b');
    Fill(disk.Length - 1536, 1536, 'c');
    return disk;

    void Fill(int offset, int count, char seed) {
      for (var i = 0; i < count; i += SHA256.HashSizeInBytes)
        SHA256.HashData(Encoding.ASCII.GetBytes($"{seed}:{i}"), disk.AsSpan(offset + i));
    }
  }

  private static byte[] QemuImage() {
    using var file = typeof(ParallelsReferenceTests).Assembly.GetManifestResourceStream("ParallelsHddVectors.qemu-ext.hds.gz")!;
    using var gzip = new GZipStream(file, CompressionMode.Decompress);
    using var image = new MemoryStream();
    gzip.CopyTo(image);
    return image.ToArray();
  }

  /// <summary>The same disk in the older kind of image, whose BAT counts in sectors.</summary>
  private static byte[] PlainImage() {
    var image = QemuImage();
    "WithoutFreeSpace"u8.CopyTo(image);
    for (var i = 0; i <= LastCluster; ++i)
      Put(image, Bat + 4 * i, BinaryPrimitives.ReadUInt32LittleEndian(image.AsSpan(Bat + 4 * i)) * ClusterSectors);
    return image;
  }

  private static void Put(byte[] image, int offset, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(offset), value);

  private static byte[] With(byte[] image, int offset, uint value) {
    Put(image, offset, value);
    return image;
  }

  private static IEnumerable<TestCaseData> SoundImages() {
    yield return new TestCaseData(QemuImage()).SetArgDisplayNames("as qemu-img wrote it");
    yield return new TestCaseData(PlainImage()).SetArgDisplayNames("WithoutFreeSpace");
    yield return new TestCaseData(With(PlainImage(), DiskSizeHighField, 1)).SetArgDisplayNames("WithoutFreeSpace, high half of the disk size set");
    yield return new TestCaseData(With(PlainImage(), DataStartField, 0)).SetArgDisplayNames("WithoutFreeSpace, no data start");
    yield return new TestCaseData(With(QemuImage(), InUseField, 0x746F6E59)).SetArgDisplayNames("left open");
  }

  private static IEnumerable<TestCaseData> DamagedImages() {
    yield return new TestCaseData(QemuImage()[..^512]).SetArgDisplayNames("cut inside the last cluster");
    yield return new TestCaseData(QemuImage()[..(3 * 65536)]).SetArgDisplayNames("cut before the last cluster");
    yield return new TestCaseData(QemuImage()[..80]).SetArgDisplayNames("cut inside the block table");
    yield return new TestCaseData(QemuImage()[..40]).SetArgDisplayNames("cut inside the header");
    yield return new TestCaseData(With(QemuImage(), Bat + 4 * 5, 1)).SetArgDisplayNames("two clusters at one place");
    yield return new TestCaseData(With(QemuImage(), Bat, uint.MaxValue)).SetArgDisplayNames("a cluster far past the end");
    yield return new TestCaseData(With(PlainImage(), Bat, 1)).SetArgDisplayNames("a cluster in front of the data area");
    yield return new TestCaseData(With(QemuImage(), DataStartField, 0)).SetArgDisplayNames("no data start");
    yield return new TestCaseData(With(QemuImage(), DataStartField, 5)).SetArgDisplayNames("data start inside a cluster");
    yield return new TestCaseData(With(QemuImage(), ClusterSizeField, 0)).SetArgDisplayNames("cluster size zero");
    yield return new TestCaseData(With(QemuImage(), BatEntriesField, LastCluster)).SetArgDisplayNames("block table too small");
  }

  private string Store(byte[] image) {
    var path = Path.Combine(this._dir, "image.hds");
    File.WriteAllBytes(path, image);
    return path;
  }

  private byte[] Extracted(string name) => File.ReadAllBytes(Path.Combine(this._dir, "out", name));

  private void Extract(byte[] image, params string[] files) {
    using var stream = new MemoryStream(image);
    new ParallelsHddFormatDescriptor().Extract(stream, Path.Combine(this._dir, "out"), null, files);
  }

  [TestCaseSource(nameof(SoundImages)), Category("ThirdPartyProof")]
  public void Given_ASoundImage_When_Extracted_Then_TheGuestDiskIsWhatQemuPacked(byte[] image) {
    this.Extract(image);

    Assert.That(this.Extracted("disk.raw"), Is.EqualTo(GuestDisk()));
    Assert.That(Encoding.UTF8.GetString(this.Extracted("metadata.ini")),
      Does.Contain("bat_entries=17\n").And.Contain("blocks_in_use=3\n").And.Contain("disk_size_bytes=1050112\n").And.Contain("parse_status=ok\n"));
  }

  [TestCaseSource(nameof(SoundImages)), Category("ThirdPartyProof")]
  public void Given_ASoundImage_When_Tested_Then_ItPasses(byte[] image)
    => Assert.That(ArchiveOperations.TestDetailed(this.Store(image), null), Is.EqualTo(ArchiveTestResult.Ok));

  [TestCaseSource(nameof(DamagedImages)), Category("Exception")]
  public void Given_ADamagedImage_When_Tested_Then_ItFails(byte[] image)
    => Assert.That(ArchiveOperations.TestDetailed(this.Store(image), null), Is.EqualTo(ArchiveTestResult.Corrupt));

  [Test, Category("Exception")]
  public void Given_AnotherVersion_When_Tested_Then_ItIsNotTestable()
    => Assert.That(ArchiveOperations.TestDetailed(this.Store(With(QemuImage(), VersionField, 3)), null), Is.EqualTo(ArchiveTestResult.NotTestable));

  [Test, Category("Exception")]
  public void Given_ACutImage_When_Extracted_Then_WhatIsLeftIsWrittenAndTheDamageNamed() {
    var error = Assert.Throws<InvalidDataException>(() => this.Extract(QemuImage()[..(3 * 65536)]));

    var expected = GuestDisk();
    expected.AsSpan(LastCluster * 65536).Clear();
    Assert.That(error!.Message, Does.Contain("cluster 16 lies past the end of the file"));
    Assert.That(this.Extracted("disk.raw"), Is.EqualTo(expected));
  }

  [Test, Category("Exception")]
  public void Given_ACutImage_When_OnlyItsMetadataIsAskedFor_Then_ThatIsNoError() {
    Assert.DoesNotThrow(() => this.Extract(QemuImage()[..(3 * 65536)], "metadata.ini"));
    Assert.That(Encoding.UTF8.GetString(this.Extracted("metadata.ini")), Does.Contain("parse_status=partial\n"));
  }

  [Test, Category("HappyPath")]
  public void Given_NoSuffix_When_Detected_Then_BothSignaturesAreFound([Values] bool isPlain)
    => Assert.That(FormatDetector.DetectByMagic(isPlain ? PlainImage() : QemuImage()), Is.EqualTo(FormatDetector.Format.ParallelsHdd));

  /// <summary>One cluster in use on a 5 GiB disk: its size in bytes needs more than 32 bits.</summary>
  [Test, Category("HappyPath")]
  public void Given_ADiskOver4GiB_When_ItsEndIsRead_Then_TheLastClusterIsThere() {
    const uint clusterSectors = 2048;
    const uint clusters = 5 * 1024;
    var image = new byte[2 * 1024 * 1024];
    "WithouFreSpacExt"u8.CopyTo(image);
    Put(image, VersionField, 2);
    Put(image, ClusterSizeField, clusterSectors);
    Put(image, BatEntriesField, clusters);
    Put(image, BatEntriesField + 4, clusters * clusterSectors);
    Put(image, DataStartField, clusterSectors);
    Put(image, Bat + 4 * ((int)clusters - 1), 1);
    image.AsSpan(1024 * 1024).Fill(0xA5);

    using var source = new MemoryStream(image);
    using var disk = new ParallelsGuestDiskStream(source, new(source));
    Assert.That(disk.Length, Is.EqualTo(5L << 30));
    disk.Position = disk.Length - 1024 * 1024 - 1;
    Assert.That(disk.ReadByte(), Is.Zero);
    Assert.That(disk.ReadByte(), Is.EqualTo(0xA5));
  }

  [Test, Category("ExternalInterop")]
  public void Given_QemuImg_When_ItReadsTheSameImages_Then_ItAgrees() {
    if (!FsInteropToolbox.QemuImgAvailable)
      Assert.Ignore("qemu-img not found.");
    // qemu-img also counts an image left open as an error; its guest disk is compared all the same.
    foreach (var sound in SoundImages()) {
      var path = this.Store((byte[])sound.Arguments[0]!);
      var raw = Path.Combine(this._dir, "qemu.raw");
      Assert.That(Qemu($"convert -f parallels -O raw \"{path}\" \"{raw}\""), Is.Zero, sound.TestName);
      Assert.That(File.ReadAllBytes(raw), Is.EqualTo(GuestDisk()), sound.TestName);
    }
    foreach (var damaged in DamagedImages())
      Assert.That(Qemu($"check -f parallels \"{this.Store((byte[])damaged.Arguments[0]!)}\""), Is.Not.Zero, damaged.TestName);

    static int Qemu(string arguments) => FsInteropToolbox.RunPath("qemu-img", arguments).ExitCode;
  }
}
