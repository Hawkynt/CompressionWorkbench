using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Compression.Lib;
using Compression.Registry;
using FileSystem.Nilfs2;

namespace Compression.Tests.Nilfs2;

/// <summary>
/// Volumes the Linux kernel wrote, whole and damaged, against what the kernel itself read from
/// them; see <c>ReferenceVectors/README.md</c>. Volumes of this library stand beside them where
/// damage went unnoticed.
/// </summary>
[TestFixture]
public sealed class Nilfs2ReferenceImageTests {
  private const int Block = 4096;

  /// <summary>A block in a segment that is free on each volume with blocks of 4 KiB.</summary>
  private const int FreeBlock = 5120;

  private string _folder = null!;

  [SetUp]
  public void SetUp() {
    this._folder = Path.Combine(Path.GetTempPath(), "cwb_nilfs2_ref_" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(this._folder);
  }

  [TearDown]
  public void TearDown() => Directory.Delete(this._folder, recursive: true);

  private string Target => Path.Combine(this._folder, "out");

  // ── whole volumes ──────────────────────────────────────────────────────

  [TestCase("tree")]
  [TestCase("small")]
  [TestCase("snapshot")]
  [TestCase("cleaned")]
  [TestCase("mounted")]
  [TestCase("flushed")]
  [TestCase("own")]
  [TestCase("legacy")]
  public void EveryEntry_IsReadAsTheKernelReadsIt(string name) {
    Extract(Image(name), this.Target);

    Assert.Multiple(() => {
      AssertTree(this.Target, name);
      Assert.That(this.Verdict(Image(name)), Is.EqualTo(ArchiveTestResult.Ok));
    });
  }

  [Test]
  public void AnEntry_HasTheTimeOfItsLastChange() {
    var entries = new Nilfs2FormatDescriptor().List(new MemoryStream(Image("tree")), null);

    Assert.That(entries.Single(e => e.Name == "short.txt").LastModified, Is.EqualTo(new DateTime(2026, 12, 31)).Within(TimeSpan.FromDays(2)));
  }

  // The driver goes back to the checkpoint before, so it is read; whether a crash or damage was the reason cannot be told.
  [Test]
  public void ALastLogThatIsNotWhole_IsNotTestable_AndLeftOut() {
    var image = Image("mounted");
    image[(LastLog(image).Start + 5) * Block + 100] ^= 1;

    var error = Assert.Throws<NotSupportedException>(() => Extract(image, this.Target));

    Assert.Multiple(() => {
      Assert.That(error!.Message, Does.Contain("last log"));
      Assert.That(FilesIn(this.Target), Does.Contain("many/a-rather-long-file-name-number-20.txt"), "deleted only in the last log");
      Assert.That(this.Verdict(image), Is.EqualTo(ArchiveTestResult.NotTestable));
    });
  }

  // ── damaged volumes ────────────────────────────────────────────────────

  [TestCase("tree")]
  [TestCase("small")]
  [TestCase("own")]
  public void ACutImage_FailsTheTest_AndNeverGivesAWrongFile(string name) {
    var whole = Image(name);
    var tree = Tree(name);
    Assert.Multiple(() => {
      foreach (var length in new[] { 100_000, 400_000, 1_000_000, 2_000_000, 3_000_000, whole.Length - 1 }) {
        var target = Path.Combine(this._folder, length.ToString());

        Assert.Throws<InvalidDataException>(() => Extract(whole[..length], target), $"cut to {length}");

        AssertNothingWrong(target, tree, $"cut to {length}");
      }
      AssertTree(Path.Combine(this._folder, (whole.Length - 1).ToString()), name);
      Assert.That(this.Verdict(whole[..^1]), Is.EqualTo(ArchiveTestResult.Corrupt));
    });
  }

  [Test]
  public void AChangedByte_CostsOnlyWhatItsLogHolds() {
    var image = Image("tree");
    image[PlaceOf(image, "noise.bin") + 77] ^= 4;

    var error = Assert.Throws<InvalidDataException>(() => Extract(image, this.Target));

    Assert.Multiple(() => {
      Assert.That(error!.Message, Does.Contain("log").And.Contain("damaged"));
      AssertNothingWrong(this.Target, Tree("tree"), "");
      Assert.That(FilesIn(this.Target), Does.Contain("pieces.bin").And.Contain("holes.bin").And.Not.Contain("noise.bin"));
      Assert.That(this.Verdict(image), Is.EqualTo(ArchiveTestResult.Corrupt));
    });
  }

  [Test]
  public void ADamagedNewestCheckpoint_IsNotReplacedByAnOlderOne([Values("tree", "flushed", "own")] string name) {
    var image = Image(name);
    var last = name == "flushed" ? LogsOf(image, 0)[^2] : LastLog(image);
    image[(last.Start + last.Blocks - 2) * Block + 8] ^= 1;

    Assert.Throws<InvalidDataException>(() => Extract(image, this.Target));

    AssertNothingWrong(this.Target, Tree(name), "");
  }

  // The driver would mount the volume with the other one, but it is no longer whole.
  [TestCase(1024)]
  [TestCase((24 << 20) - Block)]
  public void ADamagedSuperblock_IsNamed_AndTheOtherOneIsUsed(int offset) {
    var image = Image("tree");
    image[offset + 0x30] ^= 1; // blocks per segment

    var error = Assert.Throws<InvalidDataException>(() => Extract(image, this.Target));

    Assert.Multiple(() => {
      Assert.That(error!.Message, Does.Contain("superblock"));
      AssertTree(this.Target, "tree");
    });
  }

  [Test]
  public void AskingForAWholeFile_IsNoErrorWhenAnotherIsDamaged() {
    var image = Image("tree");
    image[PlaceOf(image, "noise.bin") + 77] ^= 4;

    Extract(image, this.Target, "pieces.bin");

    Assert.That(FilesIn(this.Target), Is.EqualTo(new[] { "pieces.bin" }));
  }

  // ── changing volumes of other tools ────────────────────────────────────

  [TestCase("tree")]
  [TestCase("small")]
  [TestCase("snapshot")]
  [TestCase("cleaned")]
  [TestCase("mounted")]
  public void WipingUnusedSpace_LeavesTheVolumeAlone(string name) {
    var before = Image(name);
    var remnant = "FORENSIC REMNANT"u8.ToArray();
    remnant.CopyTo(before.AsSpan(FreeBlock * Block));
    using var image = new MemoryStream();
    image.Write(before);

    var wiped = new Nilfs2FormatDescriptor().WipeUnusedSpace(image);

    var after = image.ToArray();
    Extract(after, this.Target);
    Assert.Multiple(() => {
      Assert.That(wiped, Is.GreaterThan(0));
      AssertTree(this.Target, name);
      Assert.That(after.AsSpan().IndexOf(remnant), Is.EqualTo(-1), "the remnant is still there");
      if (name == "cleaned") return; // there the cleaner has freed whole segments
      before.AsSpan(FreeBlock * Block, remnant.Length).Clear();
      Assert.That(after.AsSpan().SequenceEqual(before), "earlier checkpoints have changed");
    });
  }

  [Test]
  public void WipingAVolumeOfThisLibraryThatLinuxChanged_KeepsTheSecondSuperblock() {
    var before = Image("own");
    using var image = new MemoryStream();
    image.Write(before);

    new Nilfs2FormatDescriptor().WipeUnusedSpace(image);

    Extract(image.ToArray(), this.Target);
    Assert.Multiple(() => {
      AssertTree(this.Target, "own");
      Assert.That(Nilfs2Superblock.VerifyChecksum(image.ToArray().AsSpan(before.Length - Block)));
    });
  }

  // Wiped by what its directory names, the log lost blocks that Linux needs to mount it.
  [Test]
  public void WipingAVolumeWithADirectoryOfItsOwn_LeavesTheLogWhole() {
    using var image = new MemoryStream();
    image.Write(Image("legacy"));

    new Nilfs2FormatDescriptor().WipeUnusedSpace(image);

    using var reader = new Nilfs2Reader(image);
    Extract(image.ToArray(), this.Target);
    Assert.Multiple(() => {
      Assert.That(reader.IsReadFromLog);
      Assert.That(this.Verdict(image.ToArray()), Is.EqualTo(ArchiveTestResult.Ok));
      AssertTree(this.Target, "legacy");
    });
  }

  [TestCase("flushed")]
  [TestCase("tree")]
  public void AVolumeThatIsNotKnownWhole_IsNotWiped(string name) {
    var before = Image(name);
    if (name == "tree") before[PlaceOf(before, "noise.bin")] ^= 1;

    this.AssertRefused(before, i => new Nilfs2FormatDescriptor().WipeUnusedSpace(i));
  }

  [TestCase("tree")]
  [TestCase("own")]
  public void AVolumeOfAnotherDriver_IsNotWrittenAnew(string name)
    => this.AssertRefused(Image(name), new Nilfs2FormatDescriptor().Defragment);

  // ── editing ────────────────────────────────────────────────────────────

  [TestCase("tree")]
  [TestCase("small")]
  [TestCase("snapshot")]
  [TestCase("cleaned")]
  [TestCase("mounted")]
  [TestCase("own")]
  [TestCase("legacy")]
  public void Editing_ChangesWhatItIsAskedTo_AndNothingElse(string name) {
    using var image = new MemoryStream();
    image.Write(Image(name));
    var descriptor = new Nilfs2FormatDescriptor();
    var wanted = Tree(name);
    var gone = wanted.Keys.First(k => wanted[k] != "dir 0" && !k.Contains('/'));
    var many = Enumerable.Range(0, 120).Select(i => ($"added/deep/a-rather-long-file-name-number-{i}", Content(i))).Append(("added/large", Large())).Append(("added/empty", [])).ToList();

    descriptor.Add(image, [.. many.Select(f => ArchiveInputInfo.InMemory(f.Item1, f.Item2))]);
    descriptor.Remove(image, [gone, "added/deep/a-rather-long-file-name-number-5"]);
    descriptor.Add(image, [ArchiveInputInfo.InMemory("added/large", Content(7))]);

    wanted.Remove(gone);
    (wanted["added"], wanted["added/deep"]) = ("dir 0", "dir 0");
    foreach (var (path, content) in many) wanted[path] = Describe(content);
    wanted.Remove("added/deep/a-rather-long-file-name-number-5");
    wanted["added/large"] = Describe(Content(7));
    Extract(image.ToArray(), this.Target);
    Assert.Multiple(() => {
      AssertTree(this.Target, wanted);
      Assert.That(this.Verdict(image.ToArray()), Is.EqualTo(ArchiveTestResult.Ok));
    });
  }

  [Test]
  public void AddingUnderANameOfALinkedFile_LeavesTheOtherNames() {
    using var image = new MemoryStream();
    image.Write(Image("tree"));
    var wanted = Tree("tree");

    new Nilfs2FormatDescriptor().Add(image, [ArchiveInputInfo.InMemory("noise.bin", Content(3))]);

    wanted["noise.bin"] = Describe(Content(3));
    Extract(image.ToArray(), this.Target);
    AssertTree(this.Target, wanted);
  }

  [Test]
  public void ReplacingALinkedFile_ChangesItUnderEveryName() {
    using var image = new MemoryStream();
    image.Write(Image("tree"));
    var wanted = Tree("tree");

    Nilfs2InPlaceModifier.Replace(image, "hard.bin", Content(3));

    foreach (var name in new[] { "noise.bin", "hard.bin", "folder/deep/hard.bin" }) wanted[name] = Describe(Content(3));
    Extract(image.ToArray(), this.Target);
    AssertTree(this.Target, wanted);
  }

  [Test]
  public void RemovingAFolder_TakesWhatItHolds() {
    using var image = new MemoryStream();
    image.Write(Image("tree"));

    new Nilfs2FormatDescriptor().Remove(image, ["many", "folder"]);

    Extract(image.ToArray(), this.Target);
    AssertTree(this.Target, Tree("tree").Where(e => e.Key.Split('/')[0] is not ("many" or "folder")).ToDictionary());
  }

  [Test]
  public void AVolumeWithoutRoom_Grows([Values("tree", "small", "own")] string name) {
    using var image = new MemoryStream();
    image.Write(Image(name));
    var length = image.Length;
    var large = new byte[40_000_000];
    new Random(5).NextBytes(large);

    new Nilfs2FormatDescriptor().Add(image, [ArchiveInputInfo.InMemory("large", large)]);

    var wanted = Tree(name);
    wanted["large"] = Describe(large);
    Extract(image.ToArray(), this.Target);
    Assert.Multiple(() => {
      Assert.That(image.Length, Is.GreaterThan(length));
      AssertTree(this.Target, wanted);
      Assert.That(this.Verdict(image.ToArray()), Is.EqualTo(ArchiveTestResult.Ok));
    });
  }

  // Superblocks are written last, so until then the volume is the one it was.
  [TestCase("small", 1000)]
  [TestCase("tree", 40_000_000)]
  public void AnEditThatBreaksOff_LeavesTheVolumeAsItWas(string name, int length) {
    using var image = new MemoryStream();
    image.Write(Image(name));
    var file = Path.Combine(this._folder, "short");
    File.WriteAllBytes(file, new byte[length]);

    Assert.Throws<IOException>(() => {
      using var reader = new Nilfs2Reader(image);
      var editor = new Nilfs2Editor(reader.Volume!, 1_800_000_000);
      editor.Remove("short.txt");
      editor.Add("new", length, () => throw new IOException("unplugged"));
      editor.Commit(image);
    });

    Extract(image.ToArray(), this.Target);
    Assert.Multiple(() => {
      Assert.That(image.Length, Is.EqualTo(Image(name).Length));
      AssertTree(this.Target, name);
      Assert.That(this.Verdict(image.ToArray()), Is.EqualTo(ArchiveTestResult.Ok));
    });
  }

  [TestCase("flushed")]
  [TestCase("tree")]
  public void AVolumeThatIsNotKnownWhole_IsNotEdited(string name) {
    var before = Image(name);
    if (name == "tree") before[PlaceOf(before, "noise.bin")] ^= 1;
    var descriptor = new Nilfs2FormatDescriptor();

    Assert.Multiple(() => {
      this.AssertRefused(before, i => descriptor.Add(i, [ArchiveInputInfo.InMemory("new.txt", "new"u8.ToArray())]));
      this.AssertRefused(before, i => descriptor.Remove(i, ["short.txt"]));
    });
  }

  [TestCase("short.txt/x")]
  [TestCase("folder")]
  [TestCase("folder/../x")]
  public void ANameThatCannotBeAFile_IsRefused(string name)
    => this.AssertRefused(Image("tree"), i => new Nilfs2FormatDescriptor().Add(i, [ArchiveInputInfo.InMemory(name, [1])]));

  // The driver gives no address and no inode from a group that counts none free.
  [Test]
  public void AGroupThatIsNotUsedYet_CountsAllItsEntriesAsFree() {
    using var reader = new Nilfs2Reader(OwnVolume());
    var volume = reader.Volume!;
    var counts = new Nilfs2MappedFile(3, volume, volume.Addresses, volume.BlockSize).Peek(0)!;

    for (var group = 1; group < volume.BlockSize / 4; ++group)
      Assert.That(BinaryPrimitives.ReadInt32LittleEndian(counts.AsSpan(group * 4)), Is.EqualTo(volume.BlockSize * 8), $"group {group}");
  }

  // The writer knows neither links nor snapshots, so a rebuilt volume would be a poorer one.
  [Test]
  public void ShrinkingAVolumeOfAnotherDriver_PassesItOnAsItIs() {
    var before = Image("snapshot");
    using var output = new MemoryStream();

    ((IArchiveShrinkable)new Nilfs2FormatDescriptor()).Shrink(new MemoryStream(before), output);

    Assert.That(output.ToArray().AsSpan().SequenceEqual(before));
  }

  // ── volumes of this library ────────────────────────────────────────────

  private static MemoryStream OwnVolume() {
    var image = new MemoryStream();
    new Nilfs2FormatDescriptor().Create(image, [.. new[] { "a", "folder/b" }.Select((n, i) => ArchiveInputInfo.InMemory(n, Content(i)))], new());
    return image;
  }

  private static byte[] Content(int seed) {
    var content = new byte[9000];
    new Random(seed).NextBytes(content);
    return content;
  }

  private static byte[] Large() {
    var content = new byte[1_500_000];
    new Random(99).NextBytes(content);
    return content;
  }

  private static string Describe(byte[] content) => $"{Convert.ToHexStringLower(SHA256.HashData(content))} {content.Length}";

  [Test]
  public void AChangedByteInAFileOfThisLibrary_FailsTheTest() {
    var image = OwnVolume().ToArray();
    image[image.AsSpan().IndexOf(Content(1).AsSpan(0, 32)) + 500] ^= 1;

    Assert.Multiple(() => {
      Assert.That(this.Verdict(OwnVolume().ToArray()), Is.EqualTo(ArchiveTestResult.Ok));
      Assert.That(this.Verdict(image), Is.EqualTo(ArchiveTestResult.Corrupt));
    });
  }

  [TestCase(1)]
  [TestCase(16 << 20 >> 1)]
  [TestCase((16 << 20) - 140_000)]
  public void ACutVolumeOfThisLibrary_FailsTheTest(int missing)
    => Assert.That(this.Verdict(OwnVolume().ToArray()[..^missing]), Is.EqualTo(ArchiveTestResult.Corrupt));

  [Test]
  public void AnEditedVolumeOfThisLibrary_IsWhole_AlsoAfterAWipe() {
    using var image = OwnVolume();
    var descriptor = new Nilfs2FormatDescriptor();
    descriptor.Remove(image, ["a"]);
    descriptor.Add(image, [ArchiveInputInfo.InMemory("new", [1, 2, 3])]);
    var edited = this.Verdict(image.ToArray());

    descriptor.WipeUnusedSpace(image);

    Assert.Multiple(() => {
      Assert.That(edited, Is.EqualTo(ArchiveTestResult.Ok));
      Assert.That(this.Verdict(image.ToArray()), Is.EqualTo(ArchiveTestResult.Ok));
    });
  }

  [Test]
  public void WritingAVolumeAnew_KeepsFoldersTimesAndTheLabel() {
    var descriptor = new Nilfs2FormatDescriptor();
    using var image = new MemoryStream();
    descriptor.Create(image, [ArchiveInputInfo.InMemory("folder/b", Content(1)), new("", "empty/inner/", true)], new() { FormatSpecific = new Dictionary<string, string> { ["VolumeLabel"] = "KEPT" } });
    var before = descriptor.List(image, null);

    descriptor.Defragment(image);

    var after = descriptor.List(image, null);
    using var reader = new Nilfs2Reader(image);
    Assert.Multiple(() => {
      Assert.That(after.Select(e => (e.Name, e.IsDirectory, e.LastModified)), Is.EquivalentTo(before.Select(e => (e.Name, e.IsDirectory, e.LastModified))));
      Assert.That(after.Select(e => e.Name.TrimEnd('/')), Does.Contain("empty/inner"));
      Assert.That(reader.VolumeLabel, Is.EqualTo("KEPT"));
    });
  }

  // Linux ignores a second superblock that lies inside a segment, and never renews it.
  [Test]
  public void TheSegmentsOfANewVolume_EndBeforeTheSecondSuperblock() {
    var image = OwnVolume().ToArray();
    using var reader = new Nilfs2Reader(new MemoryStream(image));

    Assert.That((long)reader.NumSegments * reader.BlocksPerSegment * (1024 << (int)reader.LogBlockSize), Is.LessThanOrEqualTo(image.Length - Nilfs2Superblock.SecondaryBackOffset));
  }

  // ── helpers ────────────────────────────────────────────────────────────

  private void AssertRefused(byte[] before, Action<Stream> change) {
    using var image = new MemoryStream();
    image.Write(before);

    var error = Assert.Throws<NotSupportedException>(() => change(image));

    Assert.That(error?.Message, Does.Contain("left unchanged"));
    Assert.That(image.ToArray().AsSpan().SequenceEqual(before), "the image has changed");
  }

  private static void AssertNothingWrong(string target, Dictionary<string, string> tree, string message) {
    foreach (var path in FilesIn(target).Where(f => f is not ("FULL.nilfs2" or "metadata.ini" or "superblock.bin")))
      Assert.That(Describe(target, path, tree.GetValueOrDefault(path, "")), Is.EqualTo(tree.GetValueOrDefault(path)), $"{path} {message}");
  }

  /// <summary>The logs of a segment, one after the other.</summary>
  private static List<(int Start, int Blocks)> LogsOf(byte[] image, int segment) {
    var perSegment = BinaryPrimitives.ReadInt32LittleEndian(image.AsSpan(1024 + 0x30));
    var logs = new List<(int, int)>();
    for (var at = Math.Max(1, segment * perSegment); at < (segment + 1) * perSegment && BinaryPrimitives.ReadUInt32LittleEndian(image.AsSpan(at * Block + 8)) == 0x1EAFFA11; at += logs[^1].Item2)
      logs.Add((at, BinaryPrimitives.ReadInt32LittleEndian(image.AsSpan(at * Block + 40))));
    return logs;
  }

  /// <summary>The last log of a volume with blocks of 4 KiB.</summary>
  private static (int Start, int Blocks) LastLog(byte[] image)
    => LogsOf(image, (int)(BinaryPrimitives.ReadInt64LittleEndian(image.AsSpan(1024 + 0x40)) / BinaryPrimitives.ReadInt32LittleEndian(image.AsSpan(1024 + 0x30))))[^1];

  /// <summary>Where the first block of a file lies.</summary>
  private static int PlaceOf(byte[] image, string name)
    => (int)new Nilfs2FormatDescriptor().EnumerateExtents(new MemoryStream(image)).First(e => e.Kind == DefragBlockKind.Used && e.FileName is { } file && Tree("tree")[file] == Tree("tree")[name]).Offset;

  /// <summary>Path and content of every entry: a hash and a length, the target of a link, or that it is a folder.</summary>
  private static Dictionary<string, string> Tree(string manifest) {
    using var resource = typeof(Nilfs2ReferenceImageTests).Assembly.GetManifestResourceStream($"Nilfs2Vectors.{manifest}.manifest")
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

  private static void AssertTree(string target, string manifest) => AssertTree(target, Tree(manifest));

  private static void AssertTree(string target, Dictionary<string, string> tree) {
    var folders = Directory.EnumerateDirectories(target, "*", SearchOption.AllDirectories)
      .Select(f => Path.GetRelativePath(target, f).Replace('\\', '/'));
    Assert.That(folders, Is.EquivalentTo(tree.Where(e => e.Value == "dir 0").Select(e => e.Key)));
    var files = tree.Where(e => e.Value != "dir 0").ToList();
    Assert.That(FilesIn(target).Where(f => f is not ("FULL.nilfs2" or "metadata.ini" or "superblock.bin")), Is.EquivalentTo(files.Select(e => e.Key)));
    foreach (var (path, wanted) in files)
      if (File.Exists(Path.Combine(target, path)))
        Assert.That(Describe(target, path, wanted), Is.EqualTo(wanted), path);
  }

  private static List<string> FilesIn(string folder)
    => !Directory.Exists(folder) ? []
      : [.. Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(folder, f).Replace('\\', '/'))];

  private static byte[] Image(string name) {
    using var resource = typeof(Nilfs2ReferenceImageTests).Assembly.GetManifestResourceStream($"Nilfs2Vectors.{name}.img.gz")
      ?? throw new InvalidOperationException($"The reference image {name} is missing.");
    using var unpacked = new GZipStream(resource, CompressionMode.Decompress);
    using var image = new MemoryStream();
    unpacked.CopyTo(image);
    return image.ToArray();
  }

  private static void Extract(byte[] image, string target, params string[] files) {
    using var stream = new MemoryStream(image);
    new Nilfs2FormatDescriptor().Extract(stream, target, null, files.Length == 0 ? null : files);
  }

  private ArchiveTestResult Verdict(byte[] image) {
    var path = Path.Combine(this._folder, "image.nilfs2");
    File.WriteAllBytes(path, image);
    return ArchiveOperations.TestDetailed(path, null);
  }
}
