using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Compression.Lib;
using Compression.Registry;
using FileSystem.ReiserFs;

namespace Compression.Tests.ReiserFs;

/// <summary>
/// Volumes the Linux kernel wrote, whole, damaged and changed, against what the kernel itself
/// read from them; see <c>ReferenceVectors/README.md</c>.
/// </summary>
[TestFixture]
public sealed class ReiserFsReferenceImageTests {
  /// <summary>Volumes that were unmounted.</summary>
  private static readonly string[] Clean = ["tree", "old", "converted", "tea", "rupasov", "blocks", "small-blocks", "blocks-2k", "attributes"];
  private static readonly string[] Volumes = [.. Clean, "journal"];
  private static readonly ReiserFsFormatDescriptor Format = new();

  private string _folder = null!;

  [SetUp]
  public void SetUp() {
    this._folder = Path.Combine(Path.GetTempPath(), "cwb_reiser_ref_" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(this._folder);
  }

  [TearDown]
  public void TearDown() => Directory.Delete(this._folder, recursive: true);

  private string Target => Path.Combine(this._folder, "out");

  // ── whole volumes ──────────────────────────────────────────────────────

  [TestCaseSource(nameof(Volumes))]
  public void EveryEntry_IsReadAsTheKernelReadsIt(string name) {
    Extract(Image(name), this.Target);

    Assert.Multiple(() => {
      AssertTree(this.Target, name);
      Assert.That(this.Verdict(Image(name)), Is.EqualTo(ArchiveTestResult.Ok));
    });
  }

  [Test]
  public void AnEntry_HasTheTimeOfItsLastChange([Values("tree", "old")] string name) {
    var entries = Format.List(new MemoryStream(Image(name)), null);

    Assert.That(entries.Single(e => e.Name == "short.txt").LastModified, Is.EqualTo(new DateTime(2027, 1, 1)).Within(TimeSpan.FromDays(2)));
  }

  // ── damaged volumes ────────────────────────────────────────────────────

  [TestCase("tree")]
  [TestCase("old")]
  [TestCase("small-blocks")]
  public void ACutImage_FailsTheTest_AndNeverGivesAWrongFile(string name) {
    var whole = Image(name);
    var tree = Tree(name);
    Assert.Multiple(() => {
      foreach (var length in new[] { 100_000, 9_000_000, 34_500_000, whole.Length - 1 }) {
        var target = Path.Combine(this._folder, length.ToString());

        Assert.Throws<InvalidDataException>(() => Extract(whole[..length], target), $"cut to {length}");

        AssertNothingWrong(target, tree, $"cut to {length}");
      }
      AssertTree(Path.Combine(this._folder, (whole.Length - 1).ToString()), name);
      Assert.That(this.Verdict(whole[..^1]), Is.EqualTo(ArchiveTestResult.Corrupt));
    });
  }

  [TestCaseSource(nameof(Clean))]
  public void AWrongPointer_CostsOnlyItsFile(string name) {
    var image = Image(name);
    image[(int)RunsOf(image, "pieces.bin")[3].Pointer] ^= 1;

    var error = Assert.Throws<InvalidDataException>(() => Extract(image, this.Target));

    Assert.Multiple(() => {
      Assert.That(error!.Message, Does.Contain("damaged"));
      AssertNothingWrong(this.Target, Tree(name), "");
      Assert.That(FilesIn(this.Target), Does.Contain("noise.bin").And.Contain("many/a-rather-long-file-name-number-1.txt").And.Not.Contain("pieces.bin"));
      Assert.That(this.Verdict(image), Is.EqualTo(ArchiveTestResult.Corrupt));
    });
  }

  [Test]
  public void ALostLeaf_IsNamed_AndEverythingElseIsRead() {
    var image = Image("tree");
    long leaf;
    using (var volume = new ReiserFsVolume(new MemoryStream(image))) leaf = volume.Nodes.Where(n => n.Level == 1).ElementAt(8).Block * volume.BlockSize;
    image.AsSpan((int)leaf, 4096).Clear();

    var error = Assert.Throws<InvalidDataException>(() => Extract(image, this.Target));

    Assert.Multiple(() => {
      Assert.That(error!.Message, Does.Contain("damaged"));
      AssertNothingWrong(this.Target, Tree("tree"), "");
      Assert.That(FilesIn(this.Target), Is.Not.Empty);
    });
  }

  [Test]
  public void AskingForAWholeFile_IsNoErrorWhenAnotherIsDamaged() {
    var image = Image("tree");
    image[(int)RunsOf(image, "pieces.bin")[3].Pointer] ^= 1;

    Extract(image, this.Target, "short.txt");

    Assert.That(FilesIn(this.Target), Is.EqualTo(new[] { "short.txt" }));
  }

  // ── changes ────────────────────────────────────────────────────────────

  [TestCaseSource(nameof(Clean))]
  public void WipingUnusedSpace_ClearsOnlyThat(string name) {
    using var image = Stream(Image(name));
    var free = Format.EnumerateExtents(image).Last(e => e.Kind == DefragBlockKind.Free);
    var remnant = "FORENSIC REMNANT"u8.ToArray();
    image.Position = free.Offset + free.Length - remnant.Length;
    image.Write(remnant);

    var wiped = Format.WipeUnusedSpace(image);

    var after = image.ToArray();
    Extract(after, this.Target);
    Assert.Multiple(() => {
      Assert.That(wiped, Is.GreaterThan(0));
      Assert.That(after.AsSpan().IndexOf(remnant), Is.EqualTo(-1), "the remnant is still there");
      Assert.That(after.AsSpan().IndexOf("gone.bin"u8), Is.EqualTo(-1), "the name of a deleted file is still there");
      AssertTree(this.Target, name);
      Assert.That(this.Verdict(after), Is.EqualTo(ArchiveTestResult.Ok));
    });
  }

  [Test]
  public void DefragmentingAVolume_MovesBlocks_AndNothingElse(
      [ValueSource(nameof(Clean))] string name, [Values(DefragMode.ConsolidateAtStart, DefragMode.ConsolidateAtEnd)] DefragMode mode) {
    using var image = Stream(Image(name));
    var pieces = RunsOf(image.ToArray(), "pieces.bin").Count;

    Format.Defragment(image, new DefragOptions { Mode = mode });

    var after = image.ToArray();
    Extract(after, this.Target);
    Assert.Multiple(() => {
      AssertTree(this.Target, name);
      Assert.That(ObjectOf(after, "hard.bin"), Is.EqualTo(ObjectOf(after, "noise.bin")), "one file under two names");
      Assert.That(RunsOf(after, "pieces.bin"), Has.Count.LessThanOrEqualTo(pieces));
      Assert.That(this.Verdict(after), Is.EqualTo(ArchiveTestResult.Ok));
    });
  }

  [TestCaseSource(nameof(Clean))]
  public void AddingFiles_KeepsEverythingElse(string name) {
    using var image = Stream(Image(name));
    var content = new byte[5_000_000]; // more pointers than one leaf holds
    new Random(1).NextBytes(content);

    Format.Add(image, [ArchiveInputInfo.InMemory("added/to/big.bin", content), ArchiveInputInfo.InMemory("noise.bin", "other"u8.ToArray()), ArchiveInputInfo.InMemory("many/größer.txt", [])]);

    var after = image.ToArray();
    Extract(after, this.Target);
    Assert.Multiple(() => {
      Assert.That(File.ReadAllBytes(Path.Combine(this.Target, "added/to/big.bin")).AsSpan().SequenceEqual(content));
      Assert.That(File.ReadAllText(Path.Combine(this.Target, "noise.bin")), Is.EqualTo("other"));
      Assert.That(this.Verdict(after), Is.EqualTo(ArchiveTestResult.Ok));
      AssertLeavesAreFull(after);
      Directory.Delete(Path.Combine(this.Target, "added"), recursive: true);
      File.Delete(Path.Combine(this.Target, "noise.bin"));
      File.Delete(Path.Combine(this.Target, "many/größer.txt"));
      AssertTree(this.Target, name, "noise.bin");
    });
  }

  [TestCaseSource(nameof(Clean))]
  public void RemovingNames_KeepsFilesThatHaveAnother(string name) {
    using var image = Stream(Image(name));

    Format.Remove(image, ["noise.bin", "device", "link", "many/a-rather-long-file-name-number-1.txt", "empty"]);

    var after = image.ToArray();
    Extract(after, this.Target);
    Assert.Multiple(() => {
      AssertTree(this.Target, name, "noise.bin", "device", "link", "many/a-rather-long-file-name-number-1.txt", "empty");
      Assert.That(this.Verdict(after), Is.EqualTo(ArchiveTestResult.Ok));
      AssertLeavesAreFull(after);
    });
  }

  /// <summary>Names of a converted volume have either length; whoever packs them anew must not change it unnoticed.</summary>
  [TestCase("old")]
  [TestCase("converted")]
  [TestCase("small-blocks")]
  [TestCase("attributes")]
  public void ManyEdits_LeaveAWholeVolume(string name) {
    using var image = Stream(Image(name));
    var random = new Random(5);
    var added = new Dictionary<string, byte[]>();
    for (var round = 0; round < 12; ++round) {
      var files = Enumerable.Range(0, 15).Select(i => {
        var content = new byte[random.Next(3) == 0 ? random.Next(60_000) : random.Next(1500)];
        random.NextBytes(content);
        return ArchiveInputInfo.InMemory($"{(random.Next(2) == 0 ? "many" : $"new/{random.Next(3)}")}/{round}-{i}{new string('x', random.Next(120))}", content);
      }).ToList();
      Format.Add(image, files);
      foreach (var file in files) added[file.ArchiveName] = file.ReadContent();
      var gone = added.Keys.Where(_ => random.Next(3) == 0).ToArray();
      Format.Remove(image, gone);
      foreach (var path in gone) added.Remove(path);
    }

    var after = image.ToArray();
    Extract(after, this.Target);
    Assert.Multiple(() => {
      foreach (var (path, content) in added) {
        Assert.That(File.ReadAllBytes(Path.Combine(this.Target, path)).AsSpan().SequenceEqual(content), path);
        File.Delete(Path.Combine(this.Target, path));
      }
      Directory.Delete(Path.Combine(this.Target, "new"), recursive: true);
      AssertTree(this.Target, name);
      Assert.That(this.Verdict(after), Is.EqualTo(ArchiveTestResult.Ok));
      AssertLeavesAreFull(after);
    });
  }

  [Test]
  public void RemovingAFile_RemovesItsAttributes() {
    using var image = Stream(Image("attributes"));
    Assert.That(image.ToArray().AsSpan().IndexOf("user.large"u8), Is.Not.EqualTo(-1));

    Format.Remove(image, ["folder"]);
    Format.WipeUnusedSpace(image);

    Assert.That(image.ToArray().AsSpan().IndexOf("user.large"u8), Is.EqualTo(-1));
  }

  /// <summary>When Linux mounts it next, it writes the log over whatever was changed.</summary>
  [Test]
  public void AVolumeThatWasNotUnmounted_IsNotChanged() => AssertNotChanged(Image("journal"));

  [Test]
  public void ADamagedVolume_IsNotChanged([Values("tree", "old")] string name) {
    var before = Image(name);
    before[(int)RunsOf(before, "pieces.bin")[3].Pointer] ^= 1;

    AssertNotChanged(before);
  }

  // The writer knows neither links nor owners, so a volume that was laid out anew would be a poorer one.
  [Test]
  public void ShrinkingAVolumeOfLinux_PassesItOnAsItIs() {
    var before = Image("tree");
    using var output = new MemoryStream();

    Format.Shrink(new MemoryStream(before), output);

    Assert.That(output.ToArray().AsSpan().SequenceEqual(before));
  }

  // ── volumes of this library ────────────────────────────────────────────

  [Test]
  public void NamesFoldersAndLabel_AreKept() {
    using var image = new MemoryStream();
    var longest = new string('ö', 127);
    Format.Create(image, [ArchiveInputInfo.InMemory("a/größe.txt", [1]), new ArchiveInputInfo("", "b/empty", true), ArchiveInputInfo.InMemory(longest, [2]), ArchiveInputInfo.InMemory("big", new byte[300_000])],
      new FormatCreateOptions { FormatSpecific = new Dictionary<string, string> { ["VolumeLabel"] = "Daten" } });
    Format.Add(image, [new ArchiveInputInfo("", "c/empty", true)]);
    Format.Remove(image, ["big"]);
    using var smaller = new MemoryStream();

    Format.Shrink(image, smaller);

    using var reader = new ReiserFsReader(smaller);
    Assert.Multiple(() => {
      Assert.That(smaller.Length, Is.LessThan(image.Length));
      Assert.That(reader.Damage, Is.Null);
      Assert.That(reader.Label, Is.EqualTo("Daten"));
      Assert.That(reader.Entries.Select(e => e.Name), Is.EquivalentTo(new[] { "a", "a/größe.txt", "b", "b/empty", "c", "c/empty", longest }));
    });
  }

  /// <summary>A volume does not say how its names are encoded; older ones often have Latin-1.</summary>
  [Test]
  public void ANameInLatin1_IsFoundByTheNameItIsListedWith() {
    using var created = new MemoryStream();
    Format.Create(created, [ArchiveInputInfo.InMemory("gr__e.txt", [1])], new());
    var image = created.ToArray();
    var name = "gr\u00f6\u00dfe.txt";
    var bytes = Encoding.Latin1.GetBytes(name);
    bytes.CopyTo(image, image.AsSpan().IndexOf("gr__e.txt"u8));
    var (before, after) = (new byte[4], new byte[4]);
    BinaryPrimitives.WriteUInt32LittleEndian(before, ReiserFsFormat.HashOf("gr__e.txt"u8, ReiserFsFormat.R5Hash));
    BinaryPrimitives.WriteUInt32LittleEndian(after, ReiserFsFormat.HashOf(bytes, ReiserFsFormat.R5Hash));
    after.CopyTo(image, image.AsSpan().IndexOf(before));
    using var volume = Stream(image);
    Assert.That(Format.List(volume, null).Select(e => e.Name), Is.EqualTo(new[] { name }));

    Format.Add(volume, [ArchiveInputInfo.InMemory(name, [2])]);
    var replaced = Format.List(volume, null).Select(e => e.Name).ToList();
    Format.Remove(volume, [name]);

    Assert.Multiple(() => {
      Assert.That(replaced, Is.EqualTo(new[] { name }));
      Assert.That(Format.List(volume, null), Is.Empty);
    });
  }

  [Test]
  public void ANameThatIsTooLong_IsRefused() {
    var name = new string('ö', 128);
    using var image = new MemoryStream();

    Assert.Throws<NotSupportedException>(() => Format.Create(image, [ArchiveInputInfo.InMemory(name, [1])], new()));

    Format.Create(image, [ArchiveInputInfo.InMemory("a", [1])], new());
    Assert.Throws<NotSupportedException>(() => Format.Add(image, [ArchiveInputInfo.InMemory(name, [1])]));
  }

  // ── helpers ────────────────────────────────────────────────────────────

  /// <summary>Linux stops with a panic when it writes to a volume whose last leaf would fit into the one before it.</summary>
  private static void AssertLeavesAreFull(byte[] image) {
    using var volume = new ReiserFsVolume(new MemoryStream(image));
    var leaves = volume.Nodes.Where(n => n.Level == 1).Select(n => n.Items).ToList();
    for (var i = 1; i < leaves.Count; ++i) {
      var (last, first) = (leaves[i - 1][^1].Key, leaves[i][0].Key);
      var joined = first.Type != ReiserItemType.StatData && (first.DirId, first.ObjectId, first.Type) == (last.DirId, last.ObjectId, last.Type) ? 1 : 0;
      var used = leaves[i - 1].Concat(leaves[i]).Sum(item => item.Length + ReiserFsFormat.ItemHeadSize) - joined * ReiserFsFormat.ItemHeadSize;
      Assert.That(used, Is.GreaterThan(volume.BlockSize - ReiserFsFormat.NodeHeadSize), $"leaves {i - 1} and {i}");
    }
  }

  private static IReadOnlyList<ReiserRun> RunsOf(byte[] image, string path) {
    using var volume = new ReiserFsVolume(new MemoryStream(image));
    return volume.Entries.Single(e => e.Path == path).Object.Runs;
  }

  private static uint ObjectOf(byte[] image, string path) {
    using var volume = new ReiserFsVolume(new MemoryStream(image));
    return volume.Entries.Single(e => e.Path == path).Object.ObjectId;
  }

  private static MemoryStream Stream(byte[] content) {
    var stream = new MemoryStream();
    stream.Write(content);
    return stream;
  }

  private static void AssertNotChanged(byte[] before) => Assert.Multiple(() => {
    AssertRefused(before, i => Format.WipeUnusedSpace(i));
    AssertRefused(before, Format.Defragment);
    AssertRefused(before, i => Format.Add(i, [ArchiveInputInfo.InMemory("new.txt", "new"u8.ToArray())]));
    AssertRefused(before, i => Format.Remove(i, ["empty.txt"]));
  });

  private static void AssertRefused(byte[] before, Action<Stream> change) {
    using var image = Stream(before);

    var error = Assert.Throws<NotSupportedException>(() => change(image));

    Assert.That(error?.Message, Does.Contain("left unchanged"));
    Assert.That(image.ToArray().AsSpan().SequenceEqual(before), "the image has changed");
  }

  private static void AssertNothingWrong(string target, Dictionary<string, string> tree, string message) {
    foreach (var path in FilesIn(target))
      Assert.That(Describe(target, path, tree.GetValueOrDefault(path, "")), Is.EqualTo(tree.GetValueOrDefault(path)), $"{path} {message}");
  }

  /// <summary>Path and content of every entry: a hash and a length, the target of a link, or that it is a folder or a device.</summary>
  private static Dictionary<string, string> Tree(string manifest) {
    using var resource = typeof(ReiserFsReferenceImageTests).Assembly.GetManifestResourceStream($"ReiserFsVectors.{manifest}.manifest")
      ?? throw new InvalidOperationException($"The manifest {manifest} is missing.");
    using var text = new StreamReader(resource);
    return text.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries)
      .Select(line => line.TrimEnd('\r').Split(' ', 3))
      .ToDictionary(p => p[2], p => $"{p[0]} {p[1]}");
  }

  /// <summary>Links are extracted as files that hold the target and devices as empty ones, so what is wanted decides how one is described.</summary>
  private static string Describe(string target, string path, string wanted) {
    using var file = File.OpenRead(Path.Combine(target, path));
    if (wanted == "node 0") return $"node {file.Length}";
    if (!wanted.StartsWith("link ", StringComparison.Ordinal)) return $"{Convert.ToHexStringLower(SHA256.HashData(file))} {file.Length}";
    using var text = new StreamReader(file, Encoding.UTF8);
    return "link " + text.ReadToEnd();
  }

  private static void AssertTree(string target, string manifest, params string[] except) {
    var tree = Tree(manifest);
    foreach (var path in except) Assert.That(tree.Remove(path), path);
    var folders = Directory.EnumerateDirectories(target, "*", SearchOption.AllDirectories)
      .Select(f => Path.GetRelativePath(target, f).Replace('\\', '/').Normalize());
    Assert.That(folders, Is.EquivalentTo(tree.Where(e => e.Value == "dir 0").Select(e => e.Key)));
    var files = tree.Where(e => e.Value != "dir 0").ToList();
    Assert.That(FilesIn(target), Is.EquivalentTo(files.Select(e => e.Key)));
    foreach (var (path, wanted) in files)
      if (File.Exists(Path.Combine(target, path)))
        Assert.That(Describe(target, path, wanted), Is.EqualTo(wanted), path);
  }

  private static List<string> FilesIn(string folder)
    => !Directory.Exists(folder) ? []
      : [.. Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(folder, f).Replace('\\', '/').Normalize())];

  private static byte[] Image(string name) {
    using var resource = typeof(ReiserFsReferenceImageTests).Assembly.GetManifestResourceStream($"ReiserFsVectors.{name}.img.gz")
      ?? throw new InvalidOperationException($"The reference image {name} is missing.");
    using var unpacked = new GZipStream(resource, CompressionMode.Decompress);
    using var image = new MemoryStream();
    unpacked.CopyTo(image);
    return image.ToArray();
  }

  private static void Extract(byte[] image, string target, params string[] files) {
    using var stream = new MemoryStream(image);
    Format.Extract(stream, target, null, files.Length == 0 ? null : files);
  }

  private ArchiveTestResult Verdict(byte[] image) {
    var path = Path.Combine(this._folder, "image.reiserfs");
    File.WriteAllBytes(path, image);
    return ArchiveOperations.TestDetailed(path, null);
  }
}
