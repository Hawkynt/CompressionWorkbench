#pragma warning disable CS1591
using Compression.Core.Layout;
using Compression.Registry;

namespace Compression.Tests.Layout;

/// <summary>
/// A defragmented volume has to stay a volume: whatever is done to it next, no file may lose a byte.
/// </summary>
/// <remarks>
/// A defragmentation that leaves every file readable can still leave the free map or the free list
/// wrong. Nothing shows until the next file is added, and then that file is written over another.
/// </remarks>
[TestFixture]
public class DefragThenEditTests {

  private const int Steps = 8;

  [OneTimeSetUp]
  public void Register() => Compression.Lib.FormatRegistration.EnsureInitialized();

  // given a small volume, when it is changed and defragmented in turn, then every file comes back after every step
  [Test, Category("RoundTrip")]
  public void FilesSurviveEditsAfterADefragmentation(
      [Values("ExFat", "Ext1", "Fat", "Fatx", "Gemdos", "Gfs2", "Hpfs", "Human68k", "Ods1", "OpenVms", "Os9Rbf",
        "Pc98", "Qnx4", "SysV", "Ti99", "Trsdos", "Ufs", "Xenix")] string formatId,
      [Range(0, 5)] int part) {
    var format = FormatRegistry.GetById(formatId)!;
    for (var seed = part * 10; seed < (part + 1) * 10; ++seed) Exercise(format, seed);
  }

  private static void Exercise(IFormatDescriptor format, int seed) {
    var random = new Random(seed);
    var expected = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
    var history = new List<string>();
    var counter = 0;

    ArchiveInputInfo NewFile() {
      var data = new byte[random.Next(1, (seed % 3) switch { 0 => 3_000, 1 => 9_000, _ => 14_000 })];
      random.NextBytes(data);
      // Text only, so that a format that marks its end of file with a control character keeps it whole.
      for (var i = 0; i < data.Length; ++i) data[i] = (byte)(data[i] % 90 + 33);
      var name = $"F{counter++}.BIN";
      expected[name] = data;
      return ArchiveInputInfo.InMemory(name, data);
    }

    using var image = new MemoryStream();
    ((IArchiveCreatable)format).Create(image, Enumerable.Range(0, random.Next(3, 8)).Select(_ => NewFile()).ToList(),
      new FormatCreateOptions());
    history.Add($"create {expected.Count}");

    for (var step = 0; step < Steps; ++step) {
      var before = new Dictionary<string, byte[]>(expected, StringComparer.OrdinalIgnoreCase);
      image.Position = 0;
      try {
        if (step % 2 == 1) {
          var mode = (DefragMode)random.Next(Enum.GetValues<DefragMode>().Length);
          history.Add(mode.ToString());
          ((IArchiveDefragmentable)format).Defragment(image, new DefragOptions {
            Mode = mode, HoleSize = mode == DefragMode.CarveHole ? 4096 : 0,
          });
        } else if (random.Next(2) == 0) {
          history.Add("add");
          ((IArchiveModifiable)format).Add(image, Enumerable.Range(0, random.Next(1, 3)).Select(_ => NewFile()).ToList());
        } else {
          var gone = expected.Keys.Where(_ => random.Next(3) == 0).ToArray();
          if (gone.Length == 0 || gone.Length == expected.Count) continue;
          history.Add("remove " + string.Join("+", gone));
          ((IArchiveModifiable)format).Remove(image, gone);
          foreach (var name in gone) expected.Remove(name);
        }
      } catch (Exception e) when (e is IOException and not EndOfStreamException or NotSupportedException
                                    or InvalidOperationException or ArgumentException) {
        // A full volume or a layout the format cannot have may be refused; what it holds may not change.
        // An addition of several files that ends halfway keeps the ones that fitted.
        history[^1] += " (refused)";
        foreach (var name in expected.Keys.Except(before.Keys).ToList())
          if (!Read(format, image).ContainsKey(name)) expected.Remove(name);
      }

      var actual = Read(format, image);
      foreach (var (name, data) in expected) {
        var story = $"{format.Id}, seed {seed}: {string.Join(", ", history)}";
        Assert.That(actual, Does.ContainKey(name), $"{name} is gone after {story}");
        // Formats that count sectors only hand back the rest of the last one too.
        Assert.That(actual[name].AsSpan().StartsWith(data), Is.True, $"{name} has other contents after {story}");
      }
    }
  }

  private static Dictionary<string, byte[]> Read(IFormatDescriptor format, Stream image) {
    var folder = Path.Combine(Path.GetTempPath(), "cwb-defrag-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(folder);
    try {
      image.Position = 0;
      ((IArchiveFormatOperations)format).Extract(image, folder, null, null);
      return Directory.GetFiles(folder, "*", SearchOption.AllDirectories)
        .ToDictionary(f => Path.GetFileName(f), File.ReadAllBytes, StringComparer.OrdinalIgnoreCase);
    } finally {
      Directory.Delete(folder, recursive: true);
    }
  }

  // given a volume an earlier version defragmented, whose free map still shows the old places, when a file is added,
  // then no file is written over
  [TestCase("SysV", 0, 2048)]
  [TestCase("Ti99", 0, 256)]
  [TestCase("Ods1", 1024, 512)]
  [TestCase("OpenVms", 1024, 16 * 512)]
  [TestCase("Qnx4", 6 * 512, 512)]
  [Category("EdgeCase")]
  public void AFreeMapThatMissedTheMoves_IsNotAllocatedFrom(string formatId, int mapOffset, int mapLength) {
    var format = FormatRegistry.GetById(formatId)!;
    using var image = Create(format, ("A.BIN", 6000), ("B.BIN", 5000), ("C.BIN", 7000), ("D.BIN", 3000));
    ((IArchiveModifiable)format).Remove(image, ["A.BIN"]);
    var map = image.ToArray().AsSpan(mapOffset, mapLength).ToArray();
    ((IArchiveDefragmentable)format).Defragment(image, new DefragOptions { Mode = DefragMode.ConsolidateAtStart });
    image.Position = mapOffset;
    image.Write(map);

    ((IArchiveModifiable)format).Add(image, [ArchiveInputInfo.InMemory("E.BIN", Payload("E.BIN", 5500))]);

    AssertHolds(format, image, ("B.BIN", 5000), ("C.BIN", 7000), ("D.BIN", 3000), ("E.BIN", 5500));
  }

  // given a volume with a gap, when it is defragmented, then its map shows as taken what the files and the
  // structure hold, and the rest as free
  [TestCase("Ti99", 0x38, 256)]
  [TestCase("Ods1", 1024, 512)]
  [TestCase("OpenVms", 1024, 512)]
  [TestCase("Qnx4", 6 * 512, 512)]
  [TestCase("Trsdos", 17 * 18 * 256, 5 * 256)]
  [Category("EdgeCase")]
  public void TheFreeMapMatchesTheFilesAfterADefragmentation(string formatId, int mapOffset, int unit) {
    var format = FormatRegistry.GetById(formatId)!;
    (string, int)[] files = [("A.BIN", 2000), ("B.BIN", 9000), ("C.BIN", 7000), ("D.BIN", 3000)];
    using var image = formatId == "Trsdos" ? CreateTrsdos(files) : Create(format, files);
    ((IArchiveModifiable)format).Remove(image, ["B.BIN"]);
    ((IArchiveDefragmentable)format).Defragment(image, new DefragOptions { Mode = DefragMode.ConsolidateAtStart });

    var held = ((IFilesystemExtentMap)format).EnumerateExtents(image)
      .Where(e => e.Kind != DefragBlockKind.Free)
      .SelectMany(e => Enumerable.Range((int)(e.Offset / unit), (int)((e.Offset + e.Length + unit - 1) / unit - e.Offset / unit)))
      .Distinct().Order().ToArray();
    var bytes = image.ToArray();
    var taken = Enumerable.Range(0, bytes.Length / unit)
      .Where(i => (bytes[mapOffset + i / 8] & 1 << (i & 7)) != 0).ToArray();
    Assert.That(taken, Is.EqualTo(held));
  }

  // given a file long enough to have indirect blocks, when another is added, then the long one keeps its contents
  [TestCase("SysV")]
  [TestCase("Xenix")]
  [Category("EdgeCase")]
  public void BlocksBehindAnIndirectBlockAreNotFree(string formatId) {
    var format = FormatRegistry.GetById(formatId)!;
    using var image = Create(format, ("LONG.BIN", 300_000), ("B.BIN", 2000));
    for (var i = 0; i < 4; ++i)
      ((IArchiveModifiable)format).Add(image, [ArchiveInputInfo.InMemory($"N{i}.BIN", Payload($"N{i}.BIN", 9000))]);
    AssertHolds(format, image, ("LONG.BIN", 300_000), ("B.BIN", 2000), ("N0.BIN", 9000), ("N1.BIN", 9000), ("N2.BIN", 9000), ("N3.BIN", 9000));
  }

  // given a file long enough to have indirect blocks, when it is removed, then nothing of it stays on the volume
  [TestCase("SysV")]
  [TestCase("Xenix")]
  [Category("EdgeCase")]
  public void RemovingALongFileFreesAndWipesAllOfIt(string formatId) {
    var format = FormatRegistry.GetById(formatId)!;
    using var image = Create(format, ("LONG.BIN", 300_000), ("B.BIN", 2000));
    ((IArchiveModifiable)format).Remove(image, ["LONG.BIN"]);

    var bytes = image.ToArray();
    var payload = Payload("LONG.BIN", 300_000);
    Assert.That(Enumerable.Range(0, 300_000 / 1024).Where(i => bytes.AsSpan().IndexOf(payload.AsSpan(i * 1024, 32)) >= 0), Is.Empty);
    // The room is used again.
    var length = image.Length;
    for (var i = 0; i < 10; ++i)
      ((IArchiveModifiable)format).Add(image, [ArchiveInputInfo.InMemory($"N{i}.BIN", Payload($"N{i}.BIN", 10_000))]);
    Assert.That(image.Length, Is.EqualTo(length));
    AssertHolds(format, image, [("B.BIN", 2000), .. Enumerable.Range(0, 10).Select(i => ($"N{i}.BIN", 10_000))]);
  }

  // given a superblock that claims no size or a huge one, when a file is added, then the free list stays within the image
  [TestCase("SysV", 0u)]
  [TestCase("SysV", uint.MaxValue)]
  [TestCase("Xenix", 0u)]
  [TestCase("Xenix", uint.MaxValue)]
  [Category("EdgeCase")]
  public void ARecordedSizeThatCannotBeRightDoesNotGrowTheImage(string formatId, uint size) {
    var format = FormatRegistry.GetById(formatId)!;
    using var image = Create(format, ("A.BIN", 6000), ("B.BIN", 5000));
    ((IArchiveModifiable)format).Remove(image, ["A.BIN"]);
    var length = image.Length;
    image.Position = formatId == "SysV" ? 512 + 4 : 1024 + 2;
    image.Write(BitConverter.GetBytes(size));
    image.Position = formatId == "SysV" ? 512 + 8 : 1024 + 6;
    image.Write(new byte[2]);    // an empty list, so that it is built anew
    try {
      ((IArchiveModifiable)format).Add(image, [ArchiveInputInfo.InMemory("C.BIN", Payload("C.BIN", 4000))]);
    } catch (Exception e) when (e is IOException or InvalidDataException or InvalidOperationException or NotSupportedException) { }

    Assert.That(image.Length, Is.LessThanOrEqualTo(length + 16 * 1024));
    Assert.That(((IArchiveFormatOperations)format).ExtractEntryToMemory(image, "B.BIN", null), Is.EqualTo(Payload("B.BIN", 5000)));
  }

  // given two names for one file, when one name is removed, then the other still leads to the contents
  [TestCase("SysV")]
  [TestCase("Xenix")]
  [Category("EdgeCase")]
  public void RemovingOneNameOfASharedFileKeepsTheOther(string formatId) {
    var format = FormatRegistry.GetById(formatId)!;
    using var image = new MemoryStream();
    var data = Payload("SHARED", 5000);
    if (formatId == "SysV") {
      using var writer = new FileSystem.SysV.SysVWriter(image, leaveOpen: true) { DeduplicateWithLinks = true };
      writer.AddFile("ONE.BIN", data);
      writer.AddFile("TWO.BIN", data);
      writer.Finish();
    } else {
      using var writer = new FileSystem.Xenix.XenixWriter(image, leaveOpen: true) { DeduplicateWithLinks = true };
      writer.AddFile("ONE.BIN", data);
      writer.AddFile("TWO.BIN", data);
      writer.Finish();
    }
    ((IArchiveModifiable)format).Remove(image, ["ONE.BIN"]);
    ((IArchiveModifiable)format).Add(image, [ArchiveInputInfo.InMemory("E.BIN", Payload("E.BIN", 5000))]);

    var files = Read(format, image);
    Assert.That(files.Keys, Is.EquivalentTo(new[] { "TWO.BIN", "E.BIN" }));
    Assert.That(files["TWO.BIN"], Is.EqualTo(data));
  }

  // given an OpenVMS volume that allocates in clusters of several blocks, when a file is added, then it takes free clusters
  [Test, Category("Boundary")]
  public void AnAdditionToAVolumeWithLargerClustersTakesFreeOnes() {
    var format = FormatRegistry.GetById("OpenVms")!;
    (string, int)[] files = [("A.BIN", 17 << 20), ("B.BIN", 17 << 20), ("C.BIN", 700)];
    using var image = Create(format, files);
    ((IArchiveModifiable)format).Add(image, [ArchiveInputInfo.InMemory("E.BIN", Payload("E.BIN", 600))]);
    ((IArchiveModifiable)format).Remove(image, ["C.BIN"]);
    ((IArchiveDefragmentable)format).Defragment(image, new DefragOptions { Mode = DefragMode.ConsolidateAtStart });
    ((IArchiveModifiable)format).Add(image, [ArchiveInputInfo.InMemory("F.BIN", Payload("F.BIN", 600))]);
    AssertHolds(format, image, files[0], files[1], ("E.BIN", 600), ("F.BIN", 600));
  }

  // given a TRSDOS disk, when files are added until it refuses one, then the directory track was never used for data
  [Test, Category("Boundary")]
  public void FillingATrsdosDiskLeavesItsDirectoryAlone() {
    var format = FormatRegistry.GetById("Trsdos")!;
    var files = new List<(string, int)> { ("A.BIN", 1000) };
    using var image = CreateTrsdos([.. files]);
    Assert.Throws<IOException>(() => {
      for (var i = 0; i < 100; ++i) {
        ((IArchiveModifiable)format).Add(image, [ArchiveInputInfo.InMemory($"N{i}.BIN", Payload($"N{i}.BIN", 2560))]);
        files.Add(($"N{i}.BIN", 2560));
      }
    });
    Assert.That(files, Has.Count.EqualTo(70), "139 granules are free, two for each file");
    AssertHolds(format, image, [.. files]);
  }

  // given an empty file, which still holds a block, when others are moved and the empty file is removed, then the others stay whole
  [Test, Category("EdgeCase")]
  public void TheBlockOfAnEmptyOds1FileIsNotGivenAway() {
    var format = FormatRegistry.GetById("Ods1")!;
    using var image = Create(format, ("A.BIN", 2000), ("EMPTY.BIN", 0), ("B.BIN", 5000), ("C.BIN", 3000));
    ((IArchiveModifiable)format).Remove(image, ["A.BIN"]);
    ((IArchiveDefragmentable)format).Defragment(image, new DefragOptions { Mode = DefragMode.ConsolidateAtStart });
    ((IArchiveModifiable)format).Remove(image, ["EMPTY.BIN"]);
    AssertHolds(format, image, ("B.BIN", 5000), ("C.BIN", 3000));
  }

  private static byte[] Payload(string name, int length) {
    var data = new byte[length];
    new Random(name.Sum(c => c) * 31 + length).NextBytes(data);
    for (var i = 0; i < data.Length; ++i) data[i] = (byte)(data[i] % 90 + 33);
    return data;
  }

  private static MemoryStream Create(IFormatDescriptor format, params (string Name, int Length)[] files) {
    var image = new MemoryStream();
    ((IArchiveCreatable)format).Create(image,
      files.Select(f => ArchiveInputInfo.InMemory(f.Name, Payload(f.Name, f.Length))).ToList(), new FormatCreateOptions());
    return image;
  }

  // 18 sectors to a track, so that the directory track does not start on a granule of five
  private static MemoryStream CreateTrsdos(params (string Name, int Length)[] files) {
    var writer = new FileSystem.Trsdos.TrsdosWriter();
    writer.SetGeometry(40, 18);
    foreach (var (name, length) in files) writer.AddFile(name, Payload(name, length));
    var image = new MemoryStream();
    image.Write(writer.Build());
    return image;
  }

  private static void AssertHolds(IFormatDescriptor format, Stream image, params (string Name, int Length)[] files) {
    var actual = Read(format, image);
    Assert.Multiple(() => {
      Assert.That(actual.Keys, Is.EquivalentTo(files.Select(f => f.Name)));
      foreach (var (name, length) in files)
        Assert.That(actual.TryGetValue(name, out var data) && data.AsSpan().StartsWith(Payload(name, length)), Is.True, $"{name} has other contents");
    });
  }

  // given a run that moves onto a part of itself, when a chain is relinked, then each block is named where it went
  [TestCase(2, 4)]
  [TestCase(4, 2)]
  [Category("EdgeCase")]
  public void AnOverlappingMove_RelinksEveryBlockToItsOwnDestination(int from, int to) {
    const int block = 512;
    const int count = 5;
    var mover = new RecordingMover(block);
    using var image = new MemoryStream(new byte[32 * block]);

    DefragPlannerExecutor.Execute(image, new DefragOptions(), mover,
      [new ClusterMove(from * block, to * block, count * block, "A")], image.Length);

    Assert.That(mover.Old, Is.EqualTo(Enumerable.Range(from, count).Select(b => (long)b * block)));
    Assert.That(mover.New, Is.EqualTo(Enumerable.Range(to, count).Select(b => (long)b * block)));
  }

  private sealed class RecordingMover(int block) : IFilesystemBlockMover {
    public IReadOnlyList<long> Old { get; private set; } = [];
    public IReadOnlyList<long> New { get; private set; } = [];
    public int AllocationBlockSize => block;
    public bool SupportsScatteredRelink => true;
    public void MoveExtent(Stream image, long srcOffset, long dstOffset, long length, bool zeroSource = false) { }
    public void UpdateAllocationAfterMove(Stream image, string fileName, long oldOffset, long newOffset, long length)
      => Assert.Fail("A chain is relinked as a whole.");
    public void UpdateAllocationScattered(Stream image, string fileName, IReadOnlyList<long> oldBlockOffsets,
        IReadOnlyList<long> newBlockOffsets, IReadOnlySet<long>? blocksLiveElsewhere)
      => (this.Old, this.New) = (oldBlockOffsets, newBlockOffsets);
  }
}
