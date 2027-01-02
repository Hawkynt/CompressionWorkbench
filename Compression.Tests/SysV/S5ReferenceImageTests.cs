using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Compression.Lib;
using Compression.Registry;
using FileSystem.Coherent;
using FileSystem.SysV;
using FileSystem.UnixV7;
using FileSystem.Xenix;

namespace Compression.Tests.SysV;

/// <summary>
/// Volumes of System V, Xenix, Coherent and UNIX V7, whole, damaged and changed, against what the Linux kernel read
/// from them; see <c>ReferenceVectors/README.md</c>.
/// </summary>
[TestFixture]
public sealed class S5ReferenceImageTests {
  private static readonly string[] Volumes = ["sysv-r4", "sysv-r4-2k", "sysv-r4-be", "sysv-r2", "xenix", "coherent", "v7", "v7-le"];

  /// <summary>Volumes this library wrote, three of them with the superblock of an earlier version.</summary>
  private static readonly string[] OwnVolumes = ["sysv-r4-512", "sysv-earlier", "xenix-earlier", "coherent-earlier"];

  private static readonly string[] AllVolumes = [.. Volumes, .. OwnVolumes];

  private string _folder = null!;

  [SetUp]
  public void SetUp() {
    this._folder = Path.Combine(Path.GetTempPath(), "cwb_s5_ref_" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(this._folder);
  }

  [TearDown]
  public void TearDown() => Directory.Delete(this._folder, recursive: true);

  private string Target => Path.Combine(this._folder, "out");

  // ── whole volumes ──────────────────────────────────────────────────────

  [TestCaseSource(nameof(AllVolumes))]
  public void EveryEntry_IsReadAsTheKernelReadsIt(string name) {
    Extract(Image(name), this.Target);

    Assert.Multiple(() => {
      AssertTree(this.Target, name);
      Assert.That(this.Verdict(Image(name)), Is.EqualTo(ArchiveTestResult.Ok));
    });
  }

  [Test]
  public void AnEntry_HasTheTimeOfItsLastChange() {
    var entries = Formats[0].List(new MemoryStream(Image("sysv-r4")), null);

    Assert.That(entries.Single(e => e.Name == "short.txt").LastModified, Is.EqualTo(new DateTime(2027, 1, 1)).Within(TimeSpan.FromDays(2)));
  }

  [TestCase(9)]
  [TestCase(15)]
  [TestCase(18)]
  public void AVolumeBehindABootTrack_IsReadAndChanged_AndWhatIsAroundItStays(int kib) {
    var boot = new byte[kib * 1024];
    boot.AsSpan().Fill(0xB0);
    byte[] whole = [.. boot, .. Image("sysv-r4-512"), .. boot];
    using var image = Stream(whole);

    Extract(whole, Path.Combine(this._folder, "before"));
    ((IArchiveModifiable)Formats[0]).Add(image, [ArchiveInputInfo.InMemory("new.txt", new byte[20_000])]);
    ((IArchiveDefragmentable)Formats[0]).Defragment(image);
    ((IWipeEmpty)Formats[0]).WipeUnusedSpace(image);

    var after = image.ToArray();
    Extract(after, this.Target);
    Assert.Multiple(() => {
      AssertTree(Path.Combine(this._folder, "before"), "sysv-r4-512");
      Assert.That(new FileInfo(Path.Combine(this.Target, "new.txt")).Length, Is.EqualTo(20_000));
      File.Delete(Path.Combine(this.Target, "new.txt"));
      AssertTree(this.Target, "sysv-r4-512");
      Assert.That(after, Has.Length.EqualTo(whole.Length));
      Assert.That(after.AsSpan(0, boot.Length).SequenceEqual(boot), "the boot track has changed");
      Assert.That(after.AsSpan(after.Length - boot.Length).SequenceEqual(boot), "what follows the volume has changed");
      Assert.That(IsListExact(after));
    });
  }

  // ── volumes with the superblock of an earlier version ──────────────────

  [Test]
  public void AnyChangeToAnEarlierVolume_GivesItARealSuperblock([Values("sysv-earlier", "xenix-earlier", "coherent-earlier")] string name, [Values("add", "wipe")] string change) {
    var format = Format(Image(name));
    using var image = Stream(Image(name));
    Assert.That(IsListExact(image.ToArray()), Is.False);

    if (change == "add") ((IArchiveModifiable)format).Add(image, [ArchiveInputInfo.InMemory("new.txt", new byte[9000])]);
    else ((IWipeEmpty)format).WipeUnusedSpace(image);

    var after = image.ToArray();
    Extract(after, this.Target);
    Assert.Multiple(() => {
      if (change == "add") File.Delete(Path.Combine(this.Target, "new.txt"));
      AssertTree(this.Target, name);
      Assert.That(IsListExact(after));
      using var tree = Tree(after);
      Assert.That(tree.Geometry.IsLegacy, Is.False);
      Assert.That(tree.Geometry.End, Is.EqualTo(after.Length));
    });
  }

  /// <summary>Earlier versions cleared the blocks that hold the free list when they wiped a volume.</summary>
  [TestCaseSource(nameof(Volumes))]
  public void AVolumeWhoseFreeListWasCleared_IsReadWhole_AndRepairedByTheNextChange(string name) {
    var image = Image(name);
    var format = Format(image);
    foreach (var chunk in ((IFilesystemExtentMap)format).EnumerateExtents(new MemoryStream(image)).Where(e => e.FileName == "free list"))
      image.AsSpan((int)chunk.Offset, (int)chunk.Length).Clear();
    Assert.That(IsListExact(image), Is.False);
    using var changed = Stream(image);

    ((IArchiveModifiable)format).Remove(changed, ["short.txt"]);

    Extract(changed.ToArray(), this.Target);
    AssertTree(this.Target, name, "short.txt");
    Assert.That(IsListExact(changed.ToArray()));
  }

  // ── damaged volumes ────────────────────────────────────────────────────

  [TestCaseSource(nameof(Volumes))]
  public void ACutImage_FailsTheTest_AndNeverGivesAWrongFile(string name) {
    var whole = Image(name);
    var tree = Tree(name);
    Assert.Multiple(() => {
      foreach (var length in new[] { 200_000, 700_000, 1_500_000, whole.Length - 1 }) {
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
      Assert.That(FilesIn(this.Target), Does.Contain("noise.bin").And.Contain("many/file-nr-1").And.Not.Contain("pieces.bin"));
      Assert.That(this.Verdict(image), Is.EqualTo(ArchiveTestResult.Corrupt));
    });
  }

  [Test]
  public void AskingForAWholeFile_IsNoErrorWhenAnotherIsDamaged() {
    var image = Image("sysv-r4");
    image[RunsOf(image, "pieces.bin")[3].Pointer] ^= 1;

    Extract(image, this.Target, "short.txt");

    Assert.That(FilesIn(this.Target), Is.EqualTo(new[] { "short.txt" }));
  }

  [Test]
  public void AListThatNamesABlockOfAFile_CostsThatFile_AndForbidsChanges() {
    var image = Image("sysv-r4");
    var block = RunsOf(image, "short.txt")[0].Block;
    BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(512 + 12 + 4), block);

    Assert.Throws<InvalidDataException>(() => Extract(image, this.Target));

    AssertTree(this.Target, "sysv-r4", "short.txt");
    AssertRefused(image, i => ((IArchiveModifiable)Formats[0]).Add(i, [ArchiveInputInfo.InMemory("new.txt", [1])]));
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
      Assert.That(IsListExact(after), "the free list is gone");
      AssertTree(this.Target, name);
    });
  }

  [Test]
  public void DefragmentingAVolume_MovesBlocks_AndNothingElse(
      [ValueSource(nameof(Volumes))] string name, [Values(DefragMode.ConsolidateAtStart, DefragMode.ConsolidateAtEnd)] DefragMode mode) {
    var format = Format(Image(name));
    using var image = Stream(Image(name));
    var pieces = PiecesOf(image.ToArray(), "pieces.bin");

    ((IArchiveDefragmentable)format).Defragment(image, new DefragOptions { Mode = mode });

    var after = image.ToArray();
    Extract(after, this.Target);
    Assert.Multiple(() => {
      AssertTree(this.Target, name);
      Assert.That(NodeOf(after, "hard.bin"), Is.EqualTo(NodeOf(after, "noise.bin")), "one file under two names");
      Assert.That(PiecesOf(after, "pieces.bin"), Is.LessThan(pieces));
      Assert.That(this.Verdict(after), Is.EqualTo(ArchiveTestResult.Ok));
      Assert.That(IsListExact(after));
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
      Assert.That(IsListExact(after));
      Directory.Delete(Path.Combine(this.Target, "added"), recursive: true);
      File.Delete(Path.Combine(this.Target, "noise.bin"));
      AssertTree(this.Target, name, "noise.bin");
    });
  }

  [TestCaseSource(nameof(Volumes))]
  public void RemovingNames_KeepsFilesThatHaveAnother(string name) {
    var format = (IArchiveModifiable)Format(Image(name));
    using var image = Stream(Image(name));

    format.Remove(image, ["noise.bin", "disk", "link", "many/file-nr-1", "empty"]);

    var after = image.ToArray();
    Extract(after, this.Target);
    Assert.Multiple(() => {
      AssertTree(this.Target, name, "noise.bin", "disk", "link", "many/file-nr-1", "empty");
      Assert.That(this.Verdict(after), Is.EqualTo(ArchiveTestResult.Ok));
      Assert.That(IsListExact(after));
    });
  }

  [Test]
  public void ADamagedVolume_IsNotChanged([Values("sysv-r4", "sysv-r4-be", "xenix", "coherent", "v7")] string name) {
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

  [Test]
  public void ShrinkingAVolumeOfAnotherMaker_PassesItOnAsItIs([Values("sysv-r4", "sysv-r4-be", "xenix", "coherent", "v7")] string name) {
    var before = Image(name);
    using var output = new MemoryStream();

    ((IArchiveShrinkable)Format(before)).Shrink(new MemoryStream(before), output);

    Assert.That(output.ToArray().AsSpan().SequenceEqual(before));
  }

  // ── volumes of this library ────────────────────────────────────────────

  private static readonly IArchiveFormatOperations[] Formats = [new SysVFormatDescriptor(), new XenixFormatDescriptor(), new CoherentFormatDescriptor(), new UnixV7FormatDescriptor()];

  private static MemoryStream Create(IArchiveFormatOperations format, params (string Name, byte[] Data)[] files) {
    var image = new MemoryStream();
    ((IArchiveCreatable)format).Create(image, [.. files.Select(f => ArchiveInputInfo.InMemory(f.Name, f.Data))], new());
    return image;
  }

  [TestCaseSource(nameof(Formats))]
  public void ALongFile_ABigFolder_AndManyInodes_AreWhole(IArchiveFormatOperations format) {
    var content = new byte[1_000_000];
    new Random(2).NextBytes(content);
    (string, byte[])[] files = [("long.bin", content), .. Enumerable.Range(0, 1500).Select(i => ($"folder/{i}", new[] { (byte)i }))];
    using var image = Create(format, files);

    Assert.Multiple(() => {
      Assert.That(this.Verdict(image.ToArray()), Is.EqualTo(ArchiveTestResult.Ok));
      Assert.That(IsListExact(image.ToArray()));
      Assert.That(format.List(image, null), Has.Count.EqualTo(1502));
      Assert.That(format.ExtractEntryToMemory(image, "long.bin", null).AsSpan().SequenceEqual(content));
    });
  }

  /// <summary>The places of the fields, in numbers and not in those of the writer.</summary>
  [Test]
  public void ANewVolume_HasTheSuperblockOfItsSystem([Values] bool xenix) {
    using var image = Create(Formats[xenix ? 1 : 0], ("a.bin", new byte[3000]));
    var bytes = image.ToArray();
    var at = xenix ? 1024 : 512;
    uint U32(int offset) => BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(at + offset));
    ushort U16(int offset) => BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(at + offset));
    // Boot block, superblock, 16 inodes, the root folder and three blocks of the file are taken.
    var free = bytes.Length / 1024 - 7;

    Assert.Multiple(() => {
      Assert.That(U16(0), Is.EqualTo(3), "first block for files");
      Assert.That(U32(xenix ? 2 : 4), Is.EqualTo(bytes.Length / 1024), "blocks");
      Assert.That(U16(xenix ? 6 : 8), Is.EqualTo(free + 1), "listed blocks, with the end of the list");
      Assert.That(U32(xenix ? 8 : 12), Is.Zero, "the end of the list");
      Assert.That(U32((xenix ? 8 : 12) + free * 4), Is.EqualTo(7), "the next block to take");
      Assert.That(U16(xenix ? 408 : 212), Is.EqualTo(13), "listed inodes");
      Assert.That(U32(xenix ? 614 : 420), Is.EqualTo(DateTimeOffset.UtcNow.ToUnixTimeSeconds()).Within(600), "time");
      Assert.That(U32(xenix ? 618 : 432), Is.EqualTo(free), "free blocks");
      Assert.That(U16(xenix ? 622 : 436), Is.EqualTo(13), "free inodes");
      Assert.That(U32(xenix ? 1020 : 508), Is.EqualTo(2), "blocks of 1024 bytes");
      if (!xenix) Assert.That(U32(500), Is.EqualTo(0x7C269D38 - U32(420)), "unmounted");
    });
  }

  /// <summary>The same for the systems of the PDP-11, whose 32-bit numbers have the high half first.</summary>
  [Test]
  public void ANewVolume_HasTheSuperblockOfItsPdpSystem([Values] bool coherent) {
    using var image = Create(Formats[coherent ? 2 : 3], ("a.bin", new byte[6000]));
    var bytes = image.ToArray();
    ushort U16(int offset) => BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(512 + offset));
    uint U32(int offset) => (uint)U16(offset) << 16 | U16(offset + 2);
    var (inodes, time, total) = coherent ? (264, 470, 474) : (208, 414, 418);
    var blocks = bytes.Length / 512;
    // What is taken: boot block, superblock, the inodes, the root folder, twelve blocks of the file and one of pointers.
    var free = blocks - U16(0) - 14;

    Assert.Multiple(() => {
      Assert.That(bytes.AsSpan(0, 512).ContainsAnyExcept((byte)0), Is.False, "the boot block is empty");
      Assert.That(U32(2), Is.EqualTo(blocks), "blocks");
      Assert.That(U32(time), Is.EqualTo(DateTimeOffset.UtcNow.ToUnixTimeSeconds()).Within(600), "time");
      Assert.That(U32(total), Is.EqualTo(free), "free blocks");
      Assert.That(U16(total + 4), Is.EqualTo((U16(0) - 2) * 8 - 3), "free inodes");
      // V7 starts with none listed, and the system searches the table.
      Assert.That(U16(inodes), Is.EqualTo(coherent ? U16(total + 4) : 0), "listed inodes");
      Assert.That(IsListExact(bytes));
      if (coherent) Assert.That(Encoding.ASCII.GetString(bytes, 512 + 484, 12), Is.EqualTo("nonamenopack"));
    });
  }

  /// <summary>Pointer blocks hold four bytes per number in the order of a PDP-11: 128, not 170 of three bytes.</summary>
  [Test]
  public void APointerBlock_HoldsNumbersOfFourBytes([Values("coherent", "v7")] string name) {
    var image = Image(name);
    var run = RunsOf(image, "noise.bin").First(r => r.PointerSize == 4);
    var number = image.AsSpan((int)run.Pointer, 4);

    Assert.That((uint)BinaryPrimitives.ReadUInt16LittleEndian(number) << 16 | BinaryPrimitives.ReadUInt16LittleEndian(number[2..]), Is.EqualTo(run.Block));
  }

  /// <summary>Volumes of Coherent have their superblock in block 1 only, and seldom the names mkfs gives.</summary>
  [Test]
  public void ACoherentVolumeWithNamesOfItsOwn_IsRead() {
    var image = Image("coherent");
    "disk1 v4.2\0\0"u8.CopyTo(image.AsSpan(996));
    image.AsSpan(0, 512).Fill(0xEB);
    var format = Formats[2];

    format.Extract(new MemoryStream(image), this.Target, null, null);

    AssertTree(this.Target, "coherent");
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

  /// <summary>System V and Xenix have a magic number and Coherent has names. V7 has nothing of the kind, so it is what is left.</summary>
  private static S5Family FamilyOf(byte[] image) {
    var start = image.AsSpan(0, 20 * 1024);
    if (start.Slice(2040, 4).SequenceEqual(new byte[] { 0x44, 0x55, 0x2B, 0 })) return S5Family.Xenix;
    if (start.IndexOf(new byte[] { 0x20, 0x7E, 0x18, 0xFD }) >= 0 || start.IndexOf(new byte[] { 0xFD, 0x18, 0x7E, 0x20 }) >= 0) return S5Family.SystemV;
    return start.Slice(996, 12).SequenceEqual("nonamenopack"u8) ? S5Family.Coherent : S5Family.V7;
  }

  private static IArchiveFormatOperations Format(byte[] image) => Formats[(int)FamilyOf(image)];

  private static S5Tree Tree(byte[] image) => new(new MemoryStream(image), FamilyOf(image));

  /// <summary>Whether the free list and the totals name just what nothing else has.</summary>
  private static bool IsListExact(byte[] image) {
    using var tree = Tree(image);
    return tree.IsListExact;
  }

  private static IReadOnlyList<S5Run> RunsOf(byte[] image, string path) {
    using var tree = Tree(image);
    return tree.Entries.Single(e => e.Path == path).Node.Runs;
  }

  /// <summary>Pieces on the volume. A gap in the file makes none.</summary>
  private static int PiecesOf(byte[] image, string path) {
    var runs = RunsOf(image, path);
    return 1 + runs.Zip(runs.Skip(1)).Count(p => p.First.Block + p.First.Count != p.Second.Block);
  }

  private static uint NodeOf(byte[] image, string path) {
    using var tree = Tree(image);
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
    using var resource = typeof(S5ReferenceImageTests).Assembly.GetManifestResourceStream($"SysVVectors.{manifest}.manifest")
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
    using var resource = typeof(S5ReferenceImageTests).Assembly.GetManifestResourceStream($"SysVVectors.{name}.img.gz")
      ?? throw new InvalidOperationException($"The reference image {name} is missing.");
    using var unpacked = new GZipStream(resource, CompressionMode.Decompress);
    using var image = new MemoryStream();
    unpacked.CopyTo(image);
    return image.ToArray();
  }

  private static void Extract(byte[] image, string target, params string[] files) {
    using var stream = new MemoryStream(image);
    Format(image).Extract(stream, target, null, files.Length == 0 ? null : files);
  }

  private ArchiveTestResult Verdict(byte[] image) {
    var path = Path.Combine(this._folder, "image" + ((IFormatDescriptor)Format(image)).DefaultExtension);
    File.WriteAllBytes(path, image);
    return ArchiveOperations.TestDetailed(path, null);
  }
}
