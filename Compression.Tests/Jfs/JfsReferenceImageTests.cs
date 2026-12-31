using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Compression.Lib;
using Compression.Registry;
using FileSystem.Jfs;

namespace Compression.Tests.Jfs;

/// <summary>
/// Volumes the Linux kernel wrote, whole and damaged, against what the kernel itself read from
/// them; see <c>ReferenceVectors/README.md</c>. Volumes of this library stand beside them where
/// an edit left what <c>jfs_fsck</c> rejects.
/// </summary>
[TestFixture]
public sealed class JfsReferenceImageTests {
  private const int Block = 4096;
  private const int BlockMap = 16 * Block;

  private string _folder = null!;

  [SetUp]
  public void SetUp() {
    this._folder = Path.Combine(Path.GetTempPath(), "cwb_jfs_ref_" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(this._folder);
  }

  [TearDown]
  public void TearDown() => Directory.Delete(this._folder, recursive: true);

  private string Target => Path.Combine(this._folder, "out");

  // ── whole volumes ──────────────────────────────────────────────────────

  [TestCase("tree")]
  [TestCase("os2")]
  [TestCase("bytes")]
  [TestCase("inodes")]
  public void EveryEntry_IsReadAsTheKernelReadsIt(string name) {
    Extract(Image(name), this.Target);

    Assert.Multiple(() => {
      AssertTree(this.Target, name);
      Assert.That(this.Verdict(Image(name)), Is.EqualTo(ArchiveTestResult.Ok));
    });
  }

  [Test]
  public void AnEntry_HasTheTimeOfItsLastChange() {
    var image = Image("tree");
    BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(Inode(image, "short.txt") + 72), 1_000_000_000); // changed
    BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(Inode(image, "short.txt") + 80), 500_000_000);   // made

    var entries = new JfsFormatDescriptor().List(new MemoryStream(image), null);

    Assert.That(entries.Single(e => e.Name == "short.txt").LastModified, Is.EqualTo(new DateTime(2001, 9, 9, 1, 46, 40, DateTimeKind.Utc)));
  }

  [Test]
  public void AVolumeThatWasNotUnmounted_IsNotTestable_ButRead() {
    var image = Image("dirty");

    var error = Assert.Throws<NotSupportedException>(() => Extract(image, this.Target));

    Assert.Multiple(() => {
      Assert.That(error!.Message, Does.Contain("log"));
      AssertTree(this.Target, "dirty");
      Assert.That(this.Verdict(image), Is.EqualTo(ArchiveTestResult.NotTestable));
    });
  }

  // ── damaged volumes ────────────────────────────────────────────────────

  [TestCase("tree")]
  [TestCase("os2")]
  [TestCase("inodes")]
  public void ACutImage_FailsTheTest_AndNeverGivesAWrongFile(string name) {
    var whole = Image(name);
    var tree = Tree(name);
    Assert.Multiple(() => {
      foreach (var length in new[] { 100_000, 400_000, 1_000_000, 2_000_000, 4_000_000, whole.Length - 1 }) {
        var target = Path.Combine(this._folder, length.ToString());

        Assert.Throws<InvalidDataException>(() => Extract(whole[..length], target), $"cut to {length}");

        foreach (var path in FilesIn(target))
          Assert.That(Describe(target, path, tree[path]), Is.EqualTo(tree[path]), $"{path}, cut to {length}");
      }
      AssertTree(Path.Combine(this._folder, (whole.Length - 1).ToString()), name);
      Assert.That(this.Verdict(whole[..^1]), Is.EqualTo(ArchiveTestResult.Corrupt));
    });
  }

  [Test]
  public void AnAddressThatLeadsToAFreeBlock_CostsOnlyItsFile() {
    var image = Image("tree");
    BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(FirstExtent(image, "short.txt") + 12), FreeBlock);

    var error = Assert.Throws<InvalidDataException>(() => Extract(image, this.Target));

    Assert.Multiple(() => {
      Assert.That(error!.Message, Does.Contain("'short.txt'").And.Contain("free"));
      AssertTree(this.Target, "tree", except: "short.txt");
    });
  }

  [Test]
  public void AnAddressThatLeadsToAnotherFile_CostsBoth() {
    var image = Image("tree");
    var other = BinaryPrimitives.ReadUInt32LittleEndian(image.AsSpan(FirstExtent(image, "far") + 12));
    BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(FirstExtent(image, "short.txt") + 12), other);

    var error = Assert.Throws<InvalidDataException>(() => Extract(image, this.Target));

    Assert.Multiple(() => {
      Assert.That(error!.Message, Does.Contain("shares blocks"));
      AssertTree(this.Target, "tree", "short.txt", "far");
    });
  }

  [Test]
  public void AFileThatLostAnExtent_IsDamaged() {
    var image = Image("tree");
    var root = Inode(image, "holes.bin") + 224;
    BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(root + 18), 3); // one extent instead of three

    var error = Assert.Throws<InvalidDataException>(() => Extract(image, this.Target));

    Assert.Multiple(() => {
      Assert.That(error!.Message, Does.Contain("'holes.bin'").And.Contain("blocks it counts"));
      AssertTree(this.Target, "tree", except: "holes.bin");
    });
  }

  [Test]
  public void ANameThatLeadsToAnotherInode_IsDamage() {
    var image = Image("tree");
    var entry = NameInRoot(image, "short.txt");
    BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(entry), InodeNumber(image, "empty.txt"));

    var error = Assert.Throws<InvalidDataException>(() => Extract(image, this.Target));

    Assert.Multiple(() => {
      Assert.That(error!.Message, Does.Contain("names"));
      Assert.That(FilesIn(this.Target), Has.None.EqualTo("short.txt"));
    });
  }

  [Test]
  public void AFolderPageThatIsLost_CostsOnlyItsNames() {
    var image = Image("tree");
    var root = Inode(image, "many") + 224;
    var page = (int)U32(image, root + image[root + 24] * 32 + 4);
    while ((image[page * Block + 16] & 2) == 0) // down to the first page with names
      page = (int)U32(image, page * Block + image[page * Block + image[page * Block + 21] * 32] * 32 + 4);
    image.AsSpan(page * Block, Block).Clear();

    var error = Assert.Throws<InvalidDataException>(() => Extract(image, this.Target));

    Assert.Multiple(() => {
      Assert.That(error!.Message, Does.Contain("'many'"));
      Assert.That(FilesIn(this.Target).Count(f => f.StartsWith("many/", StringComparison.Ordinal)), Is.InRange(100, 280));
      AssertTree(this.Target, "tree", [.. Tree("tree").Keys.Where(k => k.StartsWith("many/", StringComparison.Ordinal) && !File.Exists(Path.Combine(this.Target, k)))]);
    });
  }

  [Test, CancelAfter(60_000)]
  public void AFolderInsideItself_IsDamage_AndEnds() {
    var image = Image("tree");
    BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(NameInRoot(image, "empty.txt")), 2); // the root folder

    var error = Assert.Throws<InvalidDataException>(() => Extract(image, this.Target));

    Assert.Multiple(() => {
      Assert.That(error!.Message, Does.Contain("'empty.txt'"));
      AssertTree(this.Target, "tree", except: "empty.txt");
    });
  }

  // The driver would mount the volume with the other one, but it is no longer whole.
  [Test]
  public void ADamagedSuperblock_IsNamed_AndTheOtherOneIsUsed() {
    var image = Image("tree");
    image[0x8000 + 16] ^= 1; // the block size

    var error = Assert.Throws<InvalidDataException>(() => Extract(image, this.Target));

    Assert.Multiple(() => {
      Assert.That(error!.Message, Does.Contain("superblock"));
      AssertTree(this.Target, "tree");
    });
  }

  [Test]
  public void AskingForAWholeFile_IsNoErrorWhenAnotherIsDamaged() {
    var image = Image("tree");
    BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(FirstExtent(image, "short.txt") + 12), FreeBlock);

    Extract(image, this.Target, "folder/words.txt");

    Assert.That(FilesIn(this.Target), Is.EqualTo(new[] { "folder/words.txt" }));
  }

  // ── changing volumes of other tools ────────────────────────────────────

  [TestCase("tree")]
  [TestCase("os2")]
  [TestCase("bytes")]
  [TestCase("inodes")]
  public void WipingUnusedSpace_LeavesTheVolumeAlone(string name) {
    var before = Image(name);
    var remnant = "FORENSIC REMNANT"u8.ToArray();
    remnant.CopyTo(before.AsSpan(FreeBlock * Block));
    using var image = new MemoryStream();
    image.Write(before);

    var wiped = new JfsFormatDescriptor().WipeUnusedSpace(image);

    var after = image.ToArray();
    Extract(after, this.Target);
    Assert.Multiple(() => {
      Assert.That(wiped, Is.GreaterThan(0));
      AssertTree(this.Target, name);
      Assert.That(after.AsSpan().IndexOf(remnant), Is.EqualTo(-1), "the remnant is still there");
      Assert.That(after.AsSpan(0, 28 * Block).SequenceEqual(before.AsSpan(0, 28 * Block)), "the volume's own structures have changed");
    });
  }

  [TestCase("dirty")]
  [TestCase("tree")]
  public void AVolumeThatIsNotKnownWhole_IsNotWiped(string name) {
    var before = Image(name);
    if (name == "tree") BinaryPrimitives.WriteUInt32LittleEndian(before.AsSpan(FirstExtent(before, "short.txt") + 12), FreeBlock);

    this.AssertRefused(before, i => new JfsFormatDescriptor().WipeUnusedSpace(i), "unchanged");
  }

  [Test]
  public void AVolumeOfAnotherTool_IsNotChangedInPlace() {
    var before = Image("inodes");
    var descriptor = new JfsFormatDescriptor();

    Assert.Multiple(() => {
      this.AssertRefused(before, descriptor.Defragment, "this library wrote");
      this.AssertRefused(before, i => descriptor.Add(i, [ArchiveInputInfo.InMemory("new.txt", "new"u8.ToArray())]), "this library wrote");
      this.AssertRefused(before, i => descriptor.Remove(i, ["late.txt"]), "this library wrote");
      this.AssertRefused(before, i => new JfsBlockMover().MoveExtent(i, 100 * Block, FreeBlock * Block, Block), "this library wrote");
    });
  }

  // The writer knows neither links nor attributes, so a rebuilt volume would be a poorer one.
  [Test]
  public void ShrinkingAVolumeOfAnotherTool_PassesItOnAsItIs() {
    var before = Image("tree");
    using var output = new MemoryStream();

    ((IArchiveShrinkable)new JfsFormatDescriptor()).Shrink(new MemoryStream(before), output);

    Assert.That(output.ToArray().AsSpan().SequenceEqual(before));
  }

  // ── volumes of this library after an edit ──────────────────────────────

  private static MemoryStream OwnVolume(params (string Name, byte[] Data)[] files) {
    var image = new MemoryStream();
    new JfsFormatDescriptor().Create(image, [.. files.Select(f => ArchiveInputInfo.InMemory(f.Name, f.Data))], new());
    return image;
  }

  private static long FreeBlocks(MemoryStream image) => BinaryPrimitives.ReadInt64LittleEndian(image.GetBuffer().AsSpan(BlockMap + 8));

  [Test]
  public void AnEmptyFileThatIsAdded_HasNoBlocks() {
    using var image = OwnVolume(("a", [1]));
    var free = FreeBlocks(image);

    new JfsFormatDescriptor().Add(image, [ArchiveInputInfo.InMemory("empty", [])]);

    Assert.Multiple(() => {
      Assert.That(FreeBlocks(image), Is.EqualTo(free));
      Assert.That(BinaryPrimitives.ReadInt64LittleEndian(image.GetBuffer().AsSpan(Inode(image.ToArray(), "empty") + 32)), Is.Zero);
    });
  }

  [Test]
  public void RemovingAFolder_LowersTheLinkCountOfItsParent() {
    using var image = OwnVolume(("a/x", [1]), ("b/y", [2]));
    var root = Inode(image.ToArray(), "a") / 512 * 512 - (int)(InodeNumber(image.ToArray(), "a") - 2) * 512;
    Assert.That(BinaryPrimitives.ReadUInt32LittleEndian(image.GetBuffer().AsSpan(root + 40)), Is.EqualTo(4));

    new JfsFormatDescriptor().Remove(image, ["a"]);

    Assert.That(BinaryPrimitives.ReadUInt32LittleEndian(image.GetBuffer().AsSpan(root + 40)), Is.EqualTo(3));
  }

  // Blocks a file fills only in part used to stay marked where the file had been.
  [Test]
  public void Defragmenting_LosesNoFreeBlocks() {
    using var image = OwnVolume([.. Enumerable.Range(1, 12).Select(i => ($"f{i}", Enumerable.Repeat((byte)i, i * 997).ToArray()))]);
    var descriptor = new JfsFormatDescriptor();
    descriptor.Remove(image, ["f3", "f7"]);
    var free = FreeBlocks(image);

    descriptor.Defragment(image);

    Assert.Multiple(() => {
      Assert.That(FreeBlocks(image), Is.EqualTo(free));
      Assert.That(this.Verdict(image.ToArray()), Is.EqualTo(ArchiveTestResult.Ok));
    });
  }

  // Two runs name one block while one of them is held outside the volume.
  [TestCase("second", "first")]
  [TestCase("first", "second")]
  public void SwappingTwoFiles_RepointsEachOne(string held, string moved) {
    using var image = OwnVolume(("first", [1]), ("second", [2]));
    long Place(string name) {
      using var reader = new JfsReader(new MemoryStream(image.ToArray()));
      return reader.EnumerateDataExtents(reader.Entries.Single(e => e.Name == name)).Single().Offset;
    }
    var mover = new JfsBlockMover();
    mover.Init(image);
    var (from, to) = (Place(held), Place(moved));
    var parked = image.ToArray().AsSpan((int)from, Block).ToArray();

    mover.MoveExtent(image, to, from, Block);
    mover.UpdateAllocationAfterMove(image, moved, to, from, Block);
    image.Position = to;
    image.Write(parked);
    mover.UpdateAllocationAfterMove(image, held, from, to, Block);

    Assert.Multiple(() => {
      Assert.That((Place(held), Place(moved)), Is.EqualTo((to, from)));
      using var reader = new JfsReader(new MemoryStream(image.ToArray()));
      Assert.That(reader.Entries.Select(reader.Extract), Is.EqualTo(new[] { new byte[] { 1 }, [2] }));
    });
  }

  // With more than about 30 MiB of files, the structures of a volume lie elsewhere than the in-place editor looks.
  [Test]
  public void ALargerVolume_CanBeEdited() {
    var large = new byte[36 << 20];
    new Random(5).NextBytes(large);
    using var image = OwnVolume(("small", [1, 2, 3]), ("large", large));
    var descriptor = new JfsFormatDescriptor();

    descriptor.Remove(image, ["small"]);
    descriptor.Add(image, [ArchiveInputInfo.InMemory("new", [4, 5])]);

    Extract(image.ToArray(), this.Target);
    Assert.Multiple(() => {
      Assert.That(FilesIn(this.Target), Is.EquivalentTo(new[] { "large", "new" }));
      Assert.That(File.ReadAllBytes(Path.Combine(this.Target, "large")).AsSpan().SequenceEqual(large));
      Assert.That(this.Verdict(image.ToArray()), Is.EqualTo(ArchiveTestResult.Ok));
    });
  }

  // ── helpers ────────────────────────────────────────────────────────────

  /// <summary>One of the last blocks before the log, which no reference volume has in use.</summary>
  private const int FreeBlock = 5800;

  private void AssertRefused(byte[] before, Action<Stream> change, string reason) {
    using var image = new MemoryStream();
    image.Write(before);

    var error = Assert.Throws<NotSupportedException>(() => change(image));

    Assert.That(error?.Message, Does.Contain(reason));
    Assert.That(image.ToArray().AsSpan().SequenceEqual(before), "the image has changed");
  }

  private static uint U32(byte[] image, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(image.AsSpan(offset));

  /// <summary>Where the first inode group lists the pieces of its table.</summary>
  private static int Group(byte[] image) => (int)(U32(image, 11 * Block + 16 * 512 + 224 + 32 + 12) + 1) * Block;

  private static int InodeOffset(byte[] image, uint number)
    => (int)U32(image, Group(image) + 3072 + (int)(number / 32) * 8 + 4) * Block + (int)(number % 32) * 512;

  /// <summary>Where the inode of an entry of the root folder lies.</summary>
  private static int Inode(byte[] image, string name) => InodeOffset(image, InodeNumber(image, name));

  private static uint InodeNumber(byte[] image, string name) => U32(image, NameInRoot(image, name));

  private static int FirstExtent(byte[] image, string name) => Inode(image, name) + 224 + 32;

  /// <summary>Where the root folder has the entry of a name of at most 11 characters: its inode number, then the name.</summary>
  private static int NameInRoot(byte[] image, string name) {
    var root = InodeOffset(image, 2) + 224;
    var wanted = Encoding.Unicode.GetBytes(name);
    int Find(int node, int table, int count) {
      for (var i = 0; i < count; ++i) {
        var slot = node + image[table + i] * 32;
        if (image[slot + 5] == name.Length && image.AsSpan(slot + 6, wanted.Length).SequenceEqual(wanted)) return slot;
      }
      return -1;
    }
    if ((image[root + 16] & 2) != 0) return Find(root, root + 24, image[root + 17]);
    for (var i = 0; i < image[root + 17]; ++i) {
      var page = (int)U32(image, root + image[root + 24 + i] * 32 + 4) * Block;
      if (Find(page, page + image[page + 21] * 32, image[page + 17]) is >= 0 and var found) return found;
    }
    throw new InvalidOperationException($"The root folder has no '{name}'.");
  }

  /// <summary>Path and content of every entry: a hash and a length, the target of a link, or that it is a folder.</summary>
  private static Dictionary<string, string> Tree(string manifest) {
    using var resource = typeof(JfsReferenceImageTests).Assembly.GetManifestResourceStream($"JfsVectors.{manifest}.manifest")
      ?? throw new InvalidOperationException($"The manifest {manifest} is missing.");
    using var text = new StreamReader(resource);
    return text.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries)
      .Select(line => line.TrimEnd('\r').Split(' ', 3))
      .ToDictionary(p => p[2], p => $"{p[0]} {p[1]}");
  }

  /// <summary>Links are extracted as files that hold the target, so what is wanted decides how one is described.</summary>
  private static string Describe(string target, string path, string wanted) {
    var bytes = File.ReadAllBytes(Path.Combine(target, path));
    return wanted.StartsWith("link ", StringComparison.Ordinal)
      ? "link " + Encoding.UTF8.GetString(bytes)
      : $"{Convert.ToHexStringLower(SHA256.HashData(bytes))} {bytes.Length}";
  }

  private static void AssertTree(string target, string manifest, params string[] except) {
    var tree = Tree(manifest);
    foreach (var path in except) Assert.That(tree.Remove(path), path);
    var folders = Directory.EnumerateDirectories(target, "*", SearchOption.AllDirectories)
      .Select(f => Path.GetRelativePath(target, f).Replace('\\', '/'));
    Assert.That(folders, Is.EquivalentTo(tree.Where(e => e.Value == "dir 0").Select(e => e.Key)));
    var files = tree.Where(e => e.Value != "dir 0").ToList();
    Assert.That(FilesIn(target), Is.EquivalentTo(files.Select(e => e.Key)));
    foreach (var (path, wanted) in files)
      if (File.Exists(Path.Combine(target, path)))
        Assert.That(Describe(target, path, wanted), Is.EqualTo(wanted), path);
  }

  private static List<string> FilesIn(string folder)
    => !Directory.Exists(folder) ? []
      : [.. Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(folder, f).Replace('\\', '/'))];

  private static byte[] Image(string name) {
    using var resource = typeof(JfsReferenceImageTests).Assembly.GetManifestResourceStream($"JfsVectors.{name}.img.gz")
      ?? throw new InvalidOperationException($"The reference image {name} is missing.");
    using var unpacked = new GZipStream(resource, CompressionMode.Decompress);
    var image = new byte[24 << 20];
    unpacked.ReadExactly(image);
    return image;
  }

  private static void Extract(byte[] image, string target, params string[] files) {
    using var stream = new MemoryStream(image);
    new JfsFormatDescriptor().Extract(stream, target, null, files.Length == 0 ? null : files);
  }

  private ArchiveTestResult Verdict(byte[] image) {
    var path = Path.Combine(this._folder, "image.jfs");
    File.WriteAllBytes(path, image);
    return ArchiveOperations.TestDetailed(path, null);
  }
}
