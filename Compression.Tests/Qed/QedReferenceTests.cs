using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Compression.Lib;
using FileFormat.Qed;

namespace Compression.Tests.Qed;

/// <summary>Images as <c>qemu-img</c> writes them; see <c>ReferenceVectors/README.md</c>.</summary>
[TestFixture]
public class QedReferenceTests {
  private const int ClusterSizeField = 4;
  private const int TableSizeField = 8;
  private const int HeaderSizeField = 12;
  private const int FeaturesField = 16;
  private const int CompatFeaturesField = 24;
  private const int AutoclearFeaturesField = 32;
  private const int L1OffsetField = 40;
  private const int DiskSizeField = 48;
  private const int BackingOffsetField = 56;
  private const int BackingSizeField = 60;

  private const int ClusterSize = 4096;
  private const int TableEntries = 2 * ClusterSize / 8;
  private const int L1 = 1 * ClusterSize;
  private const int FirstL2 = 4 * ClusterSize;
  private const int SecondL2 = 8 * ClusterSize;
  private const int FirstData = 3 * ClusterSize;
  private const int MiddleData = 6 * ClusterSize;
  private const int LastData = 7 * ClusterSize;
  private const int MiddleCluster = 80;
  private const int LastCluster = 1026;

  private string _dir = null!;

  [SetUp]
  public void SetUp() {
    FormatRegistration.EnsureInitialized();
    this._dir = Directory.CreateTempSubdirectory("cwb_qed_").FullName;
  }

  [TearDown]
  public void TearDown() => Directory.Delete(this._dir, recursive: true);

  /// <summary>4 MiB, 8 KiB and 3 sectors: data in the clusters 0, 80 and 1026, zeros in between.</summary>
  private static byte[] GuestDisk() {
    var disk = new byte[4 * 1024 * 1024 + 8192 + 3 * 512];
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
    using var file = typeof(QedReferenceTests).Assembly.GetManifestResourceStream("QedVectors.qemu.qed.gz")!;
    using var gzip = new GZipStream(file, CompressionMode.Decompress);
    using var image = new MemoryStream();
    gzip.CopyTo(image);
    return image.ToArray();
  }

  private static byte[] With32(byte[] image, int offset, uint value) {
    BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(offset), value);
    return image;
  }

  private static byte[] With64(byte[] image, int offset, ulong value) {
    BinaryPrimitives.WriteUInt64LittleEndian(image.AsSpan(offset), value);
    return image;
  }

  private static byte[] Overlay(string backingFile) {
    const int nameOffset = 64;
    var image = With64(QemuImage(), FeaturesField, 1);
    Encoding.UTF8.GetBytes(backingFile, image.AsSpan(nameOffset));
    return With32(With32(image, BackingOffsetField, nameOffset), BackingSizeField, (uint)Encoding.UTF8.GetByteCount(backingFile));
  }

  private static IEnumerable<TestCaseData> SoundImages() {
    yield return new TestCaseData(QemuImage()).SetArgDisplayNames("as qemu-img wrote it");
    yield return new TestCaseData(With64(QemuImage(), FeaturesField, 2)).SetArgDisplayNames("not closed");
    yield return new TestCaseData(With64(QemuImage(), CompatFeaturesField, 1UL << 40)).SetArgDisplayNames("unknown compatible feature");
    yield return new TestCaseData(With64(QemuImage(), AutoclearFeaturesField, 1UL << 40)).SetArgDisplayNames("unknown self-resetting feature");
    yield return new TestCaseData(With32(With32(QemuImage(), BackingOffsetField, 64), BackingSizeField, 5)).SetArgDisplayNames("backing file fields without their feature");
    yield return new TestCaseData(Overlay("")).SetArgDisplayNames("backing file without a name");
    yield return new TestCaseData((byte[])[.. QemuImage(), .. new byte[100]]).SetArgDisplayNames("part of a cluster behind the end");
    yield return new TestCaseData((byte[])[.. QemuImage(), .. new byte[ClusterSize]]).SetArgDisplayNames("an unused cluster at the end");
    yield return new TestCaseData(With32(QemuImage(), HeaderSizeField, 0)).SetArgDisplayNames("header size zero");
  }

  private static IEnumerable<TestCaseData> DamagedImages() {
    yield return Case("cut inside the last cluster", QemuImage()[..^512]);
    yield return Case("cut before the last table", QemuImage()[..SecondL2]);
    yield return Case("cut before the middle cluster", QemuImage()[..MiddleData]);
    yield return Case("cut inside the first L2 table", QemuImage()[..(FirstL2 + ClusterSize)]);
    yield return Case("cut inside the L1 table", QemuImage()[..(L1 + ClusterSize)]);
    yield return Case("cut inside the header", QemuImage()[..40]);
    yield return Case("two clusters at one place", With64(QemuImage(), FirstL2 + 8 * MiddleCluster, FirstData));
    yield return Case("a cluster far past the end", With64(QemuImage(), FirstL2, 1UL << 40));
    yield return Case("the highest cluster offset", With64(QemuImage(), FirstL2, ulong.MaxValue - ClusterSize + 1));
    yield return Case("a cluster offset in the reserved range", With64(QemuImage(), FirstL2, 2));
    yield return Case("a cluster off its boundary", With64(QemuImage(), FirstL2, FirstData + 512));
    yield return Case("a cluster inside the L1 table", With64(QemuImage(), FirstL2, L1));
    yield return Case("a cluster inside its own L2 table", With64(QemuImage(), FirstL2, FirstL2));
    yield return Case("a cluster past the end, behind the disk's end", With64(QemuImage(), SecondL2 + 8 * (TableEntries - 1), 1UL << 40));
    yield return Case("an L2 table far past the end", With64(QemuImage(), L1, 1UL << 40));
    yield return Case("an L2 table half past the end", With64(QemuImage(), L1 + 8, SecondL2 + ClusterSize));
    yield return Case("an L2 table past the end, behind the disk's end", With64(QemuImage(), L1 + 8 * (TableEntries - 1), 1UL << 40));
    yield return Case("two L2 tables at one place", With64(QemuImage(), L1, SecondL2));
    yield return Case("an L2 offset of one", With64(QemuImage(), L1, 1));
    yield return Case("an L2 table off its boundary", With64(QemuImage(), L1, FirstL2 + 512));
    yield return Case("backing file name outside the header", With32(Overlay("x.raw"), BackingOffsetField, ClusterSize - 2));
    yield return Case("cluster size zero", With32(QemuImage(), ClusterSizeField, 0));
    yield return Case("cluster size odd", With32(QemuImage(), ClusterSizeField, ClusterSize + 1));
    yield return Case("cluster size too small", With32(QemuImage(), ClusterSizeField, 2048));
    yield return Case("cluster size too large", With32(QemuImage(), ClusterSizeField, 1u << 27));
    yield return Case("table size zero", With32(QemuImage(), TableSizeField, 0));
    yield return Case("table size odd", With32(QemuImage(), TableSizeField, 3));
    yield return Case("table size too large", With32(QemuImage(), TableSizeField, 32));
    yield return Case("header over the L1 table", With32(QemuImage(), HeaderSizeField, 2));
    yield return Case("the highest header size", With32(QemuImage(), HeaderSizeField, uint.MaxValue));
    yield return Case("no L1 table", With64(QemuImage(), L1OffsetField, 0));
    yield return Case("L1 table off its boundary", With64(QemuImage(), L1OffsetField, L1 + 512));
    yield return Case("L1 table far past the end", With64(QemuImage(), L1OffsetField, 1UL << 40));
    yield return Case("disk size not in whole sectors", With64(QemuImage(), DiskSizeField, 1000));
    yield return Case("disk size over what the tables map", With64(QemuImage(), DiskSizeField, (ulong)TableEntries * TableEntries * ClusterSize + 512));
    yield return Case("disk size over 63 bits", With64(QemuImage(), DiskSizeField, 1UL << 63));

    static TestCaseData Case(string name, byte[] image) => new TestCaseData(image).SetArgDisplayNames(name);
  }

  private static IEnumerable<TestCaseData> UnsupportedImages() {
    yield return new TestCaseData(With64(QemuImage(), FeaturesField, 8)).SetArgDisplayNames("unknown feature");
    yield return new TestCaseData(Overlay("base.raw")).SetArgDisplayNames("changes to a backing file");
  }

  private string Store(byte[] image) {
    var path = Path.Combine(this._dir, "image.qed");
    File.WriteAllBytes(path, image);
    return path;
  }

  private byte[] Extracted(string name) => File.ReadAllBytes(Path.Combine(this._dir, "out", name));

  private void Extract(byte[] image, params string[] files) {
    using var stream = new MemoryStream(image);
    new QedFormatDescriptor().Extract(stream, Path.Combine(this._dir, "out"), null, files);
  }

  [TestCaseSource(nameof(SoundImages)), Category("ThirdPartyProof")]
  public void Given_ASoundImage_When_Extracted_Then_TheGuestDiskIsWhatQemuPacked(byte[] image) {
    this.Extract(image);

    Assert.That(this.Extracted("disk.raw"), Is.EqualTo(GuestDisk()));
    Assert.That(this.Extracted("FULL.qed"), Is.EqualTo(image));
    Assert.That(Encoding.UTF8.GetString(this.Extracted("metadata.ini")),
      Does.Contain("cluster_size=4096\n").And.Contain("image_size=4204032\n").And.Contain("has_backing_file=0\n").And.Contain("parse_status=ok\n"));
  }

  [TestCaseSource(nameof(SoundImages)), Category("ThirdPartyProof")]
  public void Given_ASoundImage_When_Tested_Then_ItPasses(byte[] image)
    => Assert.That(ArchiveOperations.TestDetailed(this.Store(image), null), Is.EqualTo(ArchiveTestResult.Ok));

  [TestCaseSource(nameof(DamagedImages)), Category("Exception")]
  public void Given_ADamagedImage_When_Tested_Then_ItFails(byte[] image)
    => Assert.That(ArchiveOperations.TestDetailed(this.Store(image), null), Is.EqualTo(ArchiveTestResult.Corrupt));

  [TestCaseSource(nameof(UnsupportedImages)), Category("Exception")]
  public void Given_AnImageWithoutAWholeDisk_When_Tested_Then_ItIsNotTestable(byte[] image)
    => Assert.That(ArchiveOperations.TestDetailed(this.Store(image), null), Is.EqualTo(ArchiveTestResult.NotTestable));

  [Test, Category("Exception")]
  public void Given_ADamagedOverlay_When_Tested_Then_ItFails()
    => Assert.That(ArchiveOperations.TestDetailed(this.Store(Overlay("base.raw")[..^512]), null), Is.EqualTo(ArchiveTestResult.Corrupt));

  /// <summary>Zeros in place of the backing file's clusters would be wrong data.</summary>
  [Test, Category("Exception")]
  public void Given_AnOverlay_When_Extracted_Then_NoDiskIsMadeUp() {
    var error = Assert.Throws<NotSupportedException>(() => this.Extract(Overlay("base.raw")));

    Assert.That(error!.Message, Does.Contain("base.raw"));
    Assert.That(File.Exists(Path.Combine(this._dir, "out", "disk.raw")), Is.False);
    Assert.That(Encoding.UTF8.GetString(this.Extracted("metadata.ini")), Does.Contain("backing_file=base.raw\n"));
    using var stream = new MemoryStream(Overlay("base.raw"));
    Assert.That(new QedFormatDescriptor().List(stream, null).Select(e => e.Name), Is.EqualTo(new[] { "FULL.qed", "metadata.ini" }));
  }

  [Test, Category("Exception")]
  public void Given_ACutImage_When_Extracted_Then_WhatIsLeftIsWrittenAndTheDamageNamed() {
    var error = Assert.Throws<InvalidDataException>(() => this.Extract(QemuImage()[..LastData]));

    var expected = GuestDisk();
    expected.AsSpan(LastCluster * ClusterSize).Clear();
    Assert.That(error!.Message, Does.Contain("L2 table 1 lies past the end of the file"));
    Assert.That(this.Extracted("disk.raw"), Is.EqualTo(expected));
  }

  [Test, Category("Exception")]
  public void Given_ALostCluster_When_Extracted_Then_ItIsNamedByItsPlaceOnTheDisk() {
    var error = Assert.Throws<InvalidDataException>(() => this.Extract(With64(QemuImage(), SecondL2 + 8 * (LastCluster - TableEntries), 1UL << 40)));
    Assert.That(error!.Message, Does.Contain("cluster 1026 lies past the end of the file"));
  }

  [Test, Category("Exception")]
  public void Given_ACutImage_When_OnlyItsMetadataIsAskedFor_Then_ThatIsNoError() {
    Assert.DoesNotThrow(() => this.Extract(QemuImage()[..^512], "metadata.ini"));
    Assert.That(Encoding.UTF8.GetString(this.Extracted("metadata.ini")), Does.Contain("parse_status=partial\n"));
  }

  [Test, Category("HappyPath")]
  public void Given_NoSuffix_When_Detected_Then_TheSignatureIsFound()
    => Assert.That(FormatDetector.DetectByMagic(QemuImage()), Is.EqualTo(FormatDetector.Format.Qed));

  /// <summary>The largest disk these tables can map is 4 GiB; its size needs more than 32 bits.</summary>
  [Test, Category("HappyPath")]
  public void Given_ADiskOver2GiB_When_Listed_Then_ItIsThere() {
    using var stream = new MemoryStream(With64(QemuImage(), DiskSizeField, 4UL << 30));
    Assert.That(new QedFormatDescriptor().List(stream, null).Single(e => e.Name == "disk.raw").OriginalSize, Is.EqualTo(4L << 30));
  }

  /// <summary>The last cluster of a 4 GiB disk: its place on the disk needs all of 32 bits, its end one more.</summary>
  [Test, Category("HappyPath")]
  public void Given_ADiskOf4GiB_When_Written_Then_TheLastClusterIsInItsPlace() {
    var image = With64(QemuImage(), DiskSizeField, 4UL << 30);
    image = With64(With64(image, L1 + 8, 0), L1 + 8 * (TableEntries - 1), SecondL2);
    image = With64(With64(image, SecondL2 + 8 * (LastCluster - TableEntries), 0), SecondL2 + 8 * (TableEntries - 1), LastData);

    var target = Written(image, out var damage);

    Assert.That(damage, Is.Null);
    Assert.That(target.Length, Is.EqualTo(4L << 30));
    Assert.That(target.Writes, Is.EqualTo(new[] { (0L, ClusterSize), ((long)MiddleCluster * ClusterSize, ClusterSize), ((4L << 30) - ClusterSize, ClusterSize) }));
  }

  /// <summary>Writing out the lost part of a large image as zeros could fill the disk.</summary>
  [Test, Category("Exception")]
  public void Given_LostClusters_When_TheDiskIsWritten_Then_TheyAreSkipped() {
    var target = Written(QemuImage()[..MiddleData], out var damage);

    Assert.That(damage, Is.Not.Null);
    Assert.That(target.Length, Is.EqualTo(GuestDisk().Length));
    Assert.That(target.Writes, Is.EqualTo(new[] { (0L, ClusterSize) }));
  }

  private static WriteLog Written(byte[] image, out string? damage) {
    using var source = new MemoryStream(image);
    var qed = new QedImage(source);
    damage = qed.Damage;
    var target = new WriteLog();
    qed.CopyTo(target);
    return target;
  }

  /// <summary>Notes where something is written, without keeping it.</summary>
  private sealed class WriteLog : Stream {
    private long _length;
    public List<(long Position, int Count)> Writes { get; } = [];
    public override bool CanRead => false;
    public override bool CanSeek => true;
    public override bool CanWrite => true;
    public override long Length => this._length;
    public override long Position { get; set; }
    public override void SetLength(long value) => this._length = value;
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) {
      this.Writes.Add((this.Position, count));
      this.Position += count;
    }
  }

  [Test, Category("ExternalInterop")]
  public void Given_QemuImg_When_ItReadsTheSameImages_Then_ItAgrees() {
    if (!FsInteropToolbox.QemuImgAvailable)
      Assert.Ignore("qemu-img not found.");
    const int leakedClustersOnly = 3;
    foreach (var sound in SoundImages()) {
      var path = this.Store((byte[])sound.Arguments[0]!);
      var raw = Path.Combine(this._dir, "qemu.raw");
      Assert.That(Qemu($"check -f qed \"{path}\""), Is.Zero.Or.EqualTo(leakedClustersOnly), sound.TestName);
      Assert.That(Qemu($"convert -f qed -O raw \"{path}\" \"{raw}\""), Is.Zero, sound.TestName);
      Assert.That(File.ReadAllBytes(raw), Is.EqualTo(GuestDisk()), sound.TestName);
    }
    foreach (var damaged in DamagedImages())
      Assert.That(Qemu($"check -f qed \"{this.Store((byte[])damaged.Arguments[0]!)}\""), Is.EqualTo(1).Or.EqualTo(2), damaged.TestName);
  }

  [Test, Category("ExternalInterop")]
  public void Given_AnOverlayMadeByQemuImg_When_Tested_Then_ItIsNotTestable() {
    if (!FsInteropToolbox.QemuImgAvailable)
      Assert.Ignore("qemu-img not found.");
    var disk = Path.Combine(this._dir, "base.raw");
    var overlay = Path.Combine(this._dir, "overlay.qed");
    File.WriteAllBytes(disk, GuestDisk());
    Assert.That(Qemu($"create -f qed -F raw -b \"{disk}\" \"{overlay}\""), Is.Zero);

    Assert.That(ArchiveOperations.TestDetailed(overlay, null), Is.EqualTo(ArchiveTestResult.NotTestable));
    Assert.That(Assert.Throws<NotSupportedException>(() => this.Extract(File.ReadAllBytes(overlay)))!.Message, Does.Contain(disk));
  }

  private static int Qemu(string arguments) => FsInteropToolbox.RunPath("qemu-img", arguments).ExitCode;
}
