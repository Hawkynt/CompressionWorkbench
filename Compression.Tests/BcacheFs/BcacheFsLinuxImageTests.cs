using System.Collections.Concurrent;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Compression.Lib;
using Compression.Registry;
using FileSystem.BcacheFs;

namespace Compression.Tests.BcacheFs;

/// <summary>
/// Volumes Linux 6.8 and 6.16 wrote, whole, damaged and changed, against what those kernels
/// themselves read from them; see <c>ReferenceVectors/README.md</c>.
/// </summary>
[TestFixture]
public sealed class BcacheFsLinuxImageTests {
  /// <summary>Volumes that were unmounted.</summary>
  private static readonly string[] Clean = [
    "linux-6.16-tree", "linux-6.16-compressed", "linux-6.16-casefold", "linux-6.16-snapshots", "linux-6.8-snapshots", "linux-6.8-plain",
  ];
  private const string Journal = "linux-6.16-journal";
  private const string Plain = "linux-6.8-plain";
  private static readonly string[] Volumes = [.. Clean, Journal];
  private static readonly BcacheFsFormatDescriptor Format = new();
  private static readonly ConcurrentDictionary<string, byte[]> Packed = new();

  private string _folder = null!;

  [SetUp]
  public void SetUp() {
    this._folder = Path.Combine(Path.GetTempPath(), "cwb_bcachefs_linux_" + Guid.NewGuid().ToString("N"));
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
      Assert.That(File.ReadAllText(Path.Combine(this.Target, "metadata.ini")), Does.Contain("parse_status=ok"));
      Assert.That(this.Verdict(Image(name)), Is.EqualTo(ArchiveTestResult.Ok));
    });
  }

  [TestCase("linux-6.16-snapshots")]
  [TestCase("linux-6.8-snapshots")]
  public void ASnapshot_KeepsWhatTheSubvolumeChangedLater(string name) {
    using var reader = new BcacheFsReader(new MemoryStream(Image(name)));
    string Text(string path) {
      var content = new MemoryStream();
      reader.ExtractTo(reader.Entries.Single(e => e.Name == path), content);
      return Encoding.UTF8.GetString(content.ToArray());
    }

    Assert.Multiple(() => {
      Assert.That(reader.Subvolumes, Is.EqualTo(4));
      Assert.That(Text("sub/in-sub.txt"), Is.EqualTo("changed\n"));
      Assert.That(Text("snap/in-sub.txt"), Has.Length.GreaterThan(1000));
      Assert.That(Text("root-snap/short.txt"), Is.EqualTo("short\n"));
      Assert.That(reader.Entries.Select(e => e.Name), Does.Not.Contain("short.txt").And.Not.Contain("snap/dir/two").And.Contain("snap/dir/one"));
    });
  }

  [TestCase("linux-6.16-tree")]
  [TestCase("linux-6.16-compressed")]
  public void AnEntry_HasTheTimeItWasGiven(string name) {
    var entries = Format.List(new MemoryStream(Image(name)), null);

    Assert.Multiple(() => {
      Assert.That(entries.Single(e => e.Name == "short.txt").LastModified, Is.EqualTo(new DateTime(2024, 2, 3, 4, 5, 6).AddTicks(1234567)));
      Assert.That(entries.Single(e => e.Name == "folder").IsDirectory);
    });
  }

  // ── damaged volumes ────────────────────────────────────────────────────

  /// <summary>Unmounting wrote everything into the trees; older entries of the journal would only lead back in time.</summary>
  [Test]
  public void AVolumeThatWasUnmounted_DoesNotNeedItsJournal(
      [ValueSource(nameof(Clean))] string name, [Values(0, 1, 2)] int part) {
    var image = Image(name);
    var entries = Journals(image);
    var (first, count) = part switch { 0 => (entries.Count - 1, 1), 1 => (entries.Count / 2, entries.Count - entries.Count / 2), _ => (0, entries.Count) };
    foreach (var (offset, length) in entries.Skip(first).Take(count)) image.AsSpan((int)offset, length).Clear();

    Extract(image, this.Target);

    AssertTree(this.Target, name);
  }

  /// <summary>Without an unmount, the journal is all there is of the newest changes.</summary>
  [Test]
  public void AJournalWithAHole_IsDamage() {
    var image = Image(Journal);
    var entries = Journals(image);
    Assert.That(entries, Has.Count.GreaterThan(3));
    var (offset, length) = entries[^2];
    image[offset + length - 9] ^= 1;

    Assert.Multiple(() => {
      Assert.Throws<InvalidDataException>(() => Extract(image, this.Target));
      Assert.That(this.Verdict(image), Is.EqualTo(ArchiveTestResult.Corrupt));
    });
  }

  [TestCase("linux-6.16-tree")]
  [TestCase("linux-6.8-snapshots")]
  public void ACutImage_FailsTheTest_AndNeverGivesAWrongFile(string name) {
    var whole = Image(name);
    var tree = Tree(name);
    Assert.Multiple(() => {
      foreach (var length in new[] { 100_000, 3_000_000, 6_000_000, whole.Length - 1 }) {
        var target = Path.Combine(this._folder, length.ToString());

        Assert.Throws<InvalidDataException>(() => Extract(whole[..length], target), $"cut to {length}");

        AssertNothingWrong(target, tree, $"cut to {length}");
      }
      AssertTree(Path.Combine(this._folder, (whole.Length - 1).ToString()), name);
      Assert.That(this.Verdict(whole[..^1]), Is.EqualTo(ArchiveTestResult.Corrupt));
    });
  }

  [TestCase(Plain)]
  [TestCase("linux-6.16-tree")]
  [TestCase("linux-6.16-compressed")]
  public void AWrongByteInAFile_CostsOnlyFilesWithThatData(string name) {
    var image = Image(name);
    using (var reader = new BcacheFsReader(new MemoryStream(image)))
      image[reader.Entries.Single(e => e.Name == "holes.bin").Extents.First(e => e.Stored?.Inline == null).FirstSector * 512 + 100] ^= 1;

    var error = Assert.Throws<InvalidDataException>(() => Extract(image, this.Target));

    Assert.Multiple(() => {
      Assert.That(error!.Message, Does.Contain("checksum"));
      AssertNothingWrong(this.Target, Tree(name), "");
      Assert.That(FilesIn(this.Target), Does.Contain("short.txt").And.Contain("empty.txt").And.Contain("link").And.Not.Contain("holes.bin"));
      Assert.That(this.Verdict(image), Is.EqualTo(ArchiveTestResult.Corrupt));
      Assert.DoesNotThrow(() => Extract(image, Path.Combine(this._folder, "one"), "short.txt"), "another file was asked for");
    });
  }

  [TestCase(BcacheFsBtreeId.Extents)]
  [TestCase(BcacheFsBtreeId.Inodes)]
  [TestCase(BcacheFsBtreeId.Dirents)]
  [TestCase(BcacheFsBtreeId.Reflink)]
  [TestCase(BcacheFsBtreeId.Snapshots)]
  [TestCase(BcacheFsBtreeId.Subvolumes)]
  [TestCase(BcacheFsBtreeId.Alloc)]
  public void ALostTree_IsNamed_AndGivesNoWrongFile(object tree) {
    var image = Image("linux-6.16-snapshots");
    var core = BcacheFsCoreVolume.Open([new MemoryStream(image)]);
    var node = BcacheFsBtreeReader.ReadTree(core, (BcacheFsBtreeId)tree).Nodes[0].PhysicalPointer.Sector;
    image[node * 512 + 100] ^= 1;

    Assert.Throws<InvalidDataException>(() => Extract(image, this.Target));

    Assert.Multiple(() => {
      AssertNothingWrong(this.Target, Tree("linux-6.16-snapshots"), "");
      Assert.That(this.Verdict(image), Is.EqualTo(ArchiveTestResult.Corrupt));
      AssertRefused(image, i => Format.WipeUnusedSpace(i));
    });
  }

  // ── changes ────────────────────────────────────────────────────────────

  [TestCaseSource(nameof(Clean))]
  public void WipingUnusedSpace_ClearsOnlyThat(string name) {
    using var image = Stream(Image(name));
    var used = Format.EnumerateExtents(image).Where(e => e.Kind != DefragBlockKind.Free).OrderBy(e => e.Offset).ToList();
    var gap = used.Zip(used.Skip(1), (a, b) => (From: a.Offset + a.Length, To: b.Offset)).MaxBy(g => g.To - g.From);
    var remnant = "FORENSIC REMNANT"u8.ToArray();
    image.Position = gap.To - remnant.Length;
    image.Write(remnant);

    var wiped = Format.WipeUnusedSpace(image);

    var after = image.ToArray();
    Extract(after, this.Target);
    var whole = Image(name);
    Assert.Multiple(() => {
      Assert.That(wiped, Is.GreaterThan(0));
      Assert.That(after.AsSpan().IndexOf(remnant), Is.EqualTo(-1), "the remnant is still there");
      foreach (var piece in used)
        Assert.That(after.AsSpan((int)piece.Offset, (int)piece.Length).SequenceEqual(whole.AsSpan((int)piece.Offset, (int)piece.Length)), piece.FileName);
      AssertTree(this.Target, name);
      Assert.That(this.Verdict(after), Is.EqualTo(ArchiveTestResult.Ok));
    });
  }

  /// <summary>A node is allocated whole and may be written on behind what it holds so far.</summary>
  [TestCaseSource(nameof(Clean))]
  public void TheWholeNodeOfEveryTree_AndEverySuperblockSlot_IsInUse(string name) {
    var image = Image(name);
    var core = BcacheFsCoreVolume.Open([new MemoryStream(image)]);
    var used = Format.EnumerateExtents(new MemoryStream(image)).Where(e => e.Kind != DefragBlockKind.Free).ToList();
    bool InUse(long sector, long sectors) {
      var (at, end) = (sector * 512, (sector + sectors) * 512);
      foreach (var piece in used.OrderBy(e => e.Offset))
        if (piece.Offset <= at && at < piece.Offset + piece.Length) at = piece.Offset + piece.Length;
      return at >= end;
    }

    Assert.Multiple(() => {
      foreach (var id in core.EffectiveRoots.Keys)
        foreach (var node in BcacheFsBtreeReader.ReadTree(core, (BcacheFsBtreeId)id).Nodes)
          Assert.That(InUse(node.PhysicalPointer.Sector, core.Superblock.BtreeNodeSectors), $"a node of tree {id}");
      foreach (var slot in core.DeviceSuperblocks[0].AdvertisedSectors)
        Assert.That(InUse(slot, 1), $"superblock at {slot}");
    });
  }

  [Test]
  public void AVolumeThatWasNotUnmounted_IsNotChanged() => AssertNotChanged(Image(Journal));

  /// <summary>Versions, names that ignore case, hard links and devices would be lost, or the edit would stop halfway.</summary>
  [TestCase("linux-6.16-tree")]
  [TestCase("linux-6.16-casefold")]
  [TestCase("linux-6.16-snapshots")]
  [TestCase("linux-6.8-snapshots")]
  public void AVolumeWithMoreThanEditsCarry_IsNotChanged(string name) {
    AssertRefused(Image(name), Format.Defragment);
    AssertRefused(Image(name), i => Format.Add(i, [ArchiveInputInfo.InMemory("new.txt", "new"u8.ToArray())]));
    AssertRefused(Image(name), i => Format.Remove(i, ["empty.txt"]));
  }

  [Test]
  public void ShrinkingAVolumeOfLinux_PassesItOnAsItIs() {
    var before = Image("linux-6.16-snapshots");
    using var output = new MemoryStream();

    Format.Shrink(new MemoryStream(before), output);

    Assert.That(output.ToArray().AsSpan().SequenceEqual(before));
  }

  [Test]
  public void EditingAPlainVolume_KeepsEverythingElse() {
    using var image = Stream(Image(Plain));
    var content = new byte[700_000];
    new Random(1).NextBytes(content);

    Format.Add(image, [ArchiveInputInfo.InMemory("added/to/big.bin", content), ArchiveInputInfo.InMemory("noise.bin", "other"u8.ToArray())]);
    Format.Remove(image, ["holes.bin", "many/file-2"]);

    var after = image.ToArray();
    Extract(after, this.Target);
    Assert.Multiple(() => {
      Assert.That(File.ReadAllBytes(Path.Combine(this.Target, "added/to/big.bin")).AsSpan().SequenceEqual(content));
      Assert.That(File.ReadAllText(Path.Combine(this.Target, "noise.bin")), Is.EqualTo("other"));
      Assert.That(this.Verdict(after), Is.EqualTo(ArchiveTestResult.Ok));
      Directory.Delete(Path.Combine(this.Target, "added"), recursive: true);
      File.Delete(Path.Combine(this.Target, "noise.bin"));
      AssertTree(this.Target, Plain, "noise.bin", "holes.bin", "many/file-2");
    });
  }

  [Test]
  public void DefragmentingAPlainVolume_ChangesNoFile([Values] DefragMode mode) {
    using var image = Stream(Image(Plain));

    Format.Defragment(image, new DefragOptions { Mode = mode, HoleSize = mode == DefragMode.CarveHole ? 1 << 20 : 0 });

    var after = image.ToArray();
    Extract(after, this.Target);
    Assert.Multiple(() => {
      AssertTree(this.Target, Plain);
      Assert.That(this.Verdict(after), Is.EqualTo(ArchiveTestResult.Ok));
    });
  }

  // ── moving runs ────────────────────────────────────────────────────────

  [TestCase(1)]
  [TestCase(3)]
  [TestCase(-1)]
  [TestCase(-3)]
  public void ARunThatMovesOntoAPartOfItself_ArrivesWhole(int buckets) {
    var run = new byte[8 * 65536];
    new Random(2).NextBytes(run);
    var image = new byte[20 * 65536];
    run.CopyTo(image, 6 * 65536);

    new BcacheFsBlockMover().MoveExtent(new MemoryStream(image), 6 * 65536, (6 + buckets) * 65536, run.Length, zeroSource: true);

    var at = (6 + buckets) * 65536;
    Assert.Multiple(() => {
      Assert.That(image.AsSpan(at, run.Length).SequenceEqual(run));
      Assert.That(image.AsSpan(0, at).ContainsAnyExcept((byte)0), Is.False, "before it");
      Assert.That(image.AsSpan(at + run.Length).ContainsAnyExcept((byte)0), Is.False, "behind it");
    });
  }

  /// <summary>Two files change places with one of them held outside the volume, then one moves again over the other's first place.</summary>
  [Test]
  public void RunsThatChangePlaces_KeepTheirOwners() {
    using var image = new MemoryStream();
    var (a, b) = (new byte[60_000], new byte[60_000]);
    new Random(3).NextBytes(a);
    new Random(4).NextBytes(b);
    Format.Create(image, [ArchiveInputInfo.InMemory("a", a), ArchiveInputInfo.InMemory("b", b)], new FormatCreateOptions());
    var (first, second) = (PlaceOf(image, "a"), PlaceOf(image, "b"));
    var length = (60_000L + 511) / 512 * 512;
    var mover = new BcacheFsBlockMover();
    mover.Init(image);
    var free = second + 40L * mover.BlockSize;

    var held = new byte[length];
    image.Position = first;
    image.ReadExactly(held);
    mover.MoveExtent(image, second, first, length);
    mover.UpdateAllocationAfterMove(image, "b", second, first, length, releaseOldSpace: true);
    image.Position = second;
    image.Write(held);
    mover.UpdateAllocationAfterMove(image, "a", first, second, length, releaseOldSpace: false);
    mover.MoveExtent(image, first, free, length);
    mover.UpdateAllocationAfterMove(image, "b", first, free, length, releaseOldSpace: true);
    mover.MoveExtent(image, second, first, length);
    mover.UpdateAllocationAfterMove(image, "a", second, first, length, releaseOldSpace: true);
    mover.Settle(image);
    mover.SettleAllocation(image);

    Extract(image.ToArray(), this.Target);
    Assert.Multiple(() => {
      Assert.That((PlaceOf(image, "a"), PlaceOf(image, "b")), Is.EqualTo((first, free)));
      Assert.That(File.ReadAllBytes(Path.Combine(this.Target, "a")).AsSpan().SequenceEqual(a), "a");
      Assert.That(File.ReadAllBytes(Path.Combine(this.Target, "b")).AsSpan().SequenceEqual(b), "b");
    });
  }

  // ── helpers ────────────────────────────────────────────────────────────

  private static long PlaceOf(Stream image, string path) {
    image.Position = 0;
    using var reader = new BcacheFsReader(image);
    return reader.Entries.Single(e => e.Name == path).Extents[0].FirstSector * 512;
  }

  /// <summary>Every whole entry of the journal, oldest first.</summary>
  private static List<(long Offset, int Length)> Journals(byte[] image)
    => [.. BcacheFsCoreVolume.Open([new MemoryStream(image)]).Journal.Sequences.SelectMany(s => s.Replicas).Select(r => (r.Sector * 512, r.RawBytes.Length))];

  private static MemoryStream Stream(byte[] content) {
    var stream = new MemoryStream(content.Length);
    stream.Write(content);
    return stream;
  }

  private static void AssertNotChanged(byte[] before) {
    AssertRefused(before, i => Format.WipeUnusedSpace(i));
    AssertRefused(before, Format.Defragment);
    AssertRefused(before, i => Format.Add(i, [ArchiveInputInfo.InMemory("new.txt", "new"u8.ToArray())]));
    AssertRefused(before, i => Format.Remove(i, ["empty.txt"]));
  }

  private static void AssertRefused(byte[] before, Action<Stream> change) {
    using var image = Stream(before);

    Assert.Throws<NotSupportedException>(() => change(image));

    Assert.That(image.ToArray().AsSpan().SequenceEqual(before), "the image has changed");
  }

  private static void AssertNothingWrong(string target, Dictionary<string, string> tree, string message) {
    foreach (var path in FilesIn(target))
      Assert.That(Describe(target, path, tree.GetValueOrDefault(path, "")), Is.EqualTo(tree.GetValueOrDefault(path)), $"{path} {message}");
  }

  /// <summary>Path and content of every entry: a hash and a length, the target of a link, or that it is a folder or a device.</summary>
  private static Dictionary<string, string> Tree(string manifest) {
    using var resource = typeof(BcacheFsLinuxImageTests).Assembly.GetManifestResourceStream($"BcacheFsVectors.{manifest}.manifest")
      ?? throw new InvalidOperationException($"The manifest {manifest} is missing.");
    using var text = new StreamReader(resource);
    return text.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries)
      .Select(line => line.TrimEnd('\r').Split(' ', 3))
      .ToDictionary(p => p[2].Normalize(), p => $"{p[0]} {p[1]}");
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

  /// <summary>Every extracted file but the three that describe the volume itself.</summary>
  private static List<string> FilesIn(string folder)
    => !Directory.Exists(folder) ? []
      : [.. Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(folder, f).Replace('\\', '/').Normalize())
        .Where(f => f is not ("metadata.ini" or "superblock.bin" or "FULL.bcachefs"))];

  private static byte[] Image(string name) {
    var packed = Packed.GetOrAdd(name, static name => {
      using var resource = typeof(BcacheFsLinuxImageTests).Assembly.GetManifestResourceStream($"BcacheFsVectors.{name}.img.gz")
        ?? throw new InvalidOperationException($"The reference image {name} is missing.");
      using var content = new MemoryStream();
      resource.CopyTo(content);
      return content.ToArray();
    });
    using var unpacked = new GZipStream(new MemoryStream(packed), CompressionMode.Decompress);
    var image = new byte[64 << 20];
    unpacked.ReadExactly(image);
    return image;
  }

  private static void Extract(byte[] image, string target, params string[] files) {
    using var stream = new MemoryStream(image);
    Format.Extract(stream, target, null, files.Length == 0 ? null : files);
  }

  private ArchiveTestResult Verdict(byte[] image) {
    var path = Path.Combine(this._folder, "image.bcachefs");
    File.WriteAllBytes(path, image);
    return ArchiveOperations.TestDetailed(path, null);
  }
}
