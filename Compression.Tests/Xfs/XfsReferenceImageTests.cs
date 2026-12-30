using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using Compression.Lib;
using Compression.Registry;
using FileSystem.Cxfs;
using FileSystem.Xfs;

namespace Compression.Tests.Xfs;

/// <summary>
/// Images <c>mkfs.xfs</c> made, whole and damaged; see <c>ReferenceVectors/README.md</c> for the
/// tree they hold.
/// </summary>
[TestFixture]
public sealed class XfsReferenceImageTests {
  private static readonly string[] Images = ["v5", "groups", "plain", "bigfolders", "v4", "v4types"];

  private string _folder = null!;

  [SetUp]
  public void SetUp() {
    this._folder = Path.Combine(Path.GetTempPath(), "cwb_xfs_ref_" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(this._folder);
  }

  [TearDown]
  public void TearDown() => Directory.Delete(this._folder, recursive: true);

  [TestCaseSource(nameof(Images))]
  public void EveryFileOfAnImage_IsReadAsItWasWritten(string name) {
    var target = Path.Combine(this._folder, "out");
    Extract(Image(name), target);

    Assert.Multiple(() => {
      AssertTree(target);
      Assert.That(Directory.Exists(Path.Combine(target, "empty")), "the empty folder");
      Assert.That(this.Verdict(Image(name)), Is.EqualTo(ArchiveTestResult.Ok));
    });
  }

  [TestCase("v5")]
  [TestCase("v4")]
  public void TheTimeOfAFile_IsThatOfItsLastChange(string name) {
    using var image = new MemoryStream(Image(name));

    var entry = new XfsFormatDescriptor().List(image, null).Single(e => e.Name == "short.txt");

    Assert.That(entry.LastModified, Is.EqualTo(DateTimeOffset.FromUnixTimeSeconds(1700000000).UtcDateTime));
  }

  [TestCaseSource(nameof(Images))]
  public void ACutImage_FailsTheTest_AndNeverGivesAWrongFile(string name) {
    var whole = Image(name);
    var tree = Tree();
    Assert.Multiple(() => {
      foreach (var part in new[] { 1, 3, 5, 7 }) {
        var length = whole.Length / 8 * part - 300;
        var target = Path.Combine(this._folder, part.ToString());

        Assert.Throws<InvalidDataException>(() => Extract(whole[..length], target), $"cut to {length}");

        foreach (var path in FilesIn(target))
          Assert.That(File.ReadAllBytes(Path.Combine(target, path)).AsSpan().SequenceEqual(tree[path]), $"{path}, cut to {length}");
      }
    });
  }

  [Test]
  public void ACutImage_StillGivesTheFilesItHolds() {
    var whole = Image("groups");
    var cut = whole[..(whole.Length - 8192)];
    var target = Path.Combine(this._folder, "out");

    var error = Assert.Throws<InvalidDataException>(() => Extract(cut, target));

    Assert.Multiple(() => {
      Assert.That(error!.Message, Does.Contain($"{cut.Length / 4096} of its {whole.Length / 4096} blocks"));
      AssertTree(target);
      Assert.That(this.Verdict(cut), Is.EqualTo(ArchiveTestResult.Corrupt));
    });
  }

  [Test]
  public void ASuperblockWithAWrongChecksum_IsReported() {
    var image = Image("v5");
    image[108] ^= 1; // the label

    Assert.That(Assert.Throws<InvalidDataException>(() => Extract(image, Path.Combine(this._folder, "out")))!.Message,
      Does.Contain("checksum of the superblock"));
  }

  [Test]
  public void AnInodeWithAWrongChecksum_CostsOnlyItsFile() {
    var image = Image("v5");
    image[InodeOffset(image, "short.txt") + 63] ^= 1; // one byte shorter or longer
    var target = Path.Combine(this._folder, "out");

    var error = Assert.Throws<InvalidDataException>(() => Extract(image, target));

    Assert.Multiple(() => {
      Assert.That(error!.Message, Does.Contain("'short.txt'").And.Contain("checksum"));
      AssertTree(target, except: "short.txt");
    });
  }

  [TestCase("v5")]
  [TestCase("bigfolders")]
  public void AFolderBlockWithAWrongChecksum_IsReported(string name) {
    var image = Image(name);
    image[image.AsSpan().IndexOf("a-rather-long-file-name-number-200"u8)] = (byte)'b';

    var error = Assert.Throws<InvalidDataException>(() => Extract(image, Path.Combine(this._folder, "out")));

    Assert.That(error!.Message, Does.Contain("checksum").And.Contain("'many'"));
  }

  [Test]
  public void AnExtentTreeWithAWrongChecksum_CostsOnlyItsFile() {
    var image = Image("v5");
    image[image.AsSpan().IndexOf("BMA3"u8) + 80] ^= 1;
    var target = Path.Combine(this._folder, "out");

    var error = Assert.Throws<InvalidDataException>(() => Extract(image, target));

    Assert.Multiple(() => {
      Assert.That(error!.Message, Does.Contain("'scattered.bin'").Or.Contain("'runs.bin'"));
      Assert.That(FilesIn(target), Has.Count.EqualTo(Tree().Count - 1));
    });
  }

  [Test]
  public void ALinkTargetWithAWrongChecksum_CostsOnlyTheLink() {
    var image = Image("v5");
    image[image.AsSpan().IndexOf(Encoding.ASCII.GetBytes(new string('v', 900))) + 5] = (byte)'w';
    var target = Path.Combine(this._folder, "out");

    var error = Assert.Throws<InvalidDataException>(() => Extract(image, target));

    Assert.Multiple(() => {
      Assert.That(error!.Message, Does.Contain("'link-1023'").And.Contain("checksum"));
      AssertTree(target, except: "link-1023");
    });
  }

  // The remaining kinds of damage are made in images of version 4, which have no checksums.

  [Test]
  public void AFolderInsideItself_IsReportedAndEnds() {
    var image = Image("v4");
    SetInode(image, "deep", (uint)InodeNumber(image, "folder"));
    var target = Path.Combine(this._folder, "out");

    var error = Assert.Throws<InvalidDataException>(() => Extract(image, target));

    Assert.Multiple(() => {
      Assert.That(error!.Message, Does.Contain("'folder/deep'"));
      AssertTree(target, except: "folder/deep/five.bin");
    });
  }

  [Test]
  public void ANameThatLeadsToTheInodeOfAnotherFile_IsReported() {
    var image = Image("v4");
    SetInode(image, "plain.txt", (uint)InodeNumber(image, "block.bin"));

    var error = Assert.Throws<InvalidDataException>(() => Extract(image, Path.Combine(this._folder, "out")));

    Assert.That(error!.Message, Does.Contain("2 names").And.Contain("1 link"));
  }

  [Test]
  public void ANameThatIsTwiceInAFolder_IsReported() {
    var image = Image("v4");
    image[image.AsSpan().IndexOf("a-rather-long-file-name-number-227.txt"u8) + 33] = (byte)'6';

    var error = Assert.Throws<InvalidDataException>(() => Extract(image, Path.Combine(this._folder, "out")));

    // First the index does not know the name, then it is there twice.
    Assert.That(error!.Message, Does.Contain("'many'").And.Contain("index").And.Contain("1 more"));
  }

  // The index of a folder has a hash of each name.
  [Test]
  public void AChangedName_IsReported([Values("v4", "v4types")] string name) {
    var image = Image(name);
    image[image.AsSpan().IndexOf("a-rather-long-file-name-number-227.txt"u8) + 2] = (byte)'g';
    var target = Path.Combine(this._folder, "out");

    var error = Assert.Throws<InvalidDataException>(() => Extract(image, target));

    Assert.Multiple(() => {
      Assert.That(error!.Message, Does.Contain("'many'").And.Contain("index"));
      Assert.That(FilesIn(target), Has.Count.EqualTo(Tree().Count), "the file is still worth having");
    });
  }

  [Test]
  public void AFileWithTheBlocksOfAnother_IsReported() {
    var image = Image("v4");
    // big.bin starts where block.bin is: the place on the disk is what lies above the 21 bits of the length.
    const ulong lengthBits = (1UL << 21) - 1;
    var from = BinaryPrimitives.ReadUInt64BigEndian(image.AsSpan(InodeOffset(image, "block.bin") + 100 + 8));
    var into = image.AsSpan(InodeOffset(image, "big.bin") + 100 + 8);
    BinaryPrimitives.WriteUInt64BigEndian(into, from & ~lengthBits | BinaryPrimitives.ReadUInt64BigEndian(into) & lengthBits);
    var target = Path.Combine(this._folder, "out");

    var error = Assert.Throws<InvalidDataException>(() => Extract(image, target));

    Assert.Multiple(() => {
      Assert.That(error!.Message, Does.Contain("belongs to both"));
      Assert.That(FilesIn(target), Has.No.Member("big.bin").And.No.Member("block.bin"));
    });
  }

  [Test]
  public void ABlockOutsideTheVolume_IsNamed() {
    var image = Image("v4");
    image[InodeOffset(image, "block.bin") + 100 + 8] = 0x7F; // high bits of the place on the disk
    var target = Path.Combine(this._folder, "out");

    var error = Assert.Throws<InvalidDataException>(() => Extract(image, target));

    Assert.Multiple(() => {
      Assert.That(error!.Message, Does.Contain("'block.bin'").And.Contain("block 0 "));
      AssertTree(target, except: "block.bin");
      Assert.That(this.Verdict(image), Is.EqualTo(ArchiveTestResult.Corrupt));
    });
  }

  [Test]
  public void ALostExtent_IsReported() {
    var image = Image("v4");
    image[InodeOffset(image, "block.bin") + 79] = 0; // number of extents

    // Without its extent the file would be 4,096 zeros; the blocks its inode counts say otherwise.
    var error = Assert.Throws<InvalidDataException>(() => Extract(image, Path.Combine(this._folder, "out")));

    Assert.That(error!.Message, Does.Contain("'block.bin'"));
  }

  [Test]
  public void ABlockSetAsideButNeverWritten_ReadsAsZeros() {
    var image = Image("v4");
    image[InodeOffset(image, "block.bin") + 100] |= 0x80;
    var target = Path.Combine(this._folder, "out");

    Extract(image, target);

    Assert.That(File.ReadAllBytes(Path.Combine(target, "block.bin")), Is.EqualTo(new byte[4096]));
  }

  // Only the flag is set here; mkfs.xfs cannot fill a realtime device from a folder.
  [Test]
  public void AFileOnARealtimeDevice_IsNotTestable() {
    var image = Image("v4");
    image[InodeOffset(image, "short.txt") + 91] |= 1;
    var target = Path.Combine(this._folder, "out");

    var error = Assert.Throws<NotSupportedException>(() => Extract(image, target));

    Assert.Multiple(() => {
      Assert.That(error!.Message, Does.Contain("'short.txt'").And.Contain("realtime"));
      AssertTree(target, except: "short.txt");
      Assert.That(this.Verdict(image), Is.EqualTo(ArchiveTestResult.NotTestable));
    });
  }

  [Test]
  public void AskingForAWholeFile_IsNoErrorWhenAnotherIsDamaged() {
    var image = Image("v5");
    image[InodeOffset(image, "short.txt") + 63] ^= 1;
    var target = Path.Combine(this._folder, "out");

    Extract(image, target, "block.bin");

    Assert.That(FilesIn(target), Is.EqualTo(new[] { "block.bin" }));
  }

  [TestCase(4, 7u)]    // block size
  [TestCase(104, 0x00070007u)] // inode size
  [TestCase(124, 0x3F000000u)] // bits of a block number
  public void AnImpossibleSuperblock_IsInvalidData(int field, uint value) {
    var image = Image("v4");
    BinaryPrimitives.WriteUInt32BigEndian(image.AsSpan(field), value);

    Assert.Throws<InvalidDataException>(() => _ = new XfsReader(new MemoryStream(image)));
  }

  [TestCaseSource(nameof(Images))]
  public void WipingUnusedSpace_LeavesEveryFileAlone(string name) {
    using var image = new MemoryStream();
    image.Write(Image(name));

    new XfsFormatDescriptor().WipeUnusedSpace(image);

    var target = Path.Combine(this._folder, "out");
    Extract(image.ToArray(), target);
    AssertTree(target);
  }

  // The pass knows the free-space trees of our own writer only. On another volume every file would
  // read back afterwards and xfs_repair would call the volume corrupt.
  [TestCaseSource(nameof(Images))]
  public void AVolumeOfAnotherTool_IsNotDefragmented(string name) {
    using var image = new MemoryStream();
    image.Write(Image(name));

    var error = Assert.Throws<NotSupportedException>(() => new XfsFormatDescriptor().Defragment(image));

    Assert.Multiple(() => {
      Assert.That(error!.Message, Does.Contain("this library wrote"));
      Assert.That(image.ToArray().AsSpan().SequenceEqual(Image(name)), "the image has changed");
    });
  }

  [Test]
  public void ADamagedFile_IsReportedByCxfs_AfterTheWholeOnes() {
    var image = Image("v5");
    image[InodeOffset(image, "short.txt") + 63] ^= 1;
    var target = Path.Combine(this._folder, "out");
    using var stream = new MemoryStream(image);

    var error = Assert.Throws<InvalidDataException>(() => new CxfsFormatDescriptor().Extract(stream, target, null, null));

    Assert.Multiple(() => {
      Assert.That(error!.Message, Does.Contain("'short.txt'"));
      AssertTree(target, except: "short.txt");
    });
  }

  [Test]
  public void ACutImage_IsReportedByCxfs() {
    var whole = Image("v4");
    using var stream = new MemoryStream(whole[..(whole.Length - 8192)]);
    var target = Path.Combine(this._folder, "out");

    Assert.Throws<InvalidDataException>(() => new CxfsFormatDescriptor().Extract(stream, target, null, null));

    AssertTree(target);
  }

  private static void AssertTree(string target, string? except = null) {
    var tree = Tree();
    if (except != null) tree.Remove(except);
    Assert.That(FilesIn(target), Is.EquivalentTo(tree.Keys));
    foreach (var (path, content) in tree)
      Assert.That(File.Exists(Path.Combine(target, path)) && File.ReadAllBytes(Path.Combine(target, path)).AsSpan().SequenceEqual(content), path);
  }

  /// <summary>The bytes of the <c>.bin</c> files that have no hole.</summary>
  private static byte[] Pattern(int length) => [.. Enumerable.Range(0, length).Select(i => (byte)(i * 29 + i / 256))];

  private static byte[] Runs(int count) {
    var runs = new byte[(count - 1) * 8192 + 4];
    for (var i = 0; i < count; ++i) Encoding.ASCII.GetBytes($"{i:D4}").CopyTo(runs, i * 8192);
    return runs;
  }

  private static Dictionary<string, byte[]> Tree() {
    var tree = new Dictionary<string, byte[]> {
      ["attr.txt"] = "attr data\n"u8.ToArray(),
      ["block.bin"] = Pattern(4096),
      ["big.bin"] = Pattern(300001),
      ["short.txt"] = [.. Enumerable.Repeat((byte)'s', 100)],
      ["zero.txt"] = [],
      ["folder/plain.txt"] = "plain\n"u8.ToArray(),
      ["folder/deep/five.bin"] = Pattern(5000),
      ["hard.bin"] = Pattern(5000),
      ["link"] = "folder/plain.txt"u8.ToArray(),
      ["link-60"] = [.. Enumerable.Repeat((byte)'t', 60)],
      ["link-200"] = [.. Enumerable.Repeat((byte)'u', 200)],
      ["link-1023"] = [.. Enumerable.Repeat((byte)'v', 1023)],
      ["hole-first.bin"] = [.. new byte[65536], .. "end"u8],
      ["hole-last.bin"] = [.. "start"u8, .. new byte[70000 - 5]],
      ["hole-only.bin"] = new byte[9000],
      ["runs.bin"] = Runs(100),
      ["scattered.bin"] = Runs(800),
    };
    for (var i = 0; i < 300; ++i)
      tree[$"many/a-rather-long-file-name-number-{i:D3}.txt"] = Encoding.ASCII.GetBytes($"{i}\n");
    return tree;
  }

  private static byte[] Image(string name) {
    using var resource = typeof(XfsReferenceImageTests).Assembly.GetManifestResourceStream($"XfsVectors.{name}.img.gz")
      ?? throw new InvalidOperationException($"The reference image {name} is missing.");
    using var unpacked = new GZipStream(resource, CompressionMode.Decompress);
    using var image = new MemoryStream();
    unpacked.CopyTo(image);
    return image.ToArray();
  }

  private static long InodeNumber(byte[] image, string name)
    => new XfsReader(new MemoryStream(image)).Entries.Single(e => e.Name == name).InodeNumber;

  private static int InodeOffset(byte[] image, string name) {
    var number = InodeNumber(image, name);
    int inodeSize = BinaryPrimitives.ReadUInt16BigEndian(image.AsSpan(104)), perBlockLog = image[123], groupLog = image[124] + perBlockLog;
    var group = number >> groupLog;
    var inGroup = number & (1L << groupLog) - 1;
    var blockSize = BinaryPrimitives.ReadInt32BigEndian(image.AsSpan(4));
    return (int)((group * BinaryPrimitives.ReadUInt32BigEndian(image.AsSpan(84)) + (inGroup >> perBlockLog)) * blockSize
      + (inGroup & (1L << perBlockLog) - 1) * inodeSize);
  }

  /// <summary>Lets a name that a folder keeps in its inode lead to another inode.</summary>
  private static void SetInode(byte[] image, string name, uint inode) {
    var bytes = Encoding.ASCII.GetBytes(name);
    Assert.That(image[202] & 2, Is.Zero, "with file types in its folders the volume has a byte ahead of the inode");
    for (var at = 3; at < image.Length - bytes.Length - 4; ++at)
      if (image[at - 3] == bytes.Length && image.AsSpan(at, bytes.Length).SequenceEqual(bytes)) {
        BinaryPrimitives.WriteUInt32BigEndian(image.AsSpan(at + bytes.Length), inode);
        return;
      }
    throw new InvalidOperationException($"No inode has the name {name}.");
  }

  private static void Extract(byte[] image, string target, params string[] files) {
    using var stream = new MemoryStream(image);
    new XfsFormatDescriptor().Extract(stream, target, null, files.Length == 0 ? null : files);
  }

  private static List<string> FilesIn(string folder)
    => !Directory.Exists(folder) ? []
      : [.. Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(folder, f).Replace('\\', '/'))];

  private ArchiveTestResult Verdict(byte[] image) {
    var path = Path.Combine(this._folder, "image.xfs");
    File.WriteAllBytes(path, image);
    return ArchiveOperations.TestDetailed(path, null);
  }
}
