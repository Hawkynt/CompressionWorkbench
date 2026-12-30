using System.IO.Compression;
using System.Security.Cryptography;
using Compression.Lib;
using Compression.Registry;
using FileSystem.Btrfs;

namespace Compression.Tests.Btrfs;

/// <summary>
/// Volumes the Linux kernel wrote, whole and damaged, against what the kernel itself read from
/// them; see <c>ReferenceVectors/README.md</c>.
/// </summary>
[TestFixture]
public sealed class BtrfsReferenceImageTests {
  private string _folder = null!;

  [SetUp]
  public void SetUp() {
    this._folder = Path.Combine(Path.GetTempPath(), "cwb_btrfs_ref_" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(this._folder);
  }

  [TearDown]
  public void TearDown() => Directory.Delete(this._folder, recursive: true);

  // snapshots: subvolumes inside each other, snapshots of them (which show an inner subvolume as an
  // empty folder), a moved and a deleted subvolume, shared, rewritten, punched and preallocated extents.
  [TestCase("snapshots", "snapshots")]
  [TestCase("raid1", "small")] // one of the two devices
  [TestCase("xxhash", "small")]
  [TestCase("sha256", "small")]
  [TestCase("blake2", "small")]
  public void EveryEntry_IsReadAsTheKernelReadsIt(string name, string manifest) {
    var target = Path.Combine(this._folder, "out");
    Extract(Image(name), target);

    Assert.Multiple(() => {
      AssertTree(target, manifest);
      Assert.That(this.Verdict(Image(name)), Is.EqualTo(ArchiveTestResult.Ok));
    });
  }

  [Test]
  public void AnEntry_HasTheTimeOfItsLastChange() {
    using var image = new MemoryStream(Image("snapshots"));

    var entries = new BtrfsFormatDescriptor().List(image, null);

    // The guest that wrote the volume had the right time.
    Assert.That(entries.Where(e => !e.IsDirectory).Select(e => e.LastModified?.Year), Is.All.InRange(2026, 2027));
  }

  [TestCase("snapshots", "snapshots")]
  [TestCase("sha256", "small")]
  public void ACutImage_FailsTheTest_AndNeverGivesAWrongFile(string name, string manifest) {
    var whole = Image(name);
    var tree = Tree(manifest);
    Assert.Multiple(() => {
      // Tree blocks start at 30 MiB, their second copies 13 MiB later, and the data at 13 MiB.
      foreach (var length in new[] { 100_000, 14_000_000, 30_900_000, whole.Length - 1 }) {
        var target = Path.Combine(this._folder, length.ToString());

        Assert.Throws<InvalidDataException>(() => Extract(whole[..length], target), $"cut to {length}");

        foreach (var path in FilesIn(target))
          Assert.That(Describe(target, path, tree[path]), Is.EqualTo(tree[path]), $"{path}, cut to {length}");
      }
      AssertTree(Path.Combine(this._folder, (whole.Length - 1).ToString()), manifest);
      Assert.That(this.Verdict(whole[..^1]), Is.EqualTo(ArchiveTestResult.Corrupt));
    });
  }

  [TestCase("raid1")] // crc32c
  [TestCase("xxhash")]
  [TestCase("sha256")]
  [TestCase("blake2")]
  public void AChangedByteInAFile_CostsOnlyThatFile(string name) {
    var image = Image(name);
    image[image.AsSpan().IndexOf(Noise()) + 50_000] ^= 1;
    var target = Path.Combine(this._folder, "out");

    var error = Assert.Throws<InvalidDataException>(() => Extract(image, target));

    Assert.Multiple(() => {
      Assert.That(error!.Message, Does.Contain("'noise.bin'").And.Contain("checksum"));
      AssertTree(target, "small", except: "noise.bin");
      Assert.That(this.Verdict(image), Is.EqualTo(ArchiveTestResult.Corrupt));
    });
  }

  [Test]
  public void AskingForAWholeFile_IsNoErrorWhenAnotherIsDamaged() {
    var image = Image("xxhash");
    image[image.AsSpan().IndexOf(Noise())] ^= 1;
    var target = Path.Combine(this._folder, "out");

    Extract(image, target, "words.txt");

    Assert.That(FilesIn(target), Is.EqualTo(new[] { "words.txt" }));
  }

  [TestCase(0)]
  [TestCase(1)]
  public void OneLostCopyOfTheTrees_CostsNothing(int lost) {
    var image = Image("snapshots");
    ClearTrees(image, lost);
    var target = Path.Combine(this._folder, "out");

    Extract(image, target);

    AssertTree(target, "snapshots");
  }

  [Test]
  public void BothCopiesOfTheTreesLost_IsDamage() {
    var image = Image("snapshots");
    ClearTrees(image, 0);
    ClearTrees(image, 1);

    Assert.Throws<InvalidDataException>(() => Extract(image, Path.Combine(this._folder, "out")));
  }

  [Test]
  public void ASuperblockWithAWrongChecksum_IsReported() {
    var image = Image("sha256");
    image[0x10000 + 0x12B] ^= 1; // the label

    Assert.That(Assert.Throws<InvalidDataException>(() => Extract(image, Path.Combine(this._folder, "out")))!.Message,
      Does.Contain("checksum of the superblock"));
  }

  // No file needs the extent tree, and all of them can be read.
  [Test]
  public void ADamagedTreeThatNoFileNeeds_IsReportedAfterAllFilesAreWritten() {
    var image = Image("sha256");
    long[] places;
    using (var reader = new BtrfsReader(new MemoryStream((byte[])image.Clone())))
      places = reader.Volume.PlacesOf(reader.Roots[BtrfsReader.ExtentTreeId].Logical, reader.Volume.NodeSize);
    foreach (var place in places) image[place + 5000] ^= 0xFF;
    var target = Path.Combine(this._folder, "out");

    var error = Assert.Throws<InvalidDataException>(() => Extract(image, target));

    Assert.Multiple(() => {
      Assert.That(error!.Message, Does.Contain("the extent tree"));
      AssertTree(target, "small");
    });
  }

  [Test]
  public void AChangedFeatureFlag_IsDamage_NotAnUnknownFeature() {
    var image = Image("sha256");
    image[0x10000 + 0xBC + 1] ^= 0x20;

    Assert.Throws<InvalidDataException>(() => Extract(image, Path.Combine(this._folder, "out")));
  }

  [TestCase(0x90, 5u)]           // sector size
  [TestCase(0x94, 0x80000000u)] // size of a tree block
  public void AnImpossibleSuperblock_IsInvalidData(int field, uint value) {
    var image = Image("log");
    BitConverter.TryWriteBytes(image.AsSpan(0x10000 + field), value);

    Assert.Throws<InvalidDataException>(() => _ = new BtrfsReader(new MemoryStream(image)));
  }

  // The trees are on both devices, and so are the small files in them.
  [Test]
  public void AFileThatIsSpreadOverSeveralDevices_IsNotTestable() {
    var image = Image("raid0");
    var target = Path.Combine(this._folder, "out");

    var error = Assert.Throws<NotSupportedException>(() => Extract(image, target));

    Assert.Multiple(() => {
      Assert.That(error!.Message, Does.Contain("several devices"));
      AssertTree(target, "small", "noise.bin", "words.txt");
      Assert.That(this.Verdict(image), Is.EqualTo(ArchiveTestResult.NotTestable));
    });
  }

  [Test]
  public void ALogThatWasNotReplayed_IsMentioned() {
    var image = Image("log");
    var target = Path.Combine(this._folder, "out");

    var error = Assert.Throws<NotSupportedException>(() => Extract(image, target));

    Assert.Multiple(() => {
      Assert.That(error!.Message, Does.Contain("log"));
      Assert.That(File.ReadAllText(Path.Combine(target, "old.txt")), Is.EqualTo("old\n"));
      Assert.That(this.Verdict(image), Is.EqualTo(ArchiveTestResult.NotTestable));
    });
  }

  [TestCase("snapshots", "snapshots")]
  [TestCase("sha256", "small")]
  public void WipingUnusedSpace_LeavesFilesAndTreesAlone(string name, string manifest) {
    var before = Image(name);
    var remnant = "FORENSIC REMNANT"u8.ToArray();
    using var image = new MemoryStream();
    image.Write(before);
    // In a chunk, but not in use: the space right after the last tile of its first half.
    var map = BtrfsExtentMap.Read(image, out var obstacle);
    var free = map.Where(t => t.Offset < before.Length / 2).Max(t => t.Offset + t.Length);
    image.Position = free;
    image.Write(remnant);

    new BtrfsFormatDescriptor().WipeUnusedSpace(image);

    var after = image.ToArray();
    var target = Path.Combine(this._folder, "out");
    Extract(after, target);
    Assert.Multiple(() => {
      Assert.That(obstacle, Is.Null);
      AssertTree(target, manifest);
      Assert.That(after.AsSpan().IndexOf(remnant), Is.EqualTo(-1), "the remnant is still there");
      Assert.That(BtrfsExtentMap.Read(new MemoryStream(after), out _), Is.EqualTo(map), "the trees have changed");
      foreach (var tile in map)
        Assert.That(after.AsSpan((int)tile.Offset, (int)tile.Length).SequenceEqual(before.AsSpan((int)tile.Offset, (int)tile.Length)), $"{tile}");
    });
  }

  [TestCase("log")]
  [TestCase("damaged")]
  public void AVolumeThatIsNotKnownWhole_IsNotWiped(string name) {
    var before = Image(name == "damaged" ? "sha256" : name);
    if (name == "damaged") {
      ClearTrees(before, 0);
      ClearTrees(before, 1);
    }
    using var image = new MemoryStream();
    image.Write(before);

    Assert.Throws<NotSupportedException>(() => new BtrfsFormatDescriptor().WipeUnusedSpace(image));

    Assert.That(image.ToArray().AsSpan().SequenceEqual(before), "the image has changed");
  }

  // The pass moves one copy of the data and knows no checksums of it.
  [Test]
  public void AVolumeOfAnotherTool_IsNotDefragmented() {
    var before = Image("sha256");
    using var image = new MemoryStream();
    image.Write(before);

    var error = Assert.Throws<NotSupportedException>(() => new BtrfsFormatDescriptor().Defragment(image));

    Assert.Multiple(() => {
      Assert.That(error!.Message, Does.Contain("this library wrote"));
      Assert.That(image.ToArray().AsSpan().SequenceEqual(before), "the image has changed");
    });
  }

  // Inodes of different subvolumes have the same numbers, which are what a mounted file is known by.
  [Test]
  public void AVolumeWithSubvolumes_IsNotMounted() {
    using var image = new MemoryStream(Image("snapshots"));

    var profile = new BtrfsFilesystemDriverAdapter().ProbeFilesystem(image);

    Assert.Multiple(() => {
      Assert.That(profile.CanMount, Is.False);
      Assert.That(profile.Limitations, Has.Some.Contains("subvolumes"));
    });
  }

  /// <summary>Clears one copy of every chunk that has two, which are those of the trees.</summary>
  private static void ClearTrees(byte[] image, int copy) {
    using var reader = new BtrfsReader(new MemoryStream((byte[])image.Clone()));
    foreach (var chunk in reader.Volume.Chunks.Where(c => c.Places.Length == 2))
      image.AsSpan((int)chunk.Places[copy], (int)chunk.Length).Clear();
  }

  /// <summary>The start of <c>noise.bin</c>, which nothing else on the small volumes has.</summary>
  private static byte[] Noise() {
    var result = new byte[64];
    var x = 1;
    for (var i = 0; i < result.Length; ++i) {
      x = (int)((x * 1103515245L + 12345) & 0x7FFFFFFF);
      result[i] = (byte)(x >> 16);
    }
    return result;
  }

  /// <summary>Path and content of every entry: a hash and a length, the target of a link, or that it is a folder.</summary>
  private static Dictionary<string, string> Tree(string manifest) {
    using var resource = typeof(BtrfsReferenceImageTests).Assembly.GetManifestResourceStream($"BtrfsVectors.{manifest}.manifest")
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
      ? "link " + System.Text.Encoding.UTF8.GetString(bytes)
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

  internal static byte[] Image(string name) {
    using var resource = typeof(BtrfsReferenceImageTests).Assembly.GetManifestResourceStream($"BtrfsVectors.{name}.img.gz")
      ?? throw new InvalidOperationException($"The reference image {name} is missing.");
    using var unpacked = new GZipStream(resource, CompressionMode.Decompress);
    var image = new byte[128 << 20];
    unpacked.ReadExactly(image);
    return image;
  }

  private static void Extract(byte[] image, string target, params string[] files) {
    using var stream = new MemoryStream(image);
    new BtrfsFormatDescriptor().Extract(stream, target, null, files.Length == 0 ? null : files);
  }

  private ArchiveTestResult Verdict(byte[] image) {
    var path = Path.Combine(this._folder, "image.btrfs");
    File.WriteAllBytes(path, image);
    return ArchiveOperations.TestDetailed(path, null);
  }
}
