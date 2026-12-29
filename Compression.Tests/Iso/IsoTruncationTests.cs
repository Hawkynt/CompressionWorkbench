using System.Buffers.Binary;
using System.Text;
using Compression.Lib;
using Compression.Registry;
using FileSystem.Iso;

namespace Compression.Tests.Iso;

/// <summary>
/// An ISO 9660 image that was cut short, or holds one file that cannot be decoded: every file that is whole
/// is extracted, none is left behind empty, and what is damaged is named.
/// </summary>
[TestFixture]
public sealed class IsoTruncationTests {
  private const int Sector = 2048;

  private string _dir = null!;

  [SetUp]
  public void SetUp() => this._dir = Directory.CreateTempSubdirectory("cwb_isocut_").FullName;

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
    ["a.dat"] = Pattern(9000, 1),
    ["sub/b.dat"] = Pattern(5000, 2),
    ["sub/c.dat"] = Pattern(30_000, 3),
    ["z.dat"] = Pattern(12_000, 4),
  };

  private static byte[] Iso(Dictionary<string, byte[]> tree, bool zisofs = false) {
    var options = new FormatCreateOptions {
      FormatSpecific = new(StringComparer.OrdinalIgnoreCase) { ["Zisofs"] = zisofs ? "True" : "False" },
    };
    return IsoFormatDescriptor.BufferedWriterFor([.. tree.Select(kv => ArchiveInputInfo.InMemory(kv.Key, kv.Value))], options).Build();
  }

  /// <summary>The image's files in the order their data lies in it.</summary>
  private static IsoEntry[] FilesInDiskOrder(byte[] iso) {
    using var reader = new IsoReader(new MemoryStream(iso));
    return [.. reader.Entries.Where(e => !e.IsDirectory).OrderBy(e => e.FirstSector)];
  }

  private string Write(byte[] iso) {
    var path = Path.Combine(this._dir, "disc.iso");
    File.WriteAllBytes(path, iso);
    return path;
  }

  private string Target => Path.Combine(this._dir, "out");

  private void AssertWritten(Dictionary<string, byte[]> tree, IEnumerable<string> names) {
    var written = Directory.GetFiles(this.Target, "*", SearchOption.AllDirectories)
      .ToDictionary(f => Path.GetRelativePath(this.Target, f).Replace('\\', '/'), File.ReadAllBytes, StringComparer.Ordinal);
    var expected = names.ToArray();
    Assert.That(written.Keys, Is.EquivalentTo(expected));
    foreach (var name in expected)
      Assert.That(written[name], Is.EqualTo(tree[name]), name);
  }

  [TestCase(0)]
  [TestCase(1)]
  [TestCase(2)]
  [TestCase(3)]
  [Category("EdgeCase")]
  public void GivenAnImageCutInsideAFile_WhenExtracted_ThenTheWholeFilesAreWrittenAndTheDamageIsNamed(int cutFile) {
    var iso = Iso(Tree);
    var files = FilesInDiskOrder(iso);
    var path = this.Write(iso[..checked((int)(files[cutFile].FirstSector * Sector + 100))]);

    Assert.That(ArchiveOperations.TestDetailed(path, null), Is.EqualTo(ArchiveTestResult.Corrupt));
    var error = Assert.Throws<InvalidDataException>(() => ArchiveOperations.Extract(path, this.Target, null, null))!;
    var lost = files[cutFile..];
    Assert.That(lost.Any(f => error.Message.Contains($"'{f.Name}'")), Is.True, error.Message);
    if (lost.Length > 1) Assert.That(error.Message, Does.Contain($"{lost.Length - 1} more"));
    this.AssertWritten(Tree, files[..cutFile].Select(f => f.Name));
    Assert.That(Directory.Exists(Path.Combine(this.Target, "sub")), Is.True);
  }

  [Test]
  [Category("EdgeCase")]
  public void GivenACutImage_WhenOnlyWholeFilesAreAskedFor_ThenThereIsNoError() {
    var iso = Iso(Tree);
    var files = FilesInDiskOrder(iso);
    var path = this.Write(iso[..checked((int)(files[^1].FirstSector * Sector))]);

    ArchiveOperations.Extract(path, this.Target, null, [files[0].Name]);
    this.AssertWritten(Tree, [files[0].Name]);
  }

  [Test]
  [Category("EdgeCase")]
  public void GivenACutImage_WhenALostFileIsExtractedOverAnOlderCopy_ThenTheCopyIsKept() {
    var iso = Iso(Tree);
    var lost = FilesInDiskOrder(iso)[^1];
    var path = this.Write(iso[..checked((int)(lost.FirstSector * Sector))]);
    var copy = Path.Combine(this.Target, lost.Name);
    Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
    File.WriteAllBytes(copy, Tree[lost.Name]);

    Assert.That(() => ArchiveOperations.Extract(path, this.Target, null, [lost.Name]), Throws.InstanceOf<InvalidDataException>());
    Assert.That(File.ReadAllBytes(copy), Is.EqualTo(Tree[lost.Name]));
  }

  [Test]
  [Category("EdgeCase")]
  public void GivenADamagedZisofsFile_WhenExtracted_ThenTheOthersAreWritten() {
    var tree = new Dictionary<string, byte[]>(StringComparer.Ordinal) {
      ["a.dat"] = new byte[100_000],
      ["b.dat"] = Pattern(5000, 5),
      ["c.dat"] = Pattern(5000, 6),
    };
    var iso = Iso(tree, zisofs: true);
    var packed = FilesInDiskOrder(iso).Single(e => e.Name == "a.dat");
    Assert.That(packed.StoredSize, Is.LessThan(packed.Size), "stored as zisofs");
    iso.AsSpan(checked((int)(packed.FirstSector * Sector)), 8).Clear(); // the zisofs magic
    var path = this.Write(iso);

    Assert.That(ArchiveOperations.TestDetailed(path, null), Is.EqualTo(ArchiveTestResult.Corrupt));
    Assert.That(() => ArchiveOperations.Extract(path, this.Target, null, null),
      Throws.InstanceOf<InvalidDataException>().With.Message.Contains("'a.dat'"));
    this.AssertWritten(tree, ["b.dat", "c.dat"]);
  }

  [TestCase("overwritten")]
  [TestCase("shortened")]
  [Category("EdgeCase")]
  public void GivenADamagedZisofsBlock_WhenExtracted_ThenTheOthersAreWritten(string damage) {
    var text = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Range(0, 20_000).Select(i => $"{i * 7919 % 10_007} ")));
    var tree = new Dictionary<string, byte[]>(StringComparer.Ordinal) { ["a.txt"] = text, ["b.dat"] = Pattern(5000, 5) };
    var iso = Iso(tree, zisofs: true);
    var packed = FilesInDiskOrder(iso).Single(e => e.Name == "a.txt");
    Assert.That(packed.StoredSize, Is.LessThan(packed.Size), "stored as zisofs");
    var stored = iso.AsSpan(checked((int)(packed.FirstSector * Sector)));
    var blockStart = BinaryPrimitives.ReadInt32LittleEndian(stored[16..]); // the block table follows the 16-byte header
    var blockEnd = BinaryPrimitives.ReadInt32LittleEndian(stored[20..]);
    if (damage == "overwritten") stored[(blockStart + 100)..(blockStart + 500)].Fill(0xFF);
    else BinaryPrimitives.WriteInt32LittleEndian(stored[20..], (blockStart + blockEnd) / 2);
    var path = this.Write(iso);

    Assert.That(() => ArchiveOperations.Extract(path, this.Target, null, null),
      Throws.InstanceOf<InvalidDataException>().With.Message.Contains("'a.txt'"));
    this.AssertWritten(tree, ["b.dat"]);
  }

  [Test]
  [Category("EdgeCase")]
  public void GivenAnEmptyFileRecordedPastTheEnd_WhenExtracted_ThenNothingIsMissing() {
    var tree = new Dictionary<string, byte[]>(StringComparer.Ordinal) { ["a.dat"] = Pattern(5000, 1) };
    var iso = Iso(tree);
    foreach (var record in DirectoryRecordsOf(iso, FilesInDiskOrder(iso).Single().FirstSector)) {
      iso.AsSpan(record + 2, 8).Fill(0x7F);
      iso.AsSpan(record + 10, 8).Clear();
    }
    var path = this.Write(iso);

    Assert.That(ArchiveOperations.TestDetailed(path, null), Is.EqualTo(ArchiveTestResult.Ok));
    ArchiveOperations.Extract(path, this.Target, null, null);
    Assert.That(File.ReadAllBytes(Path.Combine(this.Target, "a.dat")), Is.Empty);
  }

  [Test]
  [Category("EdgeCase")]
  public void GivenAFileTheReaderDoesNotSupport_WhenExtracted_ThenTheOthersAreWrittenAndTheImageIsNotCalledDamaged() {
    var iso = Iso(Tree);
    foreach (var record in DirectoryRecordsOf(iso, FilesInDiskOrder(iso).Single(e => e.Name == "a.dat").FirstSector))
      iso[record + 27] = 1; // an interleave gap without a file unit size
    var path = this.Write(iso);

    Assert.That(ArchiveOperations.TestDetailed(path, null), Is.EqualTo(ArchiveTestResult.NotTestable));
    Assert.That(() => ArchiveOperations.Extract(path, this.Target, null, null),
      Throws.InstanceOf<NotSupportedException>().With.Message.Contains("'a.dat'"));
    this.AssertWritten(Tree, Tree.Keys.Where(n => n != "a.dat"));
  }

  /// <summary>The offsets of the directory records, in either tree, whose data starts at <paramref name="lba"/>.</summary>
  private static IEnumerable<int> DirectoryRecordsOf(byte[] iso, long lba) {
    var both = new byte[8];
    BinaryPrimitives.WriteUInt32LittleEndian(both, checked((uint)lba));
    BinaryPrimitives.WriteUInt32BigEndian(both.AsSpan(4), checked((uint)lba));
    for (var at = 17 * Sector; at + 34 < lba * Sector; ++at)
      if (iso[at] >= 34 && iso.AsSpan(at + 2, 8).SequenceEqual(both))
        yield return at;
  }
}
