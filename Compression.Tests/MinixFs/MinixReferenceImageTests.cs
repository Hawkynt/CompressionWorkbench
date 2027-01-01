using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Compression.Lib;
using Compression.Registry;
using FileSystem.MinixFs;
using FileSystem.MinixV1;
using FileSystem.MinixV2;

namespace Compression.Tests.MinixFs;

/// <summary>
/// Volumes the Linux kernel wrote, whole, damaged and changed, against what the kernel itself
/// read from them; see <c>ReferenceVectors/README.md</c>.
/// </summary>
[TestFixture]
public sealed class MinixReferenceImageTests {
  private static readonly string[] Volumes = ["v1", "v1-30", "v2", "v2-30", "v3", "v3-4k", "mounted"];

  private string _folder = null!;

  [SetUp]
  public void SetUp() {
    this._folder = Path.Combine(Path.GetTempPath(), "cwb_minix_ref_" + Guid.NewGuid().ToString("N"));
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
  public void AnEntry_HasTheTimeOfItsLastChange() {
    var entries = Format(Image("v1")).List(new MemoryStream(Image("v1")), null);

    Assert.That(entries.Single(e => e.Name == "short.txt").LastModified, Is.EqualTo(new DateTime(2027, 1, 1)).Within(TimeSpan.FromDays(2)));
  }

  [Test]
  public void TheMountedDriver_ReadsBlocksOf4KiB_AndVolumesWithDevices([Values("v2-30", "v3-4k")] string name) {
    FormatRegistration.EnsureInitialized();
    using var image = new MemoryStream(Image(name));

    using var session = FormatRegistry.OpenFilesystem("MinixFs", image, new FilesystemOpenOptions(ReadOnly: true, LeaveOpen: true));

    var id = session.Lookup(session.RootNodeId, "pieces.bin");
    using var file = session.OpenFile(id!.Value, FileAccess.Read);
    var content = new byte[file.Length];
    file.Read(0, content);
    Assert.That($"{Convert.ToHexStringLower(SHA256.HashData(content))} {content.Length}", Is.EqualTo(Tree(name)["pieces.bin"]));
  }

  // ── damaged volumes ────────────────────────────────────────────────────

  [TestCase("v1")]
  [TestCase("v2")]
  [TestCase("v3")]
  public void ACutImage_FailsTheTest_AndNeverGivesAWrongFile(string name) {
    var whole = Image(name);
    var tree = Tree(name);
    Assert.Multiple(() => {
      foreach (var length in new[] { 600_000, 1_000_000, 1_500_000, whole.Length - 1 }) {
        var target = Path.Combine(this._folder, length.ToString());

        Assert.Throws<InvalidDataException>(() => Extract(whole[..length], target), $"cut to {length}");

        AssertNothingWrong(target, tree, $"cut to {length}");
      }
      AssertTree(Path.Combine(this._folder, (whole.Length - 1).ToString()), name);
      Assert.That(this.Verdict(whole[..^1]), Is.EqualTo(ArchiveTestResult.Corrupt));
    });
  }

  [TestCaseSource(nameof(Volumes))]
  public void AWrongPointer_CostsOnlyItsFile(string name) {
    var image = Image(name);
    var run = RunsOf(image, "pieces.bin")[3];
    image[run.Pointer] ^= 1;

    var error = Assert.Throws<InvalidDataException>(() => Extract(image, this.Target));

    Assert.Multiple(() => {
      Assert.That(error!.Message, Does.Contain("damaged"));
      AssertNothingWrong(this.Target, Tree(name), "");
      Assert.That(FilesIn(this.Target), Does.Contain("noise.bin").And.Contain("many/file-1.txt").And.Not.Contain("pieces.bin"));
      Assert.That(this.Verdict(image), Is.EqualTo(ArchiveTestResult.Corrupt));
    });
  }

  [Test]
  public void ALostZoneBitmap_FailsTheTest_ButTheFilesAreWhole() {
    var image = Image("v2");
    image.AsSpan((int)Geometry(image).ZoneBitmapOffset, 1024).Clear();

    Assert.Throws<InvalidDataException>(() => Extract(image, this.Target));

    AssertTree(this.Target, "v2");
  }

  [Test]
  public void AFolderInsideItself_IsNamed_AndEverythingElseIsRead() {
    var image = Image("v3");
    var entry = image.AsSpan().IndexOf("deep\0"u8) - 4;
    BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(entry), 1); // the root folder

    var error = Assert.Throws<InvalidDataException>(() => Extract(image, this.Target));

    Assert.Multiple(() => {
      Assert.That(error!.Message, Does.Contain("damaged"));
      AssertNothingWrong(this.Target, Tree("v3"), "");
      Assert.That(FilesIn(this.Target), Does.Contain("many/file-1.txt"));
    });
  }

  [Test]
  public void AskingForAWholeFile_IsNoErrorWhenAnotherIsDamaged() {
    var image = Image("v1");
    image[RunsOf(image, "pieces.bin")[3].Pointer] ^= 1;

    Extract(image, this.Target, "short.txt");

    Assert.That(FilesIn(this.Target), Is.EqualTo(new[] { "short.txt" }));
  }

  [Test]
  public void AZoneOfSeveralBlocks_IsNotTestable() {
    var image = Image("v2");
    image[1024 + 10] = 1;

    Assert.That(this.Verdict(image), Is.EqualTo(ArchiveTestResult.NotTestable));
  }

  // ── changes ────────────────────────────────────────────────────────────

  [TestCaseSource(nameof(Volumes))]
  public void WipingUnusedSpace_ClearsOnlyThat(string name) {
    var format = Format(Image(name));
    using var image = Stream(Image(name));
    var free = ((IFilesystemExtentMap)format).EnumerateExtents(image).Last(e => e.Kind == DefragBlockKind.Free);
    var remnant = "FORENSIC REMNANT"u8.ToArray();
    image.Position = free.Offset + free.Length - remnant.Length;
    image.Write(remnant);

    var wiped = ((IWipeEmpty)format).WipeUnusedSpace(image);

    var after = image.ToArray();
    Extract(after, this.Target);
    Assert.Multiple(() => {
      Assert.That(wiped, Is.GreaterThan(0));
      Assert.That(after.AsSpan().IndexOf(remnant), Is.EqualTo(-1), "the remnant is still there");
      Assert.That(after.AsSpan().IndexOf("gone.bin"u8), Is.EqualTo(-1), "the name of a deleted file is still there");
      AssertTree(this.Target, name);
    });
  }

  [Test]
  public void DefragmentingAVolume_MovesBlocks_AndNothingElse(
      [ValueSource(nameof(Volumes))] string name, [Values(DefragMode.ConsolidateAtStart, DefragMode.ConsolidateAtEnd)] DefragMode mode) {
    var format = Format(Image(name));
    using var image = Stream(Image(name));
    var pieces = RunsOf(image.ToArray(), "pieces.two").Count;

    ((IArchiveDefragmentable)format).Defragment(image, new DefragOptions { Mode = mode });

    var after = image.ToArray();
    Extract(after, this.Target);
    Assert.Multiple(() => {
      AssertTree(this.Target, name);
      Assert.That(NodeOf(after, "hard.bin"), Is.EqualTo(NodeOf(after, "noise.bin")), "one file under two names");
      Assert.That(RunsOf(after, "pieces.two"), Has.Count.LessThan(pieces));
      Assert.That(this.Verdict(after), Is.EqualTo(ArchiveTestResult.Ok));
    });
  }

  [TestCaseSource(nameof(Volumes))]
  public void AddingFiles_KeepsEverythingElse(string name) {
    var format = (IArchiveModifiable)Format(Image(name));
    using var image = Stream(Image(name));
    var content = new byte[700_000]; // far enough for pointers to pointers
    new Random(1).NextBytes(content);

    format.Add(image, [ArchiveInputInfo.InMemory("added/to/big.bin", content), ArchiveInputInfo.InMemory("noise.bin", "other"u8.ToArray())]);

    var after = image.ToArray();
    Extract(after, this.Target);
    Assert.Multiple(() => {
      Assert.That(File.ReadAllBytes(Path.Combine(this.Target, "added/to/big.bin")).AsSpan().SequenceEqual(content));
      Assert.That(File.ReadAllText(Path.Combine(this.Target, "noise.bin")), Is.EqualTo("other"));
      Assert.That(this.Verdict(after), Is.EqualTo(ArchiveTestResult.Ok));
      Directory.Delete(Path.Combine(this.Target, "added"), recursive: true);
      File.Delete(Path.Combine(this.Target, "noise.bin"));
      AssertTree(this.Target, name, "noise.bin");
    });
  }

  [TestCaseSource(nameof(Volumes))]
  public void RemovingNames_KeepsFilesThatHaveAnother(string name) {
    var format = (IArchiveModifiable)Format(Image(name));
    using var image = Stream(Image(name));

    format.Remove(image, ["noise.bin", "disk", "link", "many/file-1.txt", "empty"]);

    var after = image.ToArray();
    Extract(after, this.Target);
    Assert.Multiple(() => {
      AssertTree(this.Target, name, "noise.bin", "disk", "link", "many/file-1.txt", "empty");
      Assert.That(this.Verdict(after), Is.EqualTo(ArchiveTestResult.Ok));
    });
  }

  [Test]
  public void ADamagedVolume_IsNotChanged([Values("v1", "v2", "v3")] string name) {
    var before = Image(name);
    before[RunsOf(before, "pieces.bin")[3].Pointer] ^= 1;
    var format = Format(before);

    Assert.Multiple(() => {
      AssertRefused(before, i => ((IWipeEmpty)format).WipeUnusedSpace(i));
      AssertRefused(before, ((IArchiveDefragmentable)format).Defragment);
      AssertRefused(before, i => ((IArchiveModifiable)format).Add(i, [ArchiveInputInfo.InMemory("new.txt", "new"u8.ToArray())]));
      AssertRefused(before, i => ((IArchiveModifiable)format).Remove(i, ["short.txt"]));
    });
  }

  // The writers know neither links nor owners, so a volume that was laid out anew would be a poorer one.
  [Test]
  public void AVolumeWithoutRoom_IsNotLaidOutAnew() {
    var before = Image("v3-4k"); // 512 inodes
    var files = Enumerable.Range(0, 600).Select(i => ArchiveInputInfo.InMemory($"more/{i}", [1])).ToList();

    AssertRefused(before, i => ((IArchiveModifiable)Format(before)).Add(i, files));
  }

  [Test]
  public void ShrinkingAVolumeOfAnotherMaker_PassesItOnAsItIs([Values("v1", "v2", "v3")] string name) {
    var before = Image(name);
    using var output = new MemoryStream();

    ((IArchiveShrinkable)Format(before)).Shrink(new MemoryStream(before), output);

    Assert.That(output.ToArray().AsSpan().SequenceEqual(before));
  }

  // ── volumes of this library ────────────────────────────────────────────

  private static readonly IArchiveFormatOperations[] Formats = [new MinixV1FormatDescriptor(), new MinixV2FormatDescriptor(), new MinixFsFormatDescriptor()];

  private static MemoryStream Create(IArchiveFormatOperations format, params (string Name, byte[] Data)[] files) {
    var image = new MemoryStream();
    ((IArchiveCreatable)format).Create(image, [.. files.Select(f => ArchiveInputInfo.InMemory(f.Name, f.Data))], new());
    return image;
  }

  /// <summary>One block of the zone bitmap covers 8 MiB.</summary>
  [TestCaseSource(nameof(Formats))]
  public void AVolumeOfMoreThan8MiB_IsWhole(IArchiveFormatOperations format) {
    var content = new byte[9_000_000];
    new Random(2).NextBytes(content);
    using var image = Create(format, ("small.txt", "small"u8.ToArray()), ("big.bin", content));

    Assert.Multiple(() => {
      Assert.That(this.Verdict(image.ToArray()), Is.EqualTo(ArchiveTestResult.Ok));
      Assert.That(format.ExtractEntryToMemory(image, "big.bin", null).AsSpan().SequenceEqual(content));
    });
  }

  [TestCaseSource(nameof(Formats))]
  public void NamesAndFolders_AreKept(IArchiveFormatOperations format) {
    using var image = Create(format, ("a/größe.txt", [1]), ("b/größe.txt", [2]), ("b/fourteen-bytes", [3]));
    ((IArchiveModifiable)format).Add(image, [ArchiveInputInfo.InMemory("B/日本語", [4])]);

    var files = format.List(image, null).Where(e => !e.IsDirectory).Select(e => e.Name);

    Assert.That(files, Is.EquivalentTo(new[] { "a/größe.txt", "b/größe.txt", "b/fourteen-bytes", "B/日本語" }));
  }

  [TestCaseSource(nameof(Formats))]
  public void AFullVolume_TakesMoreFiles_AndStaysWhole(IArchiveFormatOperations format) {
    var content = new byte[300_000];
    new Random(3).NextBytes(content);
    using var image = Create(format, ("first", content));

    for (var i = 0; i < 40; ++i) ((IArchiveModifiable)format).Add(image, [ArchiveInputInfo.InMemory($"more/{i}", content.AsSpan(i, 20_000).ToArray())]);

    Assert.Multiple(() => {
      Assert.That(format.ExtractEntryToMemory(image, "first", null).AsSpan().SequenceEqual(content));
      for (var i = 0; i < 40; ++i) Assert.That(format.ExtractEntryToMemory(image, $"more/{i}", null).AsSpan().SequenceEqual(content.AsSpan(i, 20_000)), $"{i}");
      Assert.That(this.Verdict(image.ToArray()), Is.EqualTo(ArchiveTestResult.Ok));
    });
  }

  // ── helpers ────────────────────────────────────────────────────────────

  /// <summary>The descriptor that the detection takes for a volume.</summary>
  private static IArchiveFormatOperations Format(byte[] image) => Geometry(image).Version switch {
    MinixMountedVersion.V1 => Formats[0],
    MinixMountedVersion.V2 => Formats[1],
    _ => Formats[2],
  };

  private static MinixMountedGeometry Geometry(byte[] image) => MinixMountedGeometry.Parse(new MemoryStream(image));

  private static IReadOnlyList<MinixRun> RunsOf(byte[] image, string path) {
    using var tree = new MinixTree(new MemoryStream(image));
    return tree.Entries.Single(e => e.Path == path).Node.Runs;
  }

  private static uint NodeOf(byte[] image, string path) {
    using var tree = new MinixTree(new MemoryStream(image));
    return tree.Entries.Single(e => e.Path == path).Node.Inode.Number;
  }

  private static MemoryStream Stream(byte[] content) {
    var stream = new MemoryStream();
    stream.Write(content);
    return stream;
  }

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
    using var resource = typeof(MinixReferenceImageTests).Assembly.GetManifestResourceStream($"MinixVectors.{manifest}.manifest")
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
    using var resource = typeof(MinixReferenceImageTests).Assembly.GetManifestResourceStream($"MinixVectors.{name}.img.gz")
      ?? throw new InvalidOperationException($"The reference image {name} is missing.");
    using var unpacked = new GZipStream(resource, CompressionMode.Decompress);
    using var image = new MemoryStream();
    unpacked.CopyTo(image);
    return image.ToArray();
  }

  private static void Extract(byte[] image, string target, params string[] files) {
    using var stream = new MemoryStream(image);
    Format(image.Length >= 6 << 20 ? image : Pad(image)).Extract(stream, target, null, files.Length == 0 ? null : files);
  }

  /// <summary>Only to find out the version of a cut image.</summary>
  private static byte[] Pad(byte[] image) {
    Array.Resize(ref image, 6 << 20);
    return image;
  }

  private ArchiveTestResult Verdict(byte[] image) {
    var path = Path.Combine(this._folder, "image.minix");
    File.WriteAllBytes(path, image);
    return ArchiveOperations.TestDetailed(path, null);
  }
}
