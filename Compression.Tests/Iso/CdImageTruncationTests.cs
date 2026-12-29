using System.Buffers.Binary;
using System.Text;
using Compression.Lib;
using Compression.Registry;
using FileSystem.Iso;

namespace Compression.Tests.Iso;

/// <summary>
/// A BIN/CUE or MDF image has no field for its own length, so a copy that was cut short only shows
/// when a file or folder lies past its end. Such an image is damaged: what is there is extracted, what is
/// missing is named, and no zeros are passed off as file contents.
/// </summary>
[TestFixture]
public sealed class CdImageTruncationTests {
  private const int UserData = 2048;
  private const string Last = "Z.DAT";

  private string _dir = null!;

  [SetUp]
  public void SetUp() => this._dir = Directory.CreateTempSubdirectory("cwb_cdcut_").FullName;

  [TearDown]
  public void TearDown() {
    try { Directory.Delete(this._dir, true); } catch (IOException) { }
  }

  private static byte[] Pattern(int size, int seed) {
    var data = new byte[size];
    new Random(seed).NextBytes(data);
    return data;
  }

  private static readonly Dictionary<string, byte[]> Tree = new(StringComparer.Ordinal) {
    ["A.DAT"] = Pattern(9000, 1),
    ["SUB/B.DAT"] = Pattern(5000, 2),
    [Last] = Pattern(30_000, 3),
  };

  /// <summary>The tree under its plain ISO 9660 names, so both readers of the package name the files alike.</summary>
  private static byte[] Iso() {
    var options = new FormatCreateOptions {
      FormatSpecific = new(StringComparer.OrdinalIgnoreCase) { ["RockRidge"] = "False", ["Joliet"] = "False" },
    };
    return IsoFormatDescriptor.BufferedWriterFor([.. Tree.Select(kv => ArchiveInputInfo.InMemory(kv.Key, kv.Value))], options).Build();
  }

  private static IsoEntry Entry(byte[] iso, string name) {
    using var reader = new IsoReader(new MemoryStream(iso));
    return reader.Entries.Single(e => e.Name == name);
  }

  private static byte[] Sectors(byte[] iso, long count) => iso.AsSpan(0, checked((int)(count * UserData))).ToArray();

  /// <summary>Puts each 2048-byte block into a raw Mode 1 sector (ECMA-130), or leaves them as they are.</summary>
  private string Write(string name, byte[] iso, bool raw) {
    var image = iso;
    if (raw) {
      image = new byte[iso.Length / UserData * 2352];
      for (var i = 0; i < iso.Length / UserData; ++i) {
        image.AsSpan(i * 2352 + 1, 10).Fill(0xFF);
        image[i * 2352 + 15] = 1;
        iso.AsSpan(i * UserData, UserData).CopyTo(image.AsSpan(i * 2352 + 16));
      }
    }
    var path = Path.Combine(this._dir, name);
    File.WriteAllBytes(path, image);
    return path;
  }

  private string Target => Path.Combine(this._dir, "out");

  private Dictionary<string, byte[]> Written()
    => Directory.Exists(this.Target)
      ? Directory.GetFiles(this.Target, "*", SearchOption.AllDirectories)
        .ToDictionary(f => Path.GetRelativePath(this.Target, f).Replace('\\', '/'), File.ReadAllBytes, StringComparer.Ordinal)
      : [];

  private void AssertWritten(params string[] names) {
    var written = this.Written();
    Assert.That(written.Keys, Is.EquivalentTo(names));
    foreach (var name in names)
      Assert.That(written[name], Is.EqualTo(Tree[name]), name);
  }

  /// <summary>Points the folder's record in the root directory at another sector.</summary>
  private static byte[] WithFolderAt(byte[] iso, string folder, uint lba) {
    var root = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(iso.AsSpan(16 * UserData + 158))) * UserData;
    var id = Encoding.ASCII.GetBytes(folder);
    for (var at = root; iso[at] != 0; at += iso[at]) {
      if (!iso.AsSpan(at + 33, iso[at + 32]).SequenceEqual(id)) continue;
      var patched = iso.ToArray();
      BinaryPrimitives.WriteUInt32LittleEndian(patched.AsSpan(at + 2), lba);
      BinaryPrimitives.WriteUInt32BigEndian(patched.AsSpan(at + 6), lba);
      return patched;
    }
    throw new InvalidOperationException($"No folder {folder}.");
  }

  [TestCase("disc.bin", true)]
  [TestCase("disc.bin", false)]
  [TestCase("disc.mdf", true)]
  [TestCase("disc.mdf", false)]
  [Category("HappyPath")]
  public void GivenAWholeImage_WhenExtracted_ThenEveryFileIsThere(string name, bool raw) {
    var path = this.Write(name, Iso(), raw);

    Assert.That(ArchiveOperations.TestDetailed(path, null), Is.EqualTo(ArchiveTestResult.Ok));
    ArchiveOperations.Extract(path, this.Target, null, null);
    this.AssertWritten([.. Tree.Keys]);
  }

  [TestCase("disc.bin", true)] // a ".bin" of plain 2048-byte sectors opens as an ISO image
  [TestCase("disc.mdf", true)]
  [TestCase("disc.mdf", false)]
  [Category("EdgeCase")]
  public void GivenAnImageCutInsideAFile_WhenExtracted_ThenTheOthersAreWrittenAndTheFileIsNamed(string name, bool raw) {
    var iso = Iso();
    var files = Tree.Keys.Select(n => Entry(iso, n)).OrderBy(e => e.FirstSector).ToArray();
    var cut = files[^1];
    var path = this.Write(name, Sectors(iso, cut.FirstSector + 1), raw);

    Assert.That(ArchiveOperations.TestDetailed(path, null), Is.EqualTo(ArchiveTestResult.Corrupt));
    Assert.That(() => ArchiveOperations.Extract(path, this.Target, null, null),
      Throws.InstanceOf<InvalidDataException>().With.Message.Contains(cut.Name));
    this.AssertWritten([.. files[..^1].Select(e => e.Name)]);
  }

  [TestCase("disc.bin", true)]
  [TestCase("disc.mdf", true)]
  [Category("EdgeCase")]
  public void GivenAnImageCutBeforeAFolder_WhenOpened_ThenTheFolderIsNotSilentlyEmpty(string name, bool raw) {
    var iso = Iso();
    var path = this.Write(name, Sectors(iso, Entry(iso, "SUB").FirstSector), raw);

    Assert.That(ArchiveOperations.TestDetailed(path, null), Is.EqualTo(ArchiveTestResult.Corrupt));
    Assert.That(() => ArchiveOperations.Extract(path, this.Target, null, null), Throws.InstanceOf<InvalidDataException>());
    this.AssertWritten();
  }

  [TestCase("disc.bin")]
  [TestCase("disc.mdf")]
  [Category("EdgeCase")]
  public void GivenAFolderPastTheEnd_WhenExtracted_ThenTheRestIsWrittenAndTheFolderIsNamed(string name) {
    var iso = Iso();
    var path = this.Write(name, WithFolderAt(iso, "SUB", (uint)(iso.Length / UserData + 5)), raw: true);

    Assert.That(ArchiveOperations.TestDetailed(path, null), Is.EqualTo(ArchiveTestResult.Corrupt));
    Assert.That(ArchiveOperations.List(path, null).Select(e => e.Name), Is.EquivalentTo(new[] { "A.DAT", "SUB", Last }));
    Assert.That(() => ArchiveOperations.Extract(path, this.Target, null, null),
      Throws.InstanceOf<InvalidDataException>().With.Message.Contains("'SUB'"));
    this.AssertWritten("A.DAT", Last);
  }

  [TestCase("disc.bin")]
  [TestCase("disc.mdf")]
  [Category("EdgeCase")]
  public void GivenAFolderPastTheEnd_WhenOnlyAnIntactFileIsAskedFor_ThenItIsExtracted(string name) {
    var iso = Iso();
    var path = this.Write(name, WithFolderAt(iso, "SUB", (uint)(iso.Length / UserData + 5)), raw: true);

    ArchiveOperations.Extract(path, this.Target, null, ["A.DAT"]);
    this.AssertWritten("A.DAT");
  }

  [TestCase("disc.bin")]
  [TestCase("disc.mdf")]
  [Category("EdgeCase")]
  public void GivenAFolderPastTheEnd_WhenAFileInItIsAskedForToo_ThenTheFolderIsNamed(string name) {
    var iso = Iso();
    var path = this.Write(name, WithFolderAt(iso, "SUB", (uint)(iso.Length / UserData + 5)), raw: true);

    Assert.That(() => ArchiveOperations.Extract(path, this.Target, null, ["A.DAT", "SUB/B.DAT"]),
      Throws.InstanceOf<InvalidDataException>().With.Message.Contains("'SUB'"));
    this.AssertWritten("A.DAT");
  }

  [TestCase("disc.bin")]
  [TestCase("disc.mdf")]
  [Category("EdgeCase")]
  public void GivenAFolderThatContainsItself_WhenListed_ThenTheWalkEnds(string name) {
    var iso = Iso();
    var root = BinaryPrimitives.ReadUInt32LittleEndian(iso.AsSpan(16 * UserData + 158));
    var path = this.Write(name, WithFolderAt(iso, "SUB", root), raw: true);

    Assert.That(ArchiveOperations.List(path, null).Select(e => e.Name), Is.EquivalentTo(new[] { "A.DAT", "SUB", Last }));
  }

  [TestCase("disc.bin")]
  [TestCase("disc.mdf")]
  [Category("EdgeCase")]
  public void GivenAnImageThatEndsWithItsLastFile_WhenTested_ThenItIsWhole(string name) {
    var iso = Iso();
    var end = Tree.Keys.Select(n => Entry(iso, n)).Max(e => e.FirstSector + (e.Size + UserData - 1) / UserData);
    var path = this.Write(name, Sectors(iso, end), raw: true);

    Assert.That(ArchiveOperations.TestDetailed(path, null), Is.EqualTo(ArchiveTestResult.Ok));
  }
}
