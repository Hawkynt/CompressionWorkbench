using System.Formats.Tar;
using System.Text;
using Compression.Lib;
using Compression.Registry;
using Compression.Tests.ConversionMatrix;

namespace Compression.Tests.Registry;

/// <summary>
/// Entry names longer than one path component of the host may be (255 bytes of UTF-8, on Windows
/// 255 UTF-16 units) used to end the whole extraction at that entry. They are extracted under a
/// shortened name; a rebuild, which would write the shortened name back, refuses instead.
/// </summary>
[TestFixture]
public sealed class LongEntryNameTests {

  private static readonly string LongFile = new string('n', 300) + ".txt";
  private static readonly string LongFolder = new('d', 300);

  private string _root = "";

  [SetUp]
  public void SetUp() {
    this._root = Path.Combine(Path.GetTempPath(), "cwb_longname_" + Guid.NewGuid().ToString("N")[..8]);
    Directory.CreateDirectory(this._root);
  }

  [TearDown]
  public void TearDown() {
    try { Directory.Delete(this._root, recursive: true); } catch { /* best effort */ }
  }

  private static int HostLength(string name, bool windows) => windows ? name.Length : Encoding.UTF8.GetByteCount(name);

  [TestCase(false, 'n', 255, TestName = "GivenANameOfExactly255Bytes_WhenMadeSafeForPosix_ThenItIsUnchanged")]
  [TestCase(true, 'ü', 255, TestName = "GivenANameOfExactly255Characters_WhenMadeSafeForWindows_ThenItIsUnchanged")]
  [TestCase(false, '語', 85, TestName = "GivenEightyFiveWideCharacters_WhenMadeSafeForPosix_ThenTheyAreUnchanged")]
  [Category("BoundaryCase")]
  public void Fits(bool windows, char letter, int count) {
    var name = new string(letter, count);
    Assert.That(FormatHelpers.HostFileName(name, windows), Is.EqualTo(name));
  }

  [TestCase(false, "n", 252, ".txt", TestName = "GivenANameOneByteTooLong_WhenMadeSafeForPosix_ThenItFitsAndKeepsItsExtension")]
  [TestCase(true, "n", 252, ".txt", TestName = "GivenANameOneCharacterTooLong_WhenMadeSafeForWindows_ThenItFitsAndKeepsItsExtension")]
  [TestCase(false, "語", 86, "", TestName = "GivenEightySixWideCharacters_WhenMadeSafeForPosix_ThenTheNameFits")]
  [TestCase(false, "😀", 100, ".gz", TestName = "GivenSurrogatePairs_WhenMadeSafeForPosix_ThenNoneIsCutInHalf")]
  [TestCase(true, "😀", 200, ".gz", TestName = "GivenSurrogatePairs_WhenMadeSafeForWindows_ThenNoneIsCutInHalf")]
  [Category("BoundaryCase")]
  public void TooLong(bool windows, string letter, int count, string extension) {
    var name = string.Concat(Enumerable.Repeat(letter, count)) + extension;
    var host = FormatHelpers.HostFileName(name, windows);
    Assert.Multiple(() => {
      Assert.That(HostLength(host, windows), Is.InRange(200, 255));
      Assert.That(host, Does.StartWith(letter).And.EndWith(extension));
      Assert.That(Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(host)), Is.EqualTo(host), "a cut surrogate pair does not survive UTF-8");
      Assert.That(FormatHelpers.HostFileName(name, windows), Is.EqualTo(host), "the same name always gives the same file");
      Assert.That(FormatHelpers.HostFileName(host, windows), Is.EqualTo(host), "a shortened name is not shortened again");
    });
  }

  [Test, Category("BoundaryCase")]
  public void GivenAnExtensionLongerThanTheLimit_WhenMadeSafe_ThenTheNameFits()
    => Assert.That(FormatHelpers.HostFileName("a." + new string('x', 400), windows: false), Has.Length.InRange(200, 255));

  [Test, Category("BoundaryCase")]
  public void GivenNamesThatDifferOnlyBehindTheCut_WhenMadeSafe_ThenTheyStayDistinct() {
    var names = Enumerable.Range(0, 500).Select(static i => new string('n', 300) + i + ".txt").ToArray();
    Assert.That(names.Select(static n => FormatHelpers.HostFileName(n, windows: true)).Distinct(StringComparer.OrdinalIgnoreCase).Count(), Is.EqualTo(names.Length));
  }

  /// <summary>An archive of .NET's own writer.</summary>
  private string Foreign(string extension) {
    var path = Path.Combine(this._root, "in." + extension);
    (string Name, string Content)[] entries = [("a.txt", "1"), (LongFile, "2"), (LongFolder + "/one.txt", "3"), (LongFolder + "/two.txt", "4"), ("z.txt", "5")];
    using var file = File.Create(path);
    if (extension == "tar") {
      using var tar = new TarWriter(file, TarEntryFormat.Pax);
      foreach (var (name, content) in entries)
        tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = new MemoryStream(Encoding.ASCII.GetBytes(content)) });
    } else {
      using var zip = new System.IO.Compression.ZipArchive(file, System.IO.Compression.ZipArchiveMode.Create);
      foreach (var (name, content) in entries) {
        using var target = zip.CreateEntry(name).Open();
        target.Write(Encoding.ASCII.GetBytes(content));
      }
    }
    return path;
  }

  [TestCase("tar"), TestCase("zip"), Category("HappyPath")]
  public void GivenLongNames_WhenExtracted_ThenEveryFileIsThereAndEachShortenedNameIsReported(string extension) {
    var archive = this.Foreign(extension);
    var target = Path.Combine(this._root, "out");
    var reported = new Dictionary<string, string>();
    using (FormatHelpers.WatchShortenedNames((name, host) => reported[name] = host))
      ArchiveOperations.Extract(archive, target, null, null);
    string Read(params string[] parts) => File.ReadAllText(Path.Combine([target, .. parts]));
    Assert.Multiple(() => {
      Assert.That(reported.Keys, Is.EquivalentTo(new[] { LongFile, LongFolder }));
      Assert.That(Directory.GetFiles(target, "*", SearchOption.AllDirectories), Has.Length.EqualTo(5));
      Assert.That(Read("a.txt") + Read(reported[LongFile]) + Read(reported[LongFolder], "one.txt") + Read(reported[LongFolder], "two.txt") + Read("z.txt"), Is.EqualTo("12345"));
    });
  }

  [TestCase("tar"), TestCase("zip"), Category("HappyPath")]
  public void GivenALongName_WhenOnlyThatEntryIsRead_ThenItsBytesAreReturned(string extension) {
    var archive = this.Foreign(extension);
    Assert.Multiple(() => {
      Assert.That(ArchiveOperations.ExtractEntry(archive, LongFile, null), Is.EqualTo("2"u8.ToArray()));
      Assert.That(ArchiveOperations.ExtractEntry(archive, LongFolder + "/two.txt", null), Is.EqualTo("4"u8.ToArray()));
      using var entry = Compression.Registry.Streaming.TemporaryExtractedEntryStream.Open(
        FormatRegistry.GetArchiveOps(extension == "tar" ? "Tar" : "Zip")!, new MemoryStream(File.ReadAllBytes(archive)), LongFile, null);
      Assert.That(entry.ReadByte(), Is.EqualTo((int)'2'));
    });
  }

  [TestCase("tar"), TestCase("zip"), Category("HappyPath")]
  public void GivenLongNames_WhenTested_ThenTheArchiveIsSound(string extension)
    => Assert.That(ArchiveOperations.TestDetailed(this.Foreign(extension), null), Is.EqualTo(ArchiveTestResult.Ok));

  /// <summary>A rebuild reads the names back from the disk, so it must not get shortened ones.</summary>
  [Test, Category("ErrorHandling")]
  public void GivenALongName_WhenTheArchiveIsRebuilt_ThenItIsRefusedAndUnchanged() {
    var bytes = File.ReadAllBytes(this.Foreign("zip"));
    using var archive = new MemoryStream();
    archive.Write(bytes);
    var ops = FormatRegistry.GetArchiveOps("Zip")!;
    Assert.Multiple(() => {
      Assert.Throws<PathTooLongException>(() => RebuildVerb.EditViaRebuild(archive, ops, (IArchiveCreatable)ops, static _ => { }));
      Assert.That(archive.ToArray(), Is.EqualTo(bytes));
      Assert.Throws<PathTooLongException>(() => ArchiveShrinker.ShrinkViaRebuild(archive, new MemoryStream(), ops, (IArchiveCreatable)ops, [1 << 20]));
    });
  }

  [Test, Category("ErrorHandling")]
  public void GivenALongName_WhenConvertedThroughTheDisk_ThenItIsNotRenamedSilently() {
    var target = Path.Combine(this._root, "out.7z");
    Assert.Throws<PathTooLongException>(() => ArchiveOperations.Convert(this.Foreign("tar"), target, null));
    Assert.That(File.Exists(target), Is.False);
  }

  private static IEnumerable<TestCaseData> CreatableFormats() => ConversionMatrixSupport.AllTargets()
    .Where(static d => ConversionMatrixSupport.CanBeSyntheticSource(d))
    .Select(static d => new TestCaseData(d.Id).SetName($"GivenALongName_WhenExtracted_ThenTheOtherFilesFollow({d.Id})"));

  /// <summary>Every format that can be created and stores the long name: nothing may be missing after it.</summary>
  [TestCaseSource(nameof(CreatableFormats)), Category("HappyPath")]
  public void Sweep(string id) {
    const int LargestImage = 64 << 20;
    var ops = FormatRegistry.GetArchiveOps(id)!;
    // 130 letters of two bytes: too long for a Linux file name, short enough for the 255 UTF-16 units of most formats.
    var name = new string('ü', 130) + ".txt";
    var path = Path.Combine(this._root, "image");
    List<ArchiveEntryInfo> listed;
    byte[] image;
    try {
      using (var file = File.Create(path))
        ((IArchiveCreatable)ops).Create(file, [
          ArchiveInputInfo.InMemory("a.txt", "first"u8.ToArray()), ArchiveInputInfo.InMemory(name, "payload"u8.ToArray()), ArchiveInputInfo.InMemory("z.txt", "last"u8.ToArray()),
        ], new FormatCreateOptions());
      if (new FileInfo(path).Length > LargestImage) Assert.Pass("image too large for the sweep");
      image = File.ReadAllBytes(path);
      listed = ops.List(new MemoryStream(image, writable: false), null);
    } catch (Exception e) when (e is not SuccessException) {
      Assert.Pass("the format does not take the name: " + e.Message);
      return;
    }

    if (!listed.Any(e => e.Name.EndsWith(name, StringComparison.Ordinal))) Assert.Pass("the format stores another name");
    var target = Path.Combine(this._root, "out");
    Directory.CreateDirectory(target);
    ops.Extract(new MemoryStream(image, writable: false), target, null, null);
    var contents = Directory.GetFiles(target, "*", SearchOption.AllDirectories).Select(File.ReadAllText).ToArray();
    Assert.That(contents, Is.SupersetOf(new[] { "first", "payload", "last" }));
    TestContext.Out.WriteLine("stores and extracts the long name");
  }
}
