using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using Compression.Core.Checksums;
using Compression.Lib;
using Compression.Registry;
using FileSystem.Erofs;

namespace Compression.Tests.Erofs;

/// <summary>
/// Images <c>mkfs.erofs</c> made, whole and damaged; see <c>ReferenceVectors/README.md</c> for the
/// tree they hold and for what <c>fsck.erofs</c> says about the damaged ones.
/// </summary>
[TestFixture]
public sealed class ErofsReferenceImageTests {
  private const int Superblock = 1024;
  private static readonly string[] Readable = ["attributes", "small-blocks", "chunks", "chunk-indexes"];

  private string _folder = null!;

  [SetUp]
  public void SetUp() {
    this._folder = Path.Combine(Path.GetTempPath(), "cwb_erofs_ref_" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(this._folder);
  }

  [TearDown]
  public void TearDown() => Directory.Delete(this._folder, recursive: true);

  [TestCaseSource(nameof(Readable))]
  public void EveryFileOfAnImage_IsReadAsItWasWritten(string name) {
    var target = this.ExtractAll(Image(name));

    Assert.Multiple(() => {
      Assert.That(FilesIn(target), Is.EquivalentTo(Tree().Keys));
      foreach (var (path, content) in Tree())
        Assert.That(File.Exists(Path.Combine(target, path)) ? File.ReadAllBytes(Path.Combine(target, path)) : null, Is.EqualTo(content), path);
      Assert.That(this.Verdict(Image(name)), Is.EqualTo(ArchiveTestResult.Ok));
    });
  }

  [Test]
  public void BothNamesOfAHardLink_AreListed() {
    using var image = new MemoryStream(Image("attributes"));
    var names = new ErofsFormatDescriptor().List(image, null).Select(e => e.Name).ToList();

    Assert.That(names, Does.Contain("hard.bin").And.Contain("folder/deep/five.bin"));
  }

  [Test]
  public void CompressedFiles_AreNamedAndNotReplacedByEmptyOnes() {
    var target = Path.Combine(this._folder, "out");
    using var image = new MemoryStream(Image("lz4"));

    var error = Assert.Throws<NotSupportedException>(() => new ErofsFormatDescriptor().Extract(image, target, null, null));

    var written = FilesIn(target);
    Assert.Multiple(() => {
      Assert.That(error!.Message, Does.Contain("attr-big.bin").And.Contain("compressed"));
      Assert.That(written, Does.Contain("folder/plain.txt").And.Not.Contain("attr-big.bin"));
      Assert.That(written, Is.SubsetOf(Tree().Keys));
      Assert.That(this.Verdict(Image("lz4")), Is.EqualTo(ArchiveTestResult.NotTestable));
    });
  }

  [TestCase("folders-compressed")]
  [TestCase("metabox")]
  public void AFolderTreeThatCannotBeDecoded_IsNotReportedAsSound(string name)
    => Assert.That(this.Verdict(Image(name)), Is.EqualTo(ArchiveTestResult.NotTestable));

  [Test]
  public void AskingForAReadableFile_IsNoErrorWhenOthersAreCompressed() {
    var target = Path.Combine(this._folder, "out");
    using var image = new MemoryStream(Image("lz4"));

    new ErofsFormatDescriptor().Extract(image, target, null, ["folder/plain.txt"]);

    Assert.That(FilesIn(target), Is.EqualTo(new[] { "folder/plain.txt" }));
  }

  [Test]
  public void ACutImage_FailsTheTest_AndNeverGivesAWrongFile([ValueSource(nameof(Readable))] string name) {
    var whole = Image(name);
    var tree = Tree();
    Assert.Multiple(() => {
      for (var length = whole.Length - 1; length > 2048; length -= 4099) {
        var target = Path.Combine(this._folder, length.ToString());
        using var image = new MemoryStream(whole, 0, length);

        Assert.Throws<InvalidDataException>(() => new ErofsFormatDescriptor().Extract(image, target, null, null), $"cut to {length}");

        if (!Directory.Exists(target)) continue;
        foreach (var path in FilesIn(target))
          Assert.That(File.ReadAllBytes(Path.Combine(target, path)), Is.EqualTo(tree[path]), $"{path}, cut to {length}");
      }
    });
  }

  [Test]
  public void ACutImage_StillGivesTheFilesItHolds() {
    var whole = Image("chunks");
    var target = Path.Combine(this._folder, "out");
    using var image = new MemoryStream(whole, 0, whole.Length - 4096);

    var error = Assert.Throws<InvalidDataException>(() => new ErofsFormatDescriptor().Extract(image, target, null, null));

    Assert.Multiple(() => {
      Assert.That(error!.Message, Does.Contain("89 of its 90 blocks"));
      Assert.That(FilesIn(target).Count, Is.InRange(1, Tree().Count - 1));
      Assert.That(this.Verdict(whole[..^4096]), Is.EqualTo(ArchiveTestResult.Corrupt));
    });
  }

  [Test]
  public void AChangedByteUnderTheChecksum_FailsTheTest() {
    var image = Image("attributes");
    image[Superblock + 24] ^= 1; // the time the image was made

    Assert.That(this.Verdict(image), Is.EqualTo(ArchiveTestResult.Corrupt));
  }

  [Test]
  public void AnUnknownIncompatibleFeature_IsNotTestable() {
    var image = Image("attributes");
    image[Superblock + 81] |= 0x80;
    Seal(image);

    Assert.That(this.Verdict(image), Is.EqualTo(ArchiveTestResult.NotTestable));
  }

  // Each of these keeps the checksum right, so only the check for the damage itself can find it.
  [TestCase(0, 0x4000, TestName = "AFolderInode_WithoutAType_FailsTheTest")]
  [TestCase(1, 0, TestName = "AFolderInode_PastTheEnd_FailsTheTest")]
  [TestCase(2, 0, TestName = "AFolder_ThatIsItsOwnParent_FailsTheTest")]
  public void DamageInAFolder_FailsTheTest(int kind, int typeBits) {
    var image = Image("attributes");
    var dirent = FindDirent(image, "folder"u8);
    var nid = BinaryPrimitives.ReadUInt64LittleEndian(image.AsSpan(dirent));
    var rootNid = BinaryPrimitives.ReadUInt16LittleEndian(image.AsSpan(Superblock + 14));
    var meta = BinaryPrimitives.ReadInt32LittleEndian(image.AsSpan(Superblock + 40)) * 4096;
    switch (kind) {
      case 0: image[meta + (int)nid * 32 + 5] &= (byte)~(typeBits >> 8); break;
      case 1: BinaryPrimitives.WriteUInt64LittleEndian(image.AsSpan(dirent), 1ul << 40); break;
      case 2: BinaryPrimitives.WriteUInt64LittleEndian(image.AsSpan(dirent), rootNid); break;
    }
    Seal(image);

    var target = Path.Combine(this._folder, "out");
    using var stream = new MemoryStream(image);
    var error = Assert.Throws<InvalidDataException>(() => new ErofsFormatDescriptor().Extract(stream, target, null, null));

    Assert.Multiple(() => {
      Assert.That(error!.Message, Does.Contain("'folder'"));
      Assert.That(FilesIn(target), Does.Contain("attr.txt").And.Contain("hard.bin"));
      Assert.That(this.Verdict(image), Is.EqualTo(ArchiveTestResult.Corrupt));
    });
  }

  [Test]
  public void FolderEntriesOutOfOrder_FailTheTest_ButAreAllWritten() {
    var image = Image("attributes");
    var dirent = FindDirent(image, "attr.txt"u8);
    var nameAt = image.AsSpan().IndexOf("attr.txt"u8);
    image[nameAt] = (byte)'z';
    Assert.That(dirent, Is.LessThan(nameAt));
    Seal(image);

    var target = Path.Combine(this._folder, "out");
    using var stream = new MemoryStream(image);
    var error = Assert.Throws<InvalidDataException>(() => new ErofsFormatDescriptor().Extract(stream, target, null, null));

    Assert.Multiple(() => {
      Assert.That(error!.Message, Does.Contain("not in order"));
      Assert.That(FilesIn(target).Count, Is.EqualTo(Tree().Count));
    });
  }

  [Test]
  public void WrittenFolders_AreSortedByTheBytesOfTheirNames() {
    // mkfs.erofs writes these as "!c", "-x", ".", "..", "b", U+E000, U+1F600.
    var writer = new ErofsWriter();
    foreach (var name in new[] { "\U0001F600", "b", "\uE000", "-x", "!c" })
      writer.AddFile(name, [1]);

    var reader = new ErofsReader(writer.Build());

    Assert.That(reader.Damage, Is.Null);
    Assert.That(reader.Entries.Select(e => e.Path), Is.EqualTo(new[] { "!c", "-x", "b", "\uE000", "\U0001F600" }));
  }

  // 4,032 bytes are the most that fit into a block behind an inode of 64 bytes.
  [Test]
  public void ATailThatDoesNotFitBehindItsInode_IsWrittenIntoABlock([Values(4031, 4032, 4033, 4095, 8180)] int size, [Values] bool seekable) {
    var writer = new ErofsWriter();
    writer.AddFile("first.txt", [1]);
    writer.AddFile("tail.bin", Pattern(size));
    using var image = new MemoryStream();
    if (seekable)
      writer.WriteTo(image);
    else
      using (var packed = new GZipStream(image, CompressionLevel.Fastest, leaveOpen: true))
        writer.WriteTo(packed);

    image.Position = 0;
    using var plain = new MemoryStream();
    using (Stream source = seekable ? image : new GZipStream(image, CompressionMode.Decompress))
      source.CopyTo(plain);
    var reader = new ErofsReader(plain);

    Assert.That(reader.Damage, Is.Null);
    Assert.That(reader.ExtractFile(reader.Entries.Single(e => e.Path == "tail.bin")), Is.EqualTo(Pattern(size)));
  }

  [Test]
  public void EditingADamagedImage_IsRefusedAndLeavesItAlone() {
    var cut = Image("attributes")[..^4096];
    using var image = new MemoryStream();
    image.Write(cut);

    Assert.Throws<InvalidDataException>(() => new ErofsFormatDescriptor().Add(image, [ArchiveInputInfo.InMemory("new.txt", [1])]));

    Assert.That(image.ToArray(), Is.EqualTo(cut));
  }

  [Test]
  public void MovingAFile_KeepsTheChecksumRight() {
    using var image = new MemoryStream();
    image.Write(Image("attributes"));
    image.SetLength(image.Length + 4096);
    var reader = new ErofsReader(image);
    var entry = reader.Entries.Single(e => e.Path == "hard.bin");
    Assert.That(reader.TryGetDataExtent(entry, out var from, out var length), Is.True);
    var to = image.Length - 4096;

    var mover = new ErofsBlockMover();
    mover.Init(image);
    mover.MoveExtent(image, from, to, length, zeroSource: true);
    mover.UpdateAllocationAfterMove(image, entry.Path, from, to, length);

    var moved = new ErofsReader(image);
    Assert.Multiple(() => {
      Assert.That(moved.Damage, Is.Null);
      Assert.That(moved.ExtractFile(moved.Entries.Single(e => e.Path == "hard.bin")), Is.EqualTo(Pattern(5000)));
      Assert.That(moved.ExtractFile(moved.Entries.Single(e => e.Path == "folder/deep/five.bin")), Is.EqualTo(Pattern(5000)));
    });
  }

  [Test]
  public void AHardLinkedRun_IsMappedOnce() {
    using var image = new MemoryStream(Image("attributes"));
    var used = new ErofsFormatDescriptor().EnumerateExtents(image).Where(e => e.Kind == DefragBlockKind.Used).Select(e => e.Offset).ToList();

    Assert.That(used, Is.Not.Empty.And.Unique);
  }

  /// <summary>The bytes of the <c>.bin</c> files of the tree.</summary>
  private static byte[] Pattern(int length) => [.. Enumerable.Range(0, length).Select(i => (byte)(i * 29 + i / 256))];

  private static Dictionary<string, byte[]> Tree() {
    var tree = new Dictionary<string, byte[]> {
      ["attr.txt"] = "attr data\n"u8.ToArray(),
      ["attr-big.bin"] = Pattern(9000),
      ["block.bin"] = Pattern(4096),
      ["folder/plain.txt"] = "plain\n"u8.ToArray(),
      ["folder/deep/five.bin"] = Pattern(5000),
      ["hard.bin"] = Pattern(5000),
      ["hole.bin"] = [.. new byte[65536], .. "end"u8],
      ["link"] = "folder/plain.txt"u8.ToArray(),
      ["zero.txt"] = [],
    };
    for (var i = 0; i < 80; ++i)
      tree[$"many/a-rather-long-file-name-number-{i:D3}.txt"] = Encoding.ASCII.GetBytes($"{i}\n");
    return tree;
  }

  private static byte[] Image(string name) {
    using var resource = typeof(ErofsReferenceImageTests).Assembly.GetManifestResourceStream($"ErofsVectors.{name}.erofs.gz")
      ?? throw new InvalidOperationException($"The reference image {name} is missing.");
    using var unpacked = new GZipStream(resource, CompressionMode.Decompress);
    using var image = new MemoryStream();
    unpacked.CopyTo(image);
    return image.ToArray();
  }

  /// <summary>Puts the right checksum into a changed image of 4 KiB blocks.</summary>
  private static void Seal(byte[] image) {
    image.AsSpan(Superblock + 4, 4).Clear();
    BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(Superblock + 4), ~Crc32.Compute(image.AsSpan(Superblock, 4096 - Superblock), Crc32.Castagnoli));
  }

  /// <summary>Finds the directory entry whose name is <paramref name="name" /> in the root folder.</summary>
  private static int FindDirent(byte[] image, ReadOnlySpan<byte> name) {
    var rootNid = BinaryPrimitives.ReadUInt16LittleEndian(image.AsSpan(Superblock + 14));
    var start = BinaryPrimitives.ReadInt32LittleEndian(image.AsSpan(Superblock + 40)) * 4096 + rootNid * 32;
    for (var body = start + 32; body < start + 512; body += 4) {
      var headers = BinaryPrimitives.ReadUInt16LittleEndian(image.AsSpan(body + 8));
      if (headers is < 24 or > 1024 || headers % 12 != 0 || image[body + headers] != (byte)'.') continue;
      for (var at = body; at < body + headers; at += 12)
        if (image.AsSpan(body + BinaryPrimitives.ReadUInt16LittleEndian(image.AsSpan(at + 8))).StartsWith(name))
          return at;
    }
    throw new InvalidOperationException("The root folder does not have this name.");
  }

  private string ExtractAll(byte[] image) {
    var target = Path.Combine(this._folder, "out");
    using var stream = new MemoryStream(image);
    new ErofsFormatDescriptor().Extract(stream, target, null, null);
    return target;
  }

  private static List<string> FilesIn(string folder)
    => [.. Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(folder, f).Replace('\\', '/'))];

  private ArchiveTestResult Verdict(byte[] image) {
    var path = Path.Combine(this._folder, "image.erofs");
    File.WriteAllBytes(path, image);
    return ArchiveOperations.TestDetailed(path, null);
  }
}
