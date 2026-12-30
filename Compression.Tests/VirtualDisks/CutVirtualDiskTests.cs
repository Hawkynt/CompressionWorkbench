using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Compression.Lib;
using FileFormat.Vhdx;

namespace Compression.Tests.VirtualDisks;

/// <summary>VDI, VHD and VHDX images that lost their end; see <c>ReferenceVectors/README.md</c>.</summary>
[TestFixture]
public class CutVirtualDiskTests {
  private static readonly byte[] First = Pattern('a');
  private static readonly byte[] Last = Pattern('z');

  private string _dir = null!;

  [SetUp]
  public void SetUp() {
    FormatRegistration.EnsureInitialized();
    this._dir = Directory.CreateTempSubdirectory("cwb_cut_").FullName;
  }

  [TearDown]
  public void TearDown() => Directory.Delete(this._dir, recursive: true);

  [TestCase("dynamic.vdi")]
  [TestCase("mbr.vdi")]
  [TestCase("dynamic.vhd")]
  [TestCase("fixed.vhd")]
  [TestCase("dynamic.vhdx")]
  public void GivenAWholeImage_WhenTestedAndExtracted_ThenItIsSoundAndEveryFileIsThere(string name) {
    var path = this.Write(name, Image(name));

    Assert.That(ArchiveOperations.TestDetailed(path, null), Is.EqualTo(ArchiveTestResult.Ok));
    this.Extract(path);
    Assert.Multiple(() => {
      Assert.That(this.Extracted("A.BIN"), Is.EqualTo(First));
      Assert.That(this.Extracted("Z.BIN"), Is.EqualTo(Last));
    });
  }

  [TestCase("dynamic.vdi")]
  [TestCase("mbr.vdi")]
  [TestCase("dynamic.vhd")]
  [TestCase("dynamic.vhdx")]
  public void GivenAnImageCutInsideAFile_WhenTestedAndExtracted_ThenItIsDamagedAndTheOtherFilesAreWritten(string name) {
    var image = Image(name);
    this.AssertDamagedButFirstFileWritten(this.Write(name, image[..(image.AsSpan().IndexOf(Last) + 1000)]));
  }

  [Test]
  public void GivenAFixedVhdThatLostDataInFrontOfItsFooter_WhenTestedAndExtracted_ThenItIsDamaged() {
    var image = Image("fixed.vhd");
    byte[] cut = [.. image[..(image.AsSpan().IndexOf(Last) + 1024)], .. image[^512..]];

    var path = this.Write("fixed.vhd", cut);

    Assert.That(ArchiveOperations.TestDetailed(path, null), Is.EqualTo(ArchiveTestResult.Corrupt));
    Assert.Throws<InvalidDataException>(() => this.Extract(path));
  }

  /// <remarks>A VHD ends with a copy of its first sector, so its last block ends 512 bytes earlier.</remarks>
  [TestCase("dynamic.vdi", 1)]
  [TestCase("dynamic.vhd", 513)]
  [TestCase("dynamic.vhdx", 1)]
  public void GivenALastBlockThatLacksOneByte_WhenTested_ThenItIsDamaged(string name, int lost)
    => Assert.That(ArchiveOperations.TestDetailed(this.Write(name, Image(name)[..^lost]), null), Is.EqualTo(ArchiveTestResult.Corrupt));

  [Test]
  public void GivenADynamicVhdWithoutItsTrailingFooter_WhenTested_ThenItIsSound()
    => Assert.That(ArchiveOperations.TestDetailed(this.Write("a.vhd", Image("dynamic.vhd")[..^512]), null), Is.EqualTo(ArchiveTestResult.Ok));

  [TestCase("dynamic.vdi")]
  [TestCase("dynamic.vhd")]
  [TestCase("dynamic.vhdx")]
  public void GivenACutImage_WhenOnlyAWholeFileIsExtracted_ThenItSucceeds(string name) {
    var image = Image(name);
    var path = this.Write(name, image[..(image.AsSpan().IndexOf(Last) + 1000)]);

    this.Extract(path, "A.BIN");

    Assert.That(this.Extracted("A.BIN"), Is.EqualTo(First));
  }

  [TestCase("dynamic.vdi")]
  [TestCase("dynamic.vhd")]
  [TestCase("dynamic.vhdx")]
  public void GivenACutImage_WhenOnlyTheLostFileIsExtracted_ThenItFails(string name) {
    var image = Image(name);
    var path = this.Write(name, image[..(image.AsSpan().IndexOf(Last) + 1000)]);

    Assert.Throws<InvalidDataException>(() => this.Extract(path, "Z.BIN"));
  }

  [TestCase(0x100000, Description = "before the end of the headers")]
  [TestCase(0x200000, Description = "before the block table or the metadata")]
  public void GivenAVhdxCutBeforeItsTables_WhenTested_ThenItIsDamagedAndItsHeadersAreStillWritten(int length) {
    var path = this.Write("a.vhdx", Image("dynamic.vhdx")[..length]);

    Assert.That(ArchiveOperations.TestDetailed(path, null), Is.EqualTo(ArchiveTestResult.Corrupt));
    Assert.Throws<InvalidDataException>(() => this.Extract(path));
    Assert.That(this.Extracted("header_primary.bin"), Is.Not.Empty);
  }

  [Test]
  public void GivenAVhdxBlockThatNeedsAParentTheFileDoesNotName_WhenTested_ThenItIsDamaged() {
    var writer = new VhdxWriter();
    writer.SetDiskData(new byte[4 << 20].Select((_, i) => (byte)(i * 7)).ToArray());
    var image = writer.Build();
    var entry = image.AsSpan((int)BatOffset(image));
    BinaryPrimitives.WriteUInt64LittleEndian(entry, BinaryPrimitives.ReadUInt64LittleEndian(entry) | 7); // PARTIALLY_PRESENT

    Assert.That(ArchiveOperations.TestDetailed(this.Write("a.vhdx", image), null), Is.EqualTo(ArchiveTestResult.Corrupt));
  }

  private void AssertDamagedButFirstFileWritten(string path) {
    Assert.That(ArchiveOperations.TestDetailed(path, null), Is.EqualTo(ArchiveTestResult.Corrupt));
    var error = Assert.Throws<InvalidDataException>(() => this.Extract(path))!;
    Assert.Multiple(() => {
      Assert.That(error.Message, Does.Contain("damaged"));
      Assert.That(this.Extracted("A.BIN"), Is.EqualTo(First));
    });
  }

  private static long BatOffset(byte[] image) {
    var bat = new Guid("2DC27766-F623-4200-9D64-115E9BFD4A08");
    for (var entry = 0x30010; ; entry += 32)
      if (new Guid(image.AsSpan(entry, 16)) == bat)
        return BinaryPrimitives.ReadInt64LittleEndian(image.AsSpan(entry + 16));
  }

  private void Extract(string path, params string[] files)
    => ArchiveOperations.Extract(path, Path.Combine(this._dir, "out"), null, files.Length == 0 ? null : files);

  private byte[] Extracted(string name)
    => File.ReadAllBytes(Directory.EnumerateFiles(Path.Combine(this._dir, "out"), name, SearchOption.AllDirectories).Single());

  private string Write(string name, byte[] image) {
    var path = Path.Combine(this._dir, name);
    File.WriteAllBytes(path, image);
    return path;
  }

  private static byte[] Image(string name) {
    using var file = typeof(CutVirtualDiskTests).Assembly.GetManifestResourceStream($"VirtualDiskVectors.{name}.gz")!;
    using var gzip = new GZipStream(file, CompressionMode.Decompress);
    using var image = new MemoryStream();
    gzip.CopyTo(image);
    return image.ToArray();
  }

  /// <summary>The 3,000 bytes of <c>A.BIN</c> ('a') or <c>Z.BIN</c> ('z').</summary>
  private static byte[] Pattern(char seed)
    => Enumerable.Range(0, 94).SelectMany(i => SHA256.HashData(Encoding.ASCII.GetBytes($"{seed}:{i * 32}"))).Take(3000).ToArray();
}
