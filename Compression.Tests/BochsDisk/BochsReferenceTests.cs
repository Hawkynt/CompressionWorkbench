using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Compression.Lib;
using FileFormat.BochsDisk;

namespace Compression.Tests.BochsDisk;

/// <summary>Images as Bochs' own <c>bximage</c> writes them; see <c>ReferenceVectors/README.md</c>.</summary>
[TestFixture]
public class BochsReferenceTests {
  private const int TypeField = 32;
  private const int SubtypeField = 48;
  private const int VersionField = 64;
  private const int HeaderSizeField = 68;
  private const int CatalogEntriesField = 72;
  private const int BitmapSizeField = 76;
  private const int ExtentSizeField = 80;
  private const int TimestampField = 84;
  private const int DiskSizeField = 88;
  private const int Catalog = 512;
  private const int FirstExtent = Catalog + 4 * 512;
  private const int ExtentStride = 512 + 4096;
  private const int LastExtent = 256;

  private string _dir = null!;

  [SetUp]
  public void SetUp() {
    FormatRegistration.EnsureInitialized();
    this._dir = Directory.CreateTempSubdirectory("cwb_bochs_").FullName;
  }

  [TearDown]
  public void TearDown() => Directory.Delete(this._dir, recursive: true);

  /// <summary>1 MiB and 3 sectors: data in the sectors 0-7, 641-642 and the last three, zeros in between.</summary>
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

  private static byte[] BximageImage() {
    using var file = typeof(BochsReferenceTests).Assembly.GetManifestResourceStream("BochsDiskVectors.bximage-growing.img.gz")!;
    using var gzip = new GZipStream(file, CompressionMode.Decompress);
    using var image = new MemoryStream();
    gzip.CopyTo(image);
    return image.ToArray();
  }

  /// <summary>
  /// The same image with the older header, which has no timestamp in front of the disk size:
  /// a 32-bit Bochs put the size in the timestamp's place, a 64-bit one left four bytes unused.
  /// </summary>
  private static byte[] Version1Image(bool is64Bit) {
    var image = With(BximageImage(), VersionField, 0x00010000);
    image.AsSpan(TimestampField, 12).Clear();
    BinaryPrimitives.WriteUInt64LittleEndian(image.AsSpan(is64Bit ? DiskSizeField : TimestampField), (ulong)GuestDisk().Length);
    return image;
  }

  /// <summary>Rubbish in a sector its bitmap does not mark: Bochs never clears a new extent.</summary>
  private static byte[] ImageWithUnmarkedRubbish() {
    var image = BximageImage();
    image.AsSpan(FirstExtent + ExtentStride + 512, 512).Fill(0xEE);
    return image;
  }

  private static void Put(byte[] image, int offset, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(offset), value);

  private static byte[] With(byte[] image, int offset, uint value) {
    Put(image, offset, value);
    return image;
  }

  private static byte[] WithText(int offset, string text) {
    var image = BximageImage();
    image.AsSpan(offset, 16).Clear();
    Encoding.ASCII.GetBytes(text, image.AsSpan(offset));
    return image;
  }

  private static IEnumerable<TestCaseData> SoundImages() {
    yield return new TestCaseData(BximageImage()).SetArgDisplayNames("as bximage wrote it");
    yield return new TestCaseData(Version1Image(is64Bit: false)).SetArgDisplayNames("header version 1 of a 32-bit Bochs");
    yield return new TestCaseData(Version1Image(is64Bit: true)).SetArgDisplayNames("header version 1 of a 64-bit Bochs");
    yield return new TestCaseData(ImageWithUnmarkedRubbish()).SetArgDisplayNames("rubbish in an unmarked sector");
  }

  private static IEnumerable<TestCaseData> DamagedImages() {
    yield return new TestCaseData(BximageImage()[..^512]).SetArgDisplayNames("cut inside the last extent");
    yield return new TestCaseData(BximageImage()[..(FirstExtent + ExtentStride)]).SetArgDisplayNames("cut behind the first extent");
    yield return new TestCaseData(BximageImage()[..1000]).SetArgDisplayNames("cut inside the catalog");
    yield return new TestCaseData(BximageImage()[..100]).SetArgDisplayNames("cut inside the header");
    yield return new TestCaseData(With(BximageImage(), Catalog, 1000)).SetArgDisplayNames("an extent far past the end");
    yield return new TestCaseData(With(BximageImage(), Catalog, 0xFFFFFFFE)).SetArgDisplayNames("the highest extent number");
    yield return new TestCaseData(With(BximageImage(), Catalog, 1)).SetArgDisplayNames("two extents at one place");
    yield return new TestCaseData(With(BximageImage(), CatalogEntriesField, LastExtent)).SetArgDisplayNames("catalog too small");
    yield return new TestCaseData(With(Version1Image(is64Bit: false), CatalogEntriesField, LastExtent)).SetArgDisplayNames("version 1 of a 32-bit Bochs, catalog too small");
    yield return new TestCaseData(With(Version1Image(is64Bit: true), CatalogEntriesField, LastExtent)).SetArgDisplayNames("version 1 of a 64-bit Bochs, catalog too small");
    yield return new TestCaseData(With(BximageImage(), HeaderSizeField, 1024)).SetArgDisplayNames("another header size");
    yield return new TestCaseData(With(BximageImage(), BitmapSizeField, 0)).SetArgDisplayNames("bitmap size zero");
    yield return new TestCaseData(With(BximageImage(), BitmapSizeField, uint.MaxValue)).SetArgDisplayNames("the highest bitmap size");
    yield return new TestCaseData(With(BximageImage(), ExtentSizeField, 0)).SetArgDisplayNames("extent size zero");
    yield return new TestCaseData(With(BximageImage(), ExtentSizeField, 4097)).SetArgDisplayNames("extent size odd");
    yield return new TestCaseData(With(BximageImage(), ExtentSizeField, 8192)).SetArgDisplayNames("bitmap too small for its extent");
    yield return new TestCaseData(With(BximageImage(), DiskSizeField + 4, 0x80000000)).SetArgDisplayNames("disk size over 63 bits");
    yield return new TestCaseData(With(BximageImage(), DiskSizeField, 1000)).SetArgDisplayNames("disk size not in whole sectors");
    yield return new TestCaseData(WithText(TypeField, "Other")).SetArgDisplayNames("another type");
    yield return new TestCaseData(WithText(SubtypeField, "Other")).SetArgDisplayNames("another subtype");
  }

  private static IEnumerable<TestCaseData> UnsupportedImages() {
    yield return new TestCaseData(With(BximageImage(), VersionField, 0x00030000)).SetArgDisplayNames("version 3");
    yield return new TestCaseData(WithText(SubtypeField, "Undoable")).SetArgDisplayNames("Undoable");
    yield return new TestCaseData(WithText(SubtypeField, "Volatile")).SetArgDisplayNames("Volatile");
  }

  private string Store(byte[] image) {
    var path = Path.Combine(this._dir, "image.redolog");
    File.WriteAllBytes(path, image);
    return path;
  }

  private byte[] Extracted(string name) => File.ReadAllBytes(Path.Combine(this._dir, "out", name));

  private void Extract(byte[] image, params string[] files) {
    using var stream = new MemoryStream(image);
    new BochsDiskFormatDescriptor().Extract(stream, Path.Combine(this._dir, "out"), null, files);
  }

  [TestCaseSource(nameof(SoundImages)), Category("ThirdPartyProof")]
  public void Given_ASoundImage_When_Extracted_Then_TheGuestDiskIsWhatBximagePacked(byte[] image) {
    this.Extract(image);

    Assert.That(this.Extracted("disk.raw"), Is.EqualTo(GuestDisk()));
    Assert.That(this.Extracted("FULL.redolog"), Is.EqualTo(image));
    Assert.That(Encoding.UTF8.GetString(this.Extracted("metadata.ini")),
      Does.Contain("catalog_entries=512\n").And.Contain("bitmap_bytes=1\n").And.Contain("extent_bytes=4096\n")
        .And.Contain("disk_size=1050112\n").And.Contain("extents_in_use=3\n").And.Contain("parse_status=ok\n"));
  }

  [TestCaseSource(nameof(SoundImages)), Category("ThirdPartyProof")]
  public void Given_ASoundImage_When_Tested_Then_ItPasses(byte[] image)
    => Assert.That(ArchiveOperations.TestDetailed(this.Store(image), null), Is.EqualTo(ArchiveTestResult.Ok));

  [TestCaseSource(nameof(DamagedImages)), Category("Exception")]
  public void Given_ADamagedImage_When_Tested_Then_ItFails(byte[] image)
    => Assert.That(ArchiveOperations.TestDetailed(this.Store(image), null), Is.EqualTo(ArchiveTestResult.Corrupt));

  [TestCaseSource(nameof(UnsupportedImages)), Category("Exception")]
  public void Given_AnImageWeCannotRead_When_Tested_Then_ItIsNotTestable(byte[] image)
    => Assert.That(ArchiveOperations.TestDetailed(this.Store(image), null), Is.EqualTo(ArchiveTestResult.NotTestable));

  /// <summary>An undoable log holds changes only; zeros in place of the base disk's sectors would be wrong data.</summary>
  [Test, Category("Exception")]
  public void Given_AnUndoableLog_When_Extracted_Then_NoDiskIsMadeUp() {
    var error = Assert.Throws<NotSupportedException>(() => this.Extract(WithText(SubtypeField, "Undoable")));

    Assert.That(error!.Message, Does.Contain("only the changes"));
    Assert.That(File.Exists(Path.Combine(this._dir, "out", "disk.raw")), Is.False);
    Assert.That(this.Extracted("FULL.redolog"), Is.Not.Empty);
  }

  [Test, Category("Exception")]
  public void Given_ACutImage_When_Extracted_Then_WhatIsLeftIsWrittenAndTheDamageNamed() {
    var error = Assert.Throws<InvalidDataException>(() => this.Extract(BximageImage()[..(FirstExtent + 2 * ExtentStride)]));

    var expected = GuestDisk();
    expected.AsSpan(LastExtent * 4096).Clear();
    Assert.That(error!.Message, Does.Contain("extent 256 lies past the end of the file"));
    Assert.That(this.Extracted("disk.raw"), Is.EqualTo(expected));
  }

  [Test, Category("Exception")]
  public void Given_ACutImage_When_OnlyItsMetadataIsAskedFor_Then_ThatIsNoError() {
    Assert.DoesNotThrow(() => this.Extract(BximageImage()[..^512], "metadata.ini"));
    Assert.That(Encoding.UTF8.GetString(this.Extracted("metadata.ini")), Does.Contain("parse_status=partial\n"));
  }

  [Test, Category("HappyPath")]
  public void Given_NoSuffix_When_Detected_Then_TheSignatureIsFound()
    => Assert.That(FormatDetector.DetectByMagic(BximageImage()), Is.EqualTo(FormatDetector.Format.BochsDisk));

  /// <summary>Reads that start and end inside sectors, across marked, unmarked and missing ones.</summary>
  [Test, Category("EdgeCase")]
  public void Given_OddReads_When_TheDiskIsRead_Then_EveryByteIsInItsPlace([Values(1, 511, 513, 5000)] int step) {
    using var source = new MemoryStream(ImageWithUnmarkedRubbish());
    using var disk = new BochsGuestDiskStream(source, new(source));
    var expected = GuestDisk();
    var buffer = new byte[step];
    foreach (var start in (int[])[0, 4000, 5 * 65536 - 100, expected.Length - 2000]) {
      disk.Position = start;
      for (var at = start; at < Math.Min(start + 6000, expected.Length);) {
        var n = disk.Read(buffer, 0, step);
        Assert.That(n, Is.EqualTo(Math.Min(step, expected.Length - at)));
        Assert.That(buffer.AsSpan(0, n).SequenceEqual(expected.AsSpan(at, n)), Is.True, $"at {at}");
        at += n;
      }
    }
  }

  /// <summary>Over 4 GiB, both halves of the size are in use and either could be taken for a size of its own.</summary>
  [Test, Category("EdgeCase")]
  public void Given_AVersion1ImageOver4GiB_When_Opened_Then_ItsSizeIsRight([Values] bool is64Bit, [Values(4L << 30, 5L << 30, (4L << 30) + 1024 * 1024)] long size) {
    var image = BximageImage();
    image.AsSpan(Catalog, 4 * 512).Fill(0xFF);
    Put(image, VersionField, 0x00010000);
    Put(image, BitmapSizeField, 4096);
    Put(image, ExtentSizeField, 16 * 1024 * 1024);
    image.AsSpan(TimestampField, 12).Clear();
    BinaryPrimitives.WriteInt64LittleEndian(image.AsSpan(is64Bit ? DiskSizeField : TimestampField), size);

    using var source = new MemoryStream(image);
    Assert.That(new BochsImage(source).DiskLength, Is.EqualTo(size));
  }

  /// <summary>One extent in use on a 5 GiB disk: its size needs more than 32 bits, its bitmap more than one sector.</summary>
  [Test, Category("HappyPath")]
  public void Given_ADiskOver4GiB_When_ItsEndIsRead_Then_TheLastExtentIsThere() {
    const uint extents = 1280;
    const int extentSize = 4 * 1024 * 1024;
    const int bitmapSize = extentSize / 512 / 8;
    var image = new byte[Catalog + 4 * extents + bitmapSize + extentSize];
    BximageImage().AsSpan(0, Catalog).CopyTo(image);
    Put(image, CatalogEntriesField, extents);
    Put(image, BitmapSizeField, bitmapSize);
    Put(image, ExtentSizeField, extentSize);
    BinaryPrimitives.WriteUInt64LittleEndian(image.AsSpan(DiskSizeField), 5UL << 30);
    image.AsSpan(Catalog, 4 * (int)extents).Fill(0xFF);
    Put(image, Catalog + 4 * ((int)extents - 1), 0);
    image[Catalog + 4 * (int)extents + bitmapSize - 1] = 0x80;
    image.AsSpan(image.Length - 1024).Fill(0xA5);

    using var source = new MemoryStream(image);
    using var disk = new BochsGuestDiskStream(source, new(source));
    Assert.That(disk.Length, Is.EqualTo(5L << 30));
    disk.Position = disk.Length - 513;
    Assert.That(disk.ReadByte(), Is.Zero);
    Assert.That(disk.ReadByte(), Is.EqualTo(0xA5));
  }

  /// <summary>Writing out the lost part of a large image as zeros could fill the disk.</summary>
  [Test, Category("Exception")]
  public void Given_LostExtents_When_TheDiskIsWritten_Then_TheyAreSkipped() {
    var image = BximageImage()[..FirstExtent];
    using var source = new ReadCounter(image);
    using var disk = new BochsGuestDiskStream(source, new(source));
    source.Reads = 0;
    using var target = File.Create(Path.Combine(this._dir, "disk.raw"));
    disk.CopyTo(target);

    Assert.That(source.Reads, Is.Zero);
    Assert.That(target.Length, Is.EqualTo(GuestDisk().Length));
  }

  private sealed class ReadCounter(byte[] image) : MemoryStream(image) {
    public int Reads;

    public override int Read(Span<byte> buffer) {
      ++this.Reads;
      return base.Read(buffer);
    }
  }

  [Test, Category("ExternalInterop")]
  public void Given_QemuImg_When_ItReadsTheSameImages_Then_ItAgrees() {
    if (!FsInteropToolbox.QemuImgAvailable)
      Assert.Ignore("qemu-img not found.");
    // QEMU knows version 1 only as a 32-bit Bochs wrote it.
    foreach (var image in (byte[][])[BximageImage(), Version1Image(is64Bit: false), ImageWithUnmarkedRubbish()]) {
      var raw = Path.Combine(this._dir, "qemu.raw");
      var path = this.Store(image);
      Assert.That(FsInteropToolbox.RunPath("qemu-img", $"convert -f bochs -O raw \"{path}\" \"{raw}\"").ExitCode, Is.Zero);
      Assert.That(File.ReadAllBytes(raw), Is.EqualTo(GuestDisk()));
    }
  }
}
