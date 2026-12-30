using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using Compression.Core.Layout;
using Compression.Lib;
using Compression.Registry;
using FileSystem.Ext;
using FileSystem.GlusterFs;
using FileSystem.Lustre;

namespace Compression.Tests.Ext;

/// <summary>
/// Images <c>mke2fs</c> made, whole and damaged; see <c>ReferenceVectors/README.md</c> for the tree
/// they hold and for what <c>e2fsck</c> says about the damaged ones.
/// </summary>
[TestFixture]
public sealed class ExtReferenceImageTests {
  private const int Superblock = 1024;
  private const int FirstDescriptor = 2048;
  private static readonly string[] Images = ["ext2", "ext3", "ext4", "indexed", "inline", "clusters", "metagroups", "groupsums"];

  private string _folder = null!;

  [SetUp]
  public void SetUp() {
    this._folder = Path.Combine(Path.GetTempPath(), "cwb_ext_ref_" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(this._folder);
  }

  [TearDown]
  public void TearDown() => Directory.Delete(this._folder, recursive: true);

  [TestCaseSource(nameof(Images))]
  public void EveryFileOfAnImage_IsReadAsItWasWritten(string name) {
    var target = Path.Combine(this._folder, "out");
    Extract(Image(name), target);

    var tree = Tree(name);
    Assert.Multiple(() => {
      Assert.That(FilesIn(target), Is.EquivalentTo(tree.Keys));
      foreach (var (path, content) in tree)
        Assert.That(File.Exists(Path.Combine(target, path)) && File.ReadAllBytes(Path.Combine(target, path)).AsSpan().SequenceEqual(content), path);
      Assert.That(Directory.Exists(Path.Combine(target, "empty")), "the empty folder");
      Assert.That(this.Verdict(Image(name)), Is.EqualTo(ArchiveTestResult.Ok));
    });
  }

  [Test]
  public void ACutImage_FailsTheTest_AndNeverGivesAWrongFile([ValueSource(nameof(Images))] string name) {
    var whole = Image(name);
    var tree = Tree(name);
    Assert.Multiple(() => {
      for (var part = 1; part < 8; ++part) {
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
    var cut = Image("ext2")[..(600 * 1024)];
    var target = Path.Combine(this._folder, "out");

    var error = Assert.Throws<InvalidDataException>(() => Extract(cut, target));

    Assert.Multiple(() => {
      Assert.That(error!.Message, Does.Contain("600 of its 2048 blocks"));
      Assert.That(FilesIn(target).Count, Is.InRange(1, Tree("ext2").Count - 1));
      Assert.That(this.Verdict(cut), Is.EqualTo(ArchiveTestResult.Corrupt));
    });
  }

  [Test]
  public void AnInodeWithAWrongChecksum_CostsOnlyItsFile() {
    var image = Image("ext4");
    image[InodeOffset(image, "short.txt") + 4] ^= 1; // one byte shorter or longer
    var target = Path.Combine(this._folder, "out");

    var error = Assert.Throws<InvalidDataException>(() => Extract(image, target));

    Assert.Multiple(() => {
      Assert.That(error!.Message, Does.Contain("'short.txt'").And.Contain("checksum"));
      Assert.That(FilesIn(target), Is.EquivalentTo(Tree("ext4").Keys.Where(k => k != "short.txt")));
    });
  }

  [TestCase("ext4")]
  [TestCase("indexed")]
  public void AFolderBlockWithAWrongChecksum_IsReported(string name) {
    var image = Image(name);
    image[image.AsSpan().IndexOf("a-rather-long-file-name-number-200"u8)] = (byte)'b';

    var error = Assert.Throws<InvalidDataException>(() => Extract(image, Path.Combine(this._folder, "out")));

    Assert.That(error!.Message, Does.Contain("checksum").And.Contain("'many'"));
  }

  [Test]
  public void AFolderInsideItself_IsReportedAndEnds() {
    var image = Image("ext2");
    BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(NameOffset(image, "deep") - 8), InodeNumber(image, "folder"));
    var target = Path.Combine(this._folder, "out");

    var error = Assert.Throws<InvalidDataException>(() => Extract(image, target));

    Assert.Multiple(() => {
      Assert.That(error!.Message, Does.Contain("'folder/deep'"));
      Assert.That(FilesIn(target), Is.EquivalentTo(Tree("ext2").Keys.Where(k => k != "folder/deep/five.bin")));
    });
  }

  // ext2 has no checksums. Without this the file would come out with the contents of the other one.
  [Test]
  public void ANameThatLeadsToTheInodeOfAnotherFile_IsReported() {
    var image = Image("ext2");
    BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(NameOffset(image, "short.txt") - 8), InodeNumber(image, "block.bin"));

    var error = Assert.Throws<InvalidDataException>(() => Extract(image, Path.Combine(this._folder, "out")));

    Assert.That(error!.Message, Does.Contain("2 names").And.Contain("1 link"));
  }

  [Test]
  public void ANameThatIsTwiceInAFolder_IsReported() {
    var image = Image("ext2");
    image[NameOffset(image, "a-rather-long-file-name-number-227.txt") + 33] = (byte)'6';

    var error = Assert.Throws<InvalidDataException>(() => Extract(image, Path.Combine(this._folder, "out")));

    Assert.That(error!.Message, Does.Contain("'many/a-rather-long-file-name-number-226.txt'").And.Contain("twice"));
  }

  [Test]
  public void AFileWhoseTypeBecameSymlink_IsDamaged() {
    var image = Image("ext2");
    image[InodeOffset(image, "short.txt") + 4] = 8;
    image[InodeOffset(image, "short.txt") + 1] = 0xA1;

    var error = Assert.Throws<InvalidDataException>(() => Extract(image, Path.Combine(this._folder, "out")));

    Assert.That(error!.Message, Does.Contain("'short.txt'"));
  }

  [Test]
  public void ABlockOutsideTheVolume_IsNamed() {
    var image = Image("ext2");
    BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(InodeOffset(image, "block.bin") + 40 + 8), 0x00FFFFFF);
    var target = Path.Combine(this._folder, "out");

    var error = Assert.Throws<InvalidDataException>(() => Extract(image, target));

    Assert.Multiple(() => {
      Assert.That(error!.Message, Does.Contain("'block.bin'").And.Contain("block 2 "));
      Assert.That(FilesIn(target), Has.No.Member("block.bin"));
      Assert.That(this.Verdict(image), Is.EqualTo(ArchiveTestResult.Corrupt));
    });
  }

  [Test]
  public void AskingForAWholeFile_IsNoErrorWhenAnotherIsDamaged() {
    var image = Image("ext4");
    image[InodeOffset(image, "short.txt") + 4] ^= 1;
    var target = Path.Combine(this._folder, "out");

    Extract(image, target, "block.bin");

    Assert.That(FilesIn(target), Is.EqualTo(new[] { "block.bin" }));
  }

  // Only the flag is set here; the contents of an image Linux encrypted were not at hand.
  [Test]
  public void AnEncryptedFile_IsNotTestable() {
    var image = Image("ext2");
    image[InodeOffset(image, "short.txt") + 33] |= 0x08;
    var target = Path.Combine(this._folder, "out");

    var error = Assert.Throws<NotSupportedException>(() => Extract(image, target));

    Assert.Multiple(() => {
      Assert.That(error!.Message, Does.Contain("'short.txt' is encrypted"));
      Assert.That(FilesIn(target), Is.EquivalentTo(Tree("ext2").Keys.Where(k => k != "short.txt")));
      Assert.That(this.Verdict(image), Is.EqualTo(ArchiveTestResult.NotTestable));
    });
  }

  [Test]
  public void AFileOver4GiB_IsListedWithItsWholeSize() {
    var image = Image("ext2");
    BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(InodeOffset(image, "hole-only.bin") + 108), 1);

    using var reader = new ExtReader(new MemoryStream(image));

    Assert.That(reader.Entries.Single(e => e.Name == "hole-only.bin").Size, Is.EqualTo((1L << 32) + 9000));
  }

  [TestCase(24, 7u)]  // block size
  [TestCase(32, 0u)]  // blocks per group
  [TestCase(40, 0u)]  // inodes per group
  public void AnImpossibleSuperblock_IsInvalidData(int field, uint value) {
    var image = Image("ext2");
    BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(Superblock + field), value);

    Assert.Throws<InvalidDataException>(() => _ = new ExtReader(new MemoryStream(image)));
  }

  [Test]
  public void ADamagedImage_IsNotRebuilt() {
    using var source = new MemoryStream(Image("ext2")[..(600 * 1024)]);
    using var target = new MemoryStream();

    Assert.Throws<InvalidDataException>(() => new ExtFormatDescriptor().RebuildStreaming(source, target, new LayoutRebuildOptions()));

    Assert.That(target.Length, Is.Zero);
  }

  [Test]
  public void ACutImage_IsReportedByLustreAndGlusterFs() {
    var cut = Image("ext2")[..(600 * 1024)];
    Assert.Multiple(() => {
      foreach (var format in new IArchiveFormatOperations[] { new LustreFormatDescriptor(), new GlusterFsFormatDescriptor() }) {
        var name = format.GetType().Name;
        var target = Path.Combine(this._folder, name);
        using var image = new MemoryStream(cut);
        Assert.That(format.List(image, null).Any(e => e.Name.EndsWith("zero.txt", StringComparison.Ordinal)), name);
        image.Position = 0;
        Assert.Throws<InvalidDataException>(() => format.Extract(image, target, null, null), name);
        Assert.That(FilesIn(target).Any(f => f.EndsWith("zero.txt", StringComparison.Ordinal)), name);
      }
    });
  }

  /// <summary>The bytes of the <c>.bin</c> files that have no hole.</summary>
  private static byte[] Pattern(int length) => [.. Enumerable.Range(0, length).Select(i => (byte)(i * 29 + i / 256))];

  private static Dictionary<string, byte[]> Tree(string image) {
    var runs = new byte[99 * 8192 + 4];
    for (var i = 0; i < 100; ++i) Encoding.ASCII.GetBytes($"{i:D4}").CopyTo(runs, i * 8192);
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
      ["hole-first.bin"] = [.. new byte[65536], .. "end"u8],
      // mke2fs loses the hole at the end when the volume keeps contents in inodes.
      ["hole-last.bin"] = [.. "start"u8, .. new byte[(image == "inline" ? 1024 : 70000) - 5]],
      ["hole-only.bin"] = new byte[9000],
      ["runs.bin"] = runs,
    };
    for (var i = 0; i < 300; ++i)
      tree[$"many/a-rather-long-file-name-number-{i:D3}.txt"] = Encoding.ASCII.GetBytes($"{i}\n");
    return tree;
  }

  private static byte[] Image(string name) {
    using var resource = typeof(ExtReferenceImageTests).Assembly.GetManifestResourceStream($"ExtVectors.{name}.img.gz")
      ?? throw new InvalidOperationException($"The reference image {name} is missing.");
    using var unpacked = new GZipStream(resource, CompressionMode.Decompress);
    using var image = new MemoryStream();
    unpacked.CopyTo(image);
    return image.ToArray();
  }

  /// <summary>Finds a name in a folder block, behind the length that belongs to it.</summary>
  private static int NameOffset(byte[] image, string name) {
    var bytes = Encoding.ASCII.GetBytes(name);
    for (var at = 8; at < image.Length - bytes.Length; ++at)
      if (at % 4 == 0 && image[at - 2] == bytes.Length && image[at - 1] is 1 or 2 && image.AsSpan(at, bytes.Length).SequenceEqual(bytes))
        return at;
    throw new InvalidOperationException($"No folder has the name {name}.");
  }

  private static uint InodeNumber(byte[] image, string name)
    => BinaryPrimitives.ReadUInt32LittleEndian(image.AsSpan(NameOffset(image, name) - 8));

  /// <summary>Where the inode of <paramref name="name" /> lies in an image of one group and blocks of 1 KiB.</summary>
  private static int InodeOffset(byte[] image, string name)
    => BinaryPrimitives.ReadInt32LittleEndian(image.AsSpan(FirstDescriptor + 8)) * 1024
      + (int)(InodeNumber(image, name) - 1) * BinaryPrimitives.ReadUInt16LittleEndian(image.AsSpan(Superblock + 88));

  private static void Extract(byte[] image, string target, params string[] files) {
    using var stream = new MemoryStream(image);
    new ExtFormatDescriptor().Extract(stream, target, null, files.Length == 0 ? null : files);
  }

  private static List<string> FilesIn(string folder)
    => !Directory.Exists(folder) ? []
      : [.. Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(folder, f).Replace('\\', '/'))];

  private ArchiveTestResult Verdict(byte[] image) {
    var path = Path.Combine(this._folder, "image.ext4");
    File.WriteAllBytes(path, image);
    return ArchiveOperations.TestDetailed(path, null);
  }
}
