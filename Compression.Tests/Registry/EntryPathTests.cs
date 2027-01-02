using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using Compression.Lib;
using Compression.Registry;
using Compression.Tests.ConversionMatrix;

namespace Compression.Tests.Registry;

/// <summary>
/// Where an entry lands on disk: always below the output folder, and in its own folder under its
/// own name. Two dots inside a name (<c>refer..c</c>) are part of that name; only a path component
/// that is exactly <c>..</c> climbs, and it is left out as Info-ZIP's <c>unzip</c> does.
/// </summary>
[TestFixture]
public sealed class EntryPathTests {

  private string _root = "";
  private string _out = "";

  [SetUp]
  public void SetUp() {
    this._root = Path.Combine(Path.GetTempPath(), "cwb_entrypath_" + Guid.NewGuid().ToString("N")[..8]);
    this._out = Path.Combine(this._root, "a", "b", "out");
    Directory.CreateDirectory(this._out);
  }

  [TearDown]
  public void TearDown() {
    try { Directory.Delete(this._root, recursive: true); } catch { /* best effort */ }
  }

  private static string[] Below(string folder) => [.. Directory.EnumerateFileSystemEntries(folder, "*", SearchOption.AllDirectories)
    .Select(p => Path.GetRelativePath(folder, p).Replace('\\', '/') + (Directory.Exists(p) ? "/" : ""))
    .Order(StringComparer.Ordinal)];

  /// <summary>What lies in the scratch tree but not in the output folder.</summary>
  private string[] Escaped() => [.. Below(this._root).Where(static p => p is not ("a/" or "a/b/" or "a/b/out/") && !p.StartsWith("a/b/out/", StringComparison.Ordinal))];

  [TestCase("a/refer..c", "a/refer..c", TestName = "GivenTwoDotsInsideAName_WhenWritten_ThenFolderAndNameAreKept")]
  [TestCase("v1..v2/x.txt", "v1..v2/x.txt", TestName = "GivenTwoDotsInsideAFolderName_WhenWritten_ThenTheFolderIsKept")]
  [TestCase("a/..hidden", "a/..hidden", TestName = "GivenTwoLeadingDots_WhenWritten_ThenTheNameIsKept")]
  [TestCase("a/...", "a/...", TestName = "GivenThreeDots_WhenWritten_ThenTheNameIsKept", ExcludePlatform = "Win", Reason = "Windows drops trailing dots")]
  [TestCase("../x.txt", "x.txt", TestName = "GivenALeadingParent_WhenWritten_ThenItIsLeftOut")]
  [TestCase("ok/../../x.txt", "ok/x.txt", TestName = "GivenParentsInTheMiddle_WhenWritten_ThenTheyAreLeftOut")]
  [TestCase("..\\..\\x.txt", "x.txt", TestName = "GivenBackslashParents_WhenWritten_ThenTheyAreLeftOut")]
  [TestCase("/abs/x.txt", "abs/x.txt", TestName = "GivenAnAbsolutePath_WhenWritten_ThenItIsBelowTheTarget")]
  [TestCase("./a//x.txt", "a/x.txt", TestName = "GivenCurrentFolderAndEmptyComponents_WhenWritten_ThenTheyAreLeftOut")]
  [TestCase("..", "_", TestName = "GivenOnlyAParent_WhenWritten_ThenTheFileIsAnUnderscore")]
  [Category("BoundaryCase")]
  public void File(string name, string expected) {
    FormatHelpers.WriteFile(this._out, name, [7]);
    Assert.Multiple(() => {
      Assert.That(Below(this._out).Where(static p => !p.EndsWith('/')), Is.EqualTo(new[] { expected }));
      Assert.That(this.Escaped(), Is.Empty);
    });
  }

  [TestCase("a/x..y/", "a/x..y", TestName = "GivenTwoDotsInsideAName_WhenTheFolderIsCreated_ThenItsParentIsKept")]
  [TestCase("../../esc/", "esc", TestName = "GivenLeadingParents_WhenTheFolderIsCreated_ThenItIsBelowTheTarget")]
  [TestCase("/esc", "esc", TestName = "GivenAnAbsolutePath_WhenTheFolderIsCreated_ThenItIsBelowTheTarget")]
  [TestCase("../", "", TestName = "GivenOnlyAParent_WhenTheFolderIsCreated_ThenItIsTheTargetItself")]
  [Category("BoundaryCase")]
  public void Folder(string name, string expected) {
    var made = FormatHelpers.CreateEntryDirectory(this._out, name);
    Assert.Multiple(() => {
      Assert.That(Path.GetFullPath(made).TrimEnd(Path.DirectorySeparatorChar), Is.EqualTo(Path.GetFullPath(Path.Combine(this._out, expected)).TrimEnd(Path.DirectorySeparatorChar)));
      Assert.That(Directory.Exists(made));
      Assert.That(this.Escaped(), Is.Empty);
    });
  }

  /// <summary>An archive of .NET's own writer; a null content is a folder.</summary>
  private string Foreign(string format, params (string Name, string? Content)[] entries) {
    var path = Path.Combine(this._out, "in." + format);
    using var file = System.IO.File.Create(path);
    if (format == "tar") {
      using var tar = new TarWriter(file, TarEntryFormat.Ustar);
      foreach (var (name, content) in entries)
        tar.WriteEntry(content == null ? new UstarTarEntry(TarEntryType.Directory, name) : new UstarTarEntry(TarEntryType.RegularFile, name) {
          DataStream = new MemoryStream(Encoding.ASCII.GetBytes(content)),
        });
    } else {
      using var zip = new ZipArchive(file, ZipArchiveMode.Create);
      foreach (var (name, content) in entries) {
        using var target = zip.CreateEntry(content == null ? name + "/" : name).Open();
        if (content != null) target.Write(Encoding.ASCII.GetBytes(content));
      }
    }
    return path;
  }

  [TestCase("tar"), TestCase("zip"), Category("HappyPath")]
  public void GivenTwoNamesakesWithTwoDots_WhenExtracted_ThenBothFilesSurvive(string format) {
    var archive = this.Foreign(format, ("a/refer..c", "one"), ("b/refer..c", "two"), ("v1..v2/x.txt", "three"));
    var target = Path.Combine(this._out, "x");
    ArchiveOperations.Extract(archive, target, null, null);
    Assert.Multiple(() => {
      Assert.That(Below(target).Where(static p => !p.EndsWith('/')), Is.EqualTo(new[] { "a/refer..c", "b/refer..c", "v1..v2/x.txt" }));
      Assert.That(ArchiveOperations.ExtractEntry(archive, "a/refer..c", null), Is.EqualTo("one"u8.ToArray()));
      Assert.That(ArchiveOperations.ExtractEntry(archive, "b/refer..c", null), Is.EqualTo("two"u8.ToArray()));
    });
  }

  [TestCase("tar"), TestCase("zip"), Category("ErrorHandling")]
  public void GivenEntriesThatPointOutside_WhenExtracted_ThenNothingLeavesTheTarget(string format) {
    var outside = Path.Combine(this._root, "abs");
    var archive = this.Foreign(format, ("../../esc_dir", null), ("../esc.txt", "x"), (outside.Replace('\\', '/'), null), ("ok/fine.txt", "y"));
    ArchiveOperations.Extract(archive, this._out, null, null);
    Assert.Multiple(() => {
      Assert.That(this.Escaped(), Is.Empty);
      Assert.That(Directory.Exists(Path.Combine(this._out, "esc_dir")));
      Assert.That(System.IO.File.Exists(Path.Combine(this._out, "ok", "fine.txt")));
    });
  }

  private static IEnumerable<TestCaseData> CreatableFormats() => ConversionMatrixSupport.AllTargets()
    .Where(static d => ConversionMatrixSupport.CanBeSyntheticSource(d))
    .Select(static d => new TestCaseData(d.Id).SetName($"GivenAFolderNamedParent_WhenExtracted_ThenNothingLeavesTheTarget({d.Id})"));

  /// <summary>
  /// Every format that writes folders: the image's folder name is overwritten with <c>..</c>. A
  /// reader may refuse the result (a checksum or the name), but must not write outside the target.
  /// </summary>
  [TestCaseSource(nameof(CreatableFormats)), Category("ErrorHandling")]
  public void Sweep(string id) {
    const int LargestImage = 64 << 20;
    var ops = FormatRegistry.GetArchiveOps(id)!;
    var path = Path.Combine(this._root, "image");
    byte[] image;
    try {
      using (var file = System.IO.File.Create(path))
        ((IArchiveCreatable)ops).Create(file, [
          new ArchiveInputInfo("qz", "qz", IsDirectory: true),
          new ArchiveInputInfo("qz/folder", "qz/folder", IsDirectory: true),
          ArchiveInputInfo.InMemory("qz/file.txt", "payload"u8.ToArray()),
        ], new FormatCreateOptions());
      if (new FileInfo(path).Length > LargestImage) Assert.Pass("image too large for the sweep");
      image = System.IO.File.ReadAllBytes(path);
    } catch (Exception e) when (e is not SuccessException) {
      Assert.Pass("the format takes no folders: " + e.Message);
      return;
    } finally {
      System.IO.File.Delete(path);
    }

    var patched = 0;
    for (var i = 0; i + 1 < image.Length; ++i) {
      var step = (image[i] | 0x20) != 'q' ? 0 : (image[i + 1] | 0x20) == 'z' ? 1 : i + 2 < image.Length && image[i + 1] == 0 && (image[i + 2] | 0x20) == 'z' ? 2 : 0;
      if (step == 0) continue;
      image[i] = image[i + step] = (byte)'.';
      ++patched;
    }

    string outcome;
    try {
      using var stream = new MemoryStream(image, writable: false);
      ops.Extract(stream, this._out, null, null);
      outcome = "extracted " + string.Join(' ', Below(this._out));
    } catch (Exception e) {
      outcome = "refused: " + e.GetType().Name;
    }

    Assert.That(this.Escaped(), Is.Empty);
    TestContext.Out.WriteLine($"{patched} names patched, {outcome}");
  }
}
