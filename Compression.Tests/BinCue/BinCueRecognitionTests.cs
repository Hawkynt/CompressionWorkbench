using Compression.Lib;
using FileFormat.BinCue;
using Det = Compression.Lib.FormatDetector;

namespace Compression.Tests.BinCue;

/// <summary>
/// A ".bin" is a CD image only when its bytes say so, and whatever holds no readable volume is
/// refused with a reason instead of being shown as an empty disc.
/// </summary>
[TestFixture]
public sealed class BinCueRecognitionTests {
  private const int UserData = 2048;
  private static readonly byte[] Sync = [0x00, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x00];

  private string _dir = null!;

  [SetUp]
  public void SetUp() => this._dir = Directory.CreateTempSubdirectory("cwb_bincue_").FullName;

  [TearDown]
  public void TearDown() {
    try { Directory.Delete(this._dir, true); } catch (IOException) { }
  }

  private string Write(string name, byte[] content) {
    var path = Path.Combine(this._dir, name);
    File.WriteAllBytes(path, content);
    return path;
  }

  private static byte[] Iso() {
    var iso = new FileSystem.Iso.IsoWriter();
    iso.AddFile("A.TXT", "alpha"u8.ToArray());
    return iso.Build();
  }

  private static byte[] Noise(int length) {
    var noise = new byte[length];
    new Random(7).NextBytes(noise);
    noise[0] = 0x00; // no accidental signature at the very start
    return noise;
  }

  /// <summary>Puts each 2048-byte block into its own sector of the given layout.</summary>
  private static byte[] Frame(byte[] blocks, int sectorSize, int dataOffset) {
    var count = blocks.Length / UserData;
    var image = new byte[count * sectorSize];
    for (var i = 0; i < count; ++i) {
      if (sectorSize == 2352) {
        Sync.CopyTo(image, i * sectorSize);
        image[i * sectorSize + 15] = (byte)(dataOffset == 24 ? 2 : 1);
      }
      Array.Copy(blocks, i * UserData, image, i * sectorSize + dataOffset, UserData);
    }
    return image;
  }

  [TestCase(1)]
  [TestCase(5000)]
  [TestCase(2352 * 40)]
  [Category("EdgeCase")]
  public void GivenNoiseNamedBin_WhenOpened_ThenItIsNoCdImage(int length) {
    var path = this.Write("noise.bin", Noise(length));

    Assert.Multiple(() => {
      Assert.That(Det.Detect(path), Is.EqualTo(Det.Format.Unknown));
      Assert.That(ArchiveOperations.TestDetailed(path, null), Is.EqualTo(ArchiveTestResult.NotTestable));
      Assert.That(() => ArchiveOperations.List(path, null), Throws.InstanceOf<NotSupportedException>());
      Assert.That(() => ArchiveOperations.Extract(path, Path.Combine(this._dir, "out"), null, null),
        Throws.InstanceOf<NotSupportedException>());
    });
  }

  /// <summary>One descriptor or another registers a byte or two as a soft hint; ".bin" needs more than that.</summary>
  [Test, Category("EdgeCase")]
  public void GivenNoiseNamedBin_WhenItStartsWithAnyByte_ThenAWeakSignatureDoesNotClaimIt() {
    var noise = Noise(5000);
    var claimed = new List<string>();
    for (var first = 0; first < 256; ++first) {
      noise[0] = (byte)first;
      var format = Det.Detect(this.Write("noise.bin", noise));
      if (format != Det.Format.Unknown)
        claimed.Add($"{first:X2}={format}");
    }

    Assert.That(claimed, Is.Empty);
  }

  [TestCase(2352, 16)]
  [TestCase(2352, 24)]
  [TestCase(2336, 8)]
  [Category("HappyPath")]
  public void GivenAnIsoInCdSectors_WhenOpened_ThenItsFilesAreRead(int sectorSize, int dataOffset) {
    var path = this.Write("disc.bin", Frame(Iso(), sectorSize, dataOffset));
    var target = Path.Combine(this._dir, "out");

    ArchiveOperations.Extract(path, target, null, null);

    Assert.Multiple(() => {
      Assert.That(Det.Detect(path), Is.EqualTo(Det.Format.BinCue));
      Assert.That(ArchiveOperations.TestDetailed(path, null), Is.EqualTo(ArchiveTestResult.Ok));
      Assert.That(File.ReadAllText(Path.Combine(target, "A.TXT")), Is.EqualTo("alpha"));
    });
  }

  [Test, Category("EdgeCase")]
  public void GivenRawSectorsWithoutAnIsoVolume_WhenOpened_ThenTheReasonIsNamed() {
    var path = this.Write("mac.bin", Frame(new byte[20 * UserData], 2352, 16));

    Assert.Multiple(() => {
      Assert.That(Det.Detect(path), Is.EqualTo(Det.Format.BinCue));
      Assert.That(ArchiveOperations.TestDetailed(path, null), Is.EqualTo(ArchiveTestResult.NotTestable));
      Assert.That(() => ArchiveOperations.List(path, null),
        Throws.InstanceOf<NotSupportedException>().With.Message.Contains("no ISO 9660 volume"));
    });
  }

  [TestCase("CATALOG 0000012101954\r\nFILE \"my disc.bin\" BINARY\r\n  TRACK 01 MODE1/2352\r\n    INDEX 01 00:00:00\r\n", "my disc.bin")]
  [TestCase("\uFEFFFILE disc.bin BINARY\n  TRACK 01 AUDIO\n    INDEX 01 00:00:00\n", "disc.bin")]
  [Category("EdgeCase")]
  public void GivenACueSheet_WhenOpened_ThenTheErrorNamesTheImage(string sheet, string image) {
    var path = this.Write("disc.cue", System.Text.Encoding.UTF8.GetBytes(sheet));

    Assert.Multiple(() => {
      Assert.That(Det.Detect(path), Is.EqualTo(Det.Format.BinCue));
      Assert.That(ArchiveOperations.TestDetailed(path, null), Is.EqualTo(ArchiveTestResult.NotTestable));
      Assert.That(() => ArchiveOperations.List(path, null),
        Throws.InstanceOf<NotSupportedException>().With.Message.EndsWith(": " + image));
      Assert.That(() => ArchiveOperations.Extract(path, Path.Combine(this._dir, "out"), null, null),
        Throws.InstanceOf<NotSupportedException>().With.Message.EndsWith(": " + image));
    });
  }

  [Test, Category("EdgeCase")]
  public void GivenNoiseNamedCue_WhenTested_ThenItIsReportedAsDamaged() {
    var path = this.Write("noise.cue", Noise(5000));

    Assert.Multiple(() => {
      Assert.That(ArchiveOperations.TestDetailed(path, null), Is.EqualTo(ArchiveTestResult.Corrupt));
      Assert.That(() => ArchiveOperations.List(path, null), Throws.InstanceOf<InvalidDataException>());
    });
  }

  [Test, Category("HappyPath")]
  public void GivenABinToCreate_WhenTheTargetIsNewEmptyOrNoise_ThenItIsWrittenAsBinCue() {
    var missing = Path.Combine(this._dir, "new.bin");
    var empty = this.Write("empty.bin", []);
    var noise = this.Write("noise.bin", Noise(5000));

    Assert.That(new[] { missing, empty, noise }.Select(Det.DetectByExtensionForCreate), Is.All.EqualTo(Det.Format.BinCue));
  }
}
