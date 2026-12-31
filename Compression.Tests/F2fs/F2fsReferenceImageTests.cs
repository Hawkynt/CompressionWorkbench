using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Compression.Lib;
using Compression.Registry;
using FileSystem.F2fs;

namespace Compression.Tests.F2fs;

/// <summary>
/// Volumes the Linux kernel wrote, whole and damaged, against what the kernel itself read from
/// them; see <c>ReferenceVectors/README.md</c>.
/// </summary>
[TestFixture]
public sealed class F2fsReferenceImageTests {
  private const int Block = 4096;
  private const int FirstCheckpoint = 512 * Block;
  private const int SecondCheckpoint = 1024 * Block;

  private string _folder = null!;

  [SetUp]
  public void SetUp() {
    this._folder = Path.Combine(Path.GetTempPath(), "cwb_f2fs_ref_" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(this._folder);
  }

  [TearDown]
  public void TearDown() => Directory.Delete(this._folder, recursive: true);

  private string Target => Path.Combine(this._folder, "out");

  [TestCase("tree")]
  [TestCase("attributes")]
  [TestCase("compressed")]
  public void EveryEntry_IsReadAsTheKernelReadsIt(string name) {
    Extract(Image(name), this.Target);

    Assert.Multiple(() => {
      AssertTree(this.Target, name);
      Assert.That(this.Verdict(Image(name)), Is.EqualTo(ArchiveTestResult.Ok));
    });
  }

  [Test]
  public void AnEntry_HasTheTimeOfItsLastChange() {
    using var image = new MemoryStream(Image("tree"));

    var entries = new F2fsFormatDescriptor().List(image, null);

    // The guest that wrote the volume had the right time.
    Assert.That(entries.Select(e => e.LastModified?.Year), Is.Not.Empty.And.All.InRange(2026, 2027));
  }

  [TestCase("tree")]
  [TestCase("attributes")]
  [TestCase("compressed")]
  public void ACutImage_FailsTheTest_AndNeverGivesAWrongFile(string name) {
    var whole = Image(name);
    var tree = Tree(name);
    Assert.Multiple(() => {
      // The tables end at 16 MiB, nodes and files follow in several places.
      foreach (var length in new[] { 100_000, 10_000_000, 22_000_000, 30_000_000, 39_700_000, whole.Length - 1 }) {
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
  public void AChangedByteInAPackedFile_CostsOnlyThatFile() {
    var image = Image("compressed");
    image[Places(image, "zstd/words.txt").First(p => p.IsData).Offset + 1000] ^= 1;

    var error = Assert.Throws<InvalidDataException>(() => Extract(image, this.Target));

    Assert.Multiple(() => {
      Assert.That(error!.Message, Does.Contain("'zstd/words.txt'").And.Contain("checksum"));
      AssertTree(this.Target, "compressed", except: "zstd/words.txt");
      Assert.That(this.Verdict(image), Is.EqualTo(ArchiveTestResult.Corrupt));
    });
  }

  [Test]
  public void AnInodeWithAWrongChecksum_CostsOnlyItsFile() {
    var image = Image("attributes");
    image[Places(image, "short.txt")[0].Offset + 4] ^= 1; // the owner

    var error = Assert.Throws<InvalidDataException>(() => Extract(image, this.Target));

    Assert.Multiple(() => {
      Assert.That(error!.Message, Does.Contain("checksum"));
      AssertTree(this.Target, "attributes", except: "short.txt");
    });
  }

  // The volume has no checksums, but its segments know which file each block belongs to.
  [Test]
  public void AnAddressThatLeadsToAnotherFile_IsDamage() {
    var image = Image("tree");
    var other = Places(image, "folder/words.txt").First(p => p.IsData).Offset / Block;
    BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(Places(image, "punched.bin")[0].Offset + 360), (uint)other);

    var error = Assert.Throws<InvalidDataException>(() => Extract(image, this.Target));

    Assert.Multiple(() => {
      Assert.That(error!.Message, Does.Contain("'punched.bin'"));
      AssertTree(this.Target, "tree", except: "punched.bin");
    });
  }

  [Test]
  public void AskingForAWholeFile_IsNoErrorWhenAnotherIsDamaged() {
    var image = Image("compressed");
    image[Places(image, "zstd/words.txt").First(p => p.IsData).Offset + 1000] ^= 1;

    Extract(image, this.Target, "lz4/words.txt");

    Assert.That(FilesIn(this.Target), Is.EqualTo(new[] { "lz4/words.txt" }));
  }

  [Test]
  public void ANameThatDoesNotMatchItsHash_IsDamage() {
    var image = Image("tree");
    image[NameInRoot(image, "punched.bin").NameOffset] ^= 1;

    Assert.That(Assert.Throws<InvalidDataException>(() => Extract(image, this.Target))!.Message, Does.Contain("hash"));
  }

  [Test]
  public void AFileWhoseNameIsLost_IsMissed() {
    var image = Image("tree");
    var (_, _, slot, bitmap) = NameInRoot(image, "empty");
    image[bitmap + slot / 8] &= (byte)~(1 << slot % 8);

    var error = Assert.Throws<InvalidDataException>(() => Extract(image, this.Target));

    Assert.Multiple(() => {
      Assert.That(error!.Message, Does.Contain("files and folders"));
      AssertTree(this.Target, "tree", except: "empty");
    });
  }

  [Test, CancelAfter(60_000)]
  public void AFolderInsideItself_IsDamage_AndEnds() {
    var image = Image("tree");
    var entry = NameInRoot(image, "empty").EntryOffset;
    BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(entry + 4), 3); // the root folder

    var error = Assert.Throws<InvalidDataException>(() => Extract(image, this.Target));

    Assert.Multiple(() => {
      Assert.That(error!.Message, Does.Contain("'empty'"));
      AssertTree(this.Target, "tree");
    });
  }

  [Test]
  public void OneLostSuperblock_CostsNothing() {
    var image = Image("attributes");
    image[1024 + 200] ^= 1; // the label; this volume has a checksum over it

    Extract(image, this.Target);

    AssertTree(this.Target, "attributes");
  }

  [Test]
  public void AnIncompleteCheckpoint_IsMentioned_AndTheOneBeforeItIsRead() {
    var image = Image("tree");
    image[Newest(image) + 20] ^= 1;

    var error = Assert.Throws<NotSupportedException>(() => Extract(image, this.Target));

    Assert.Multiple(() => {
      Assert.That(error!.Message, Does.Contain("checkpoint"));
      Assert.That(this.Verdict(image), Is.EqualTo(ArchiveTestResult.NotTestable));
    });
  }

  [Test]
  public void WithoutACheckpoint_ThereIsNoVolume() {
    var image = Image("tree");
    image[FirstCheckpoint + 20] ^= 1;
    image[SecondCheckpoint + 20] ^= 1;

    Assert.Throws<InvalidDataException>(() => Extract(image, this.Target));
  }

  [Test]
  public void FilesSyncedAfterTheCheckpoint_AreMentioned() {
    var image = Image("synced");

    var error = Assert.Throws<NotSupportedException>(() => Extract(image, this.Target));

    Assert.Multiple(() => {
      Assert.That(error!.Message, Does.Contain("synced"));
      Assert.That(File.ReadAllText(Path.Combine(this.Target, "old.txt")), Is.EqualTo("old\n"));
      Assert.That(this.Verdict(image), Is.EqualTo(ArchiveTestResult.NotTestable));
    });
  }

  [TestCase("tree")]
  [TestCase("attributes")]
  [TestCase("compressed")]
  public void WipingUnusedSpace_LeavesTheVolumeAlone(string name) {
    var before = Image(name);
    var remnant = "FORENSIC REMNANT"u8.ToArray();
    remnant.CopyTo(before.AsSpan(before.Length - 5 * Block)); // nothing lies in the last segment
    using var image = new MemoryStream();
    image.Write(before);

    var wiped = new F2fsFormatDescriptor().WipeUnusedSpace(image);

    var after = image.ToArray();
    Extract(after, this.Target);
    Assert.Multiple(() => {
      Assert.That(wiped, Is.GreaterThan(0));
      AssertTree(this.Target, name);
      Assert.That(after.AsSpan().IndexOf(remnant), Is.EqualTo(-1), "the remnant is still there");
      Assert.That(after.AsSpan(0, 4096 * Block).SequenceEqual(before.AsSpan(0, 4096 * Block)), "the tables have changed");
    });
  }

  // The kernel would hand such a block out again, so the volume is damaged; the file is not.
  [Test]
  public void ABlockThatCountsAsFree_IsDamage_ButItsFileIsWritten() {
    var image = Image("synced");
    long block;
    using (var reader = new F2fsReader(new MemoryStream(image))) {
      block = reader.RootBlocks().First() - reader.MainAreaStart / Block;
      Assert.That(reader.Entries, Is.Not.Empty);
    }
    foreach (var pack in new[] { FirstCheckpoint, SecondCheckpoint })
      ClearInJournal(image, pack, (uint)(block / 512), (int)(block % 512));

    var error = Assert.Throws<InvalidDataException>(() => Extract(image, this.Target));

    Assert.Multiple(() => {
      Assert.That(error!.Message, Does.Contain("counts as free"));
      Assert.That(FilesIn(this.Target), Does.Contain("old.txt"));
    });
  }

  /// <summary>Clears the bit of a block in the segment journal of a checkpoint with compact summaries.</summary>
  private static void ClearInJournal(byte[] image, int pack, uint segment, int bit) {
    var journal = pack + Block + 507;
    for (var i = 0; i < BinaryPrimitives.ReadUInt16LittleEndian(image.AsSpan(journal)); ++i) {
      var entry = image.AsSpan(journal + 2 + i * 78, 78);
      if (BinaryPrimitives.ReadUInt32LittleEndian(entry) != segment || (entry[6 + bit / 8] & 0x80 >> bit % 8) == 0) continue;
      entry[6 + bit / 8] &= (byte)~(0x80 >> bit % 8);
      BinaryPrimitives.WriteUInt16LittleEndian(entry[4..], (ushort)(BinaryPrimitives.ReadUInt16LittleEndian(entry[4..]) - 1));
    }
  }

  [TestCase("synced")]
  [TestCase("damaged")]
  public void AVolumeThatIsNotKnownWhole_IsNotWiped(string name) {
    var before = Image(name == "damaged" ? "tree" : name);
    if (name == "damaged") before[Places(before, "punched.bin")[0].Offset + 360] ^= 1;

    this.AssertRefused(before, i => new F2fsFormatDescriptor().WipeUnusedSpace(i), "unused");
  }

  [Test]
  public void AVolumeOfAnotherTool_IsNotChangedInPlace() {
    var before = Image("tree");
    var descriptor = new F2fsFormatDescriptor();

    Assert.Multiple(() => {
      this.AssertRefused(before, descriptor.Defragment, "this library wrote");
      this.AssertRefused(before, i => descriptor.Add(i, [ArchiveInputInfo.InMemory("new.txt", "new"u8.ToArray())]), "this library wrote");
      this.AssertRefused(before, i => descriptor.Remove(i, ["short.txt"]), "this library wrote");
    });
  }

  // The writer knows neither links nor attributes, so a rebuilt volume would be a poorer one.
  [Test]
  public void ShrinkingAVolumeOfAnotherTool_PassesItOnAsItIs() {
    var before = Image("tree");
    using var output = new MemoryStream();

    ((IArchiveShrinkable)new F2fsFormatDescriptor()).Shrink(new MemoryStream(before), output);

    Assert.That(output.ToArray().AsSpan().SequenceEqual(before));
  }

  private void AssertRefused(byte[] before, Action<Stream> change, string reason) {
    using var image = new MemoryStream();
    image.Write(before);

    var error = Assert.Throws<NotSupportedException>(() => change(image));

    Assert.That(error?.Message, Does.Contain(reason));
    Assert.That(image.ToArray().AsSpan().SequenceEqual(before), "the image has changed");
  }

  /// <summary>The checkpoint with the higher version.</summary>
  private static int Newest(byte[] image)
    => BinaryPrimitives.ReadUInt64LittleEndian(image.AsSpan(FirstCheckpoint)) > BinaryPrimitives.ReadUInt64LittleEndian(image.AsSpan(SecondCheckpoint))
      ? FirstCheckpoint : SecondCheckpoint;

  /// <summary>Where the blocks of a file lie, its inode first.</summary>
  private static List<(int Offset, bool IsData)> Places(byte[] image, string name) {
    using var reader = new F2fsReader(new MemoryStream(image));
    return [.. reader.EnumerateBlocks(reader.Entries.Single(e => e.Name == name)).Select(b => ((int)b.Block * Block, b.IsData))];
  }

  /// <summary>Where the root folder of <c>tree</c> keeps a name; its entries stand in a block.</summary>
  private static (int EntryOffset, int NameOffset, int Slot, int Bitmap) NameInRoot(byte[] image, string name) {
    using var reader = new F2fsReader(new MemoryStream(image));
    const int entries = 27 + 3, names = entries + 214 * 11;
    foreach (var block in reader.RootBlocks().Skip(1).Select(b => (int)b * Block))
      if (image.AsSpan(block + names, 214 * 8).IndexOf(Encoding.UTF8.GetBytes(name)) is >= 0 and var at && at % 8 == 0)
        return (block + entries + at / 8 * 11, block + names + at, at / 8, block);
    throw new InvalidOperationException($"The root folder has no '{name}'.");
  }

  /// <summary>Path and content of every entry: a hash and a length, the target of a link, or that it is a folder.</summary>
  private static Dictionary<string, string> Tree(string manifest) {
    using var resource = typeof(F2fsReferenceImageTests).Assembly.GetManifestResourceStream($"F2fsVectors.{manifest}.manifest")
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
    using var resource = typeof(F2fsReferenceImageTests).Assembly.GetManifestResourceStream($"F2fsVectors.{name}.img.gz")
      ?? throw new InvalidOperationException($"The reference image {name} is missing.");
    using var unpacked = new GZipStream(resource, CompressionMode.Decompress);
    var image = new byte[64 << 20];
    unpacked.ReadExactly(image);
    return image;
  }

  private static void Extract(byte[] image, string target, params string[] files) {
    using var stream = new MemoryStream(image);
    new F2fsFormatDescriptor().Extract(stream, target, null, files.Length == 0 ? null : files);
  }

  private ArchiveTestResult Verdict(byte[] image) {
    var path = Path.Combine(this._folder, "image.f2fs");
    File.WriteAllBytes(path, image);
    return ArchiveOperations.TestDetailed(path, null);
  }
}
