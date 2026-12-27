using System.Buffers.Binary;
using Compression.Registry;
using FileSystem.Refs;

namespace Compression.Tests.Refs;

/// <summary>
/// Block clones made in place on a volume laid out as Windows lays it out
/// (<see cref="RefsVolumeFormatter"/>).
/// </summary>
[TestFixture]
public sealed class RefsInPlaceCloneTests {
  private const int Cluster = 4096;
  private string _path = null!;

  private static byte[] Pattern(int length, int seed) => Enumerable.Range(0, length).Select(i => (byte)(seed + i * 31 + i / Cluster)).ToArray();

  /// <summary>A volume in a (sparse) file holding these files.</summary>
  private FileStream Volume(params (string Name, byte[] Data)[] files) {
    var stream = new FileStream(this._path, FileMode.Create, FileAccess.ReadWrite);
    RefsVolumeFormatter.Format(stream, new RefsFormatOptions(RefsVolumeFormatter.Geometry, "CWB", new DateTime(2026, 11, 25, 12, 0, 0, DateTimeKind.Utc), 7));
    var descriptor = new RefsFormatDescriptor();
    foreach (var (name, data) in files) descriptor.Add(stream, [ArchiveInputInfo.InMemory(name, data)]);
    return stream;
  }

  private static List<ulong> Clusters(Stream volume, string name) {
    var metadata = RefsMetadataReader.Open(volume);
    var file = new RefsNamespaceReader(metadata).ReadAll().Single(f => f.Path == name);
    return file.Extents.OrderBy(static e => e.FileVcn)
      .SelectMany(e => Enumerable.Range(0, (int)e.ClusterCount).Select(i => metadata.TranslateVirtualLcn(e.VirtualLcn + (ulong)i))).ToList();
  }

  private static byte[] Read(Stream volume, string name, int length) {
    var data = new byte[length];
    var at = 0;
    foreach (var lcn in Clusters(volume, name)) {
      volume.Position = (long)lcn * Cluster;
      volume.ReadExactly(data.AsSpan(at, Cluster));
      at += Cluster;
    }
    return data;
  }

  private static (ulong Header, ulong Rows) FreeCounts(Stream volume) {
    var metadata = RefsMetadataReader.Open(volume);
    return new RefsAllocatorWriter(metadata, new RefsMetadataGraph(volume, metadata), RefsAllocatorTier.Medium, physicalAddressing: true).FreeCounts()!.Value;
  }

  private static byte[] Hash(Stream volume) {
    volume.Position = 0;
    return System.Security.Cryptography.SHA256.HashData(volume);
  }

  [SetUp]
  public void SetUp() => this._path = Path.Combine(Path.GetTempPath(), "cwb_refs_clone_" + Guid.NewGuid().ToString("N")[..8]);

  [TearDown]
  public void TearDown() => File.Delete(this._path);

  [Test, Category("HappyPath")]
  public void GivenAVolumeLaidOutAsWindowsDoes_WhenItsSchemaTableIsRead_ThenEveryDefinitionIsFound() {
    using var volume = this.Volume();
    var catalog = new RefsSchemaCatalog(RefsMetadataReader.Open(volume));
    Assert.Multiple(() => {
      Assert.That(catalog.Definitions, Has.Count.EqualTo(30), "keyed by a bare u32");
      Assert.That(catalog.TryGet(0xE0B0, out var refcount) ? refcount.KeyRulesSelector : 0, Is.EqualTo(3));
    });
  }

  [Test, Category("HappyPath")]
  public void GivenTwoFilesOfOneLength_WhenOneIsClonedOntoTheOther_ThenBothOwnTheSourceClusters() {
    const int length = 5 * Cluster;
    var source = Pattern(length, 1);
    using var volume = this.Volume(("source.bin", source), ("destination.bin", Pattern(length, 9)), ("other.bin", Pattern(length, 77)));
    var before = Clusters(volume, "source.bin");
    var former = Clusters(volume, "destination.bin");
    var free = FreeCounts(volume);

    RefsOfflineBlockCloner.CloneWholeFile(volume, "source.bin", "destination.bin");

    var metadata = RefsMetadataReader.Open(volume);
    var graph = new RefsMetadataGraph(volume, metadata);
    var refcount = new RefsBlockRefcount(metadata);
    var allocator = new RefsAllocatorWriter(metadata, graph, RefsAllocatorTier.Medium, physicalAddressing: true);
    Assert.Multiple(() => {
      Assert.That(Clusters(volume, "source.bin"), Is.EqualTo(before));
      Assert.That(Clusters(volume, "destination.bin"), Is.EqualTo(before));
      Assert.That(Read(volume, "destination.bin", length), Is.EqualTo(source));
      Assert.That(Read(volume, "other.bin", length), Is.EqualTo(Pattern(length, 77)));
      Assert.That(before.Select(lcn => refcount.TryGetPhysical(lcn, out var entry) ? entry.ReferenceCount : 0), Is.All.EqualTo(1), "the owners beyond the first");
      Assert.That(former.Any(lcn => refcount.IsSharedPhysicalRange(lcn, 1)), Is.False);
      Assert.That(allocator.AreAllocated(before, expectedAllocated: true), Is.True);
      Assert.That(allocator.AreAllocated(former, expectedAllocated: false), Is.True);
      Assert.That(FreeCounts(volume), Is.EqualTo((free.Header + 5, free.Rows + 5)), "the allocator's free counts follow");
      Assert.That(graph.FindStaleReferences(), Is.Empty, "every page-reference checksum");
    });
  }

  [Test, Category("HappyPath")]
  public void GivenAClone_WhenItsRefcountTableIsRead_ThenOneRowCountsBothOwners() {
    const int length = 3 * Cluster;
    using var volume = this.Volume(("source.bin", Pattern(length, 1)), ("destination.bin", Pattern(length, 9)));
    RefsOfflineBlockCloner.CloneWholeFile(volume, "source.bin", "destination.bin");

    var metadata = RefsMetadataReader.Open(volume);
    var row = metadata.WalkRoot(6).Single();
    var page = new RefsMetadataGraph(volume, metadata).ReadPage(row.PhysicalPageLcn);
    Assert.Multiple(() => {
      Assert.That(row.KeyOffset, Is.EqualTo(row.ValueOffset), "the key lies inside the value");
      Assert.That(row.Value, Has.Length.EqualTo(RefsBlockRefcountCodec.NormalValueSize));
      Assert.That(BinaryPrimitives.ReadUInt32LittleEndian(row.Value.AsSpan(0x18)), Is.EqualTo(3), "one more owner for each of 3 clusters");
      Assert.That(BinaryPrimitives.ReadUInt64LittleEndian(row.Value.AsSpan(0x10)), Is.EqualTo(0x0000000100000001UL));
      Assert.That(BinaryPrimitives.ReadUInt64LittleEndian(page.AsSpan(0x70)), Is.EqualTo(1), "the table's row count");
    });
  }

  [Test, Category("ErrorHandling")]
  public void GivenAClonedFile_WhenItIsClonedOverwrittenOrRemoved_ThenItIsRefusedWithTheImageUnchanged() {
    const int length = 2 * Cluster;
    using var volume = this.Volume(("source.bin", Pattern(length, 1)), ("destination.bin", Pattern(length, 9)), ("other.bin", Pattern(length, 77)));
    RefsOfflineBlockCloner.CloneWholeFile(volume, "source.bin", "destination.bin");
    var before = Hash(volume);
    var descriptor = new RefsFormatDescriptor();
    Assert.Multiple(() => {
      Assert.That(() => RefsOfflineBlockCloner.CloneWholeFile(volume, "source.bin", "destination.bin"), Throws.TypeOf<NotSupportedException>());
      Assert.That(() => RefsOfflineBlockCloner.CloneWholeFile(volume, "source.bin", "other.bin"), Throws.TypeOf<NotSupportedException>());
      Assert.That(() => descriptor.Add(volume, [ArchiveInputInfo.InMemory("destination.bin", Pattern(length, 5))]), Throws.TypeOf<NotSupportedException>());
      Assert.That(() => descriptor.Remove(volume, ["source.bin"]), Throws.TypeOf<NotSupportedException>());
      Assert.That(Hash(volume), Is.EqualTo(before));
    });
  }

  [TestCase(2 * Cluster, 3 * Cluster, TestName = "GivenFilesOfDifferentLength_WhenCloned_ThenItIsRefusedWithTheImageUnchanged")]
  [TestCase(Cluster + 1, Cluster + 1, TestName = "GivenFilesEndingInsideACluster_WhenCloned_ThenItIsRefusedWithTheImageUnchanged")]
  [Category("ErrorHandling")]
  public void Refused(int sourceLength, int destinationLength) {
    using var volume = this.Volume(("source.bin", Pattern(sourceLength, 1)), ("destination.bin", Pattern(destinationLength, 9)));
    var before = Hash(volume);
    Assert.Multiple(() => {
      Assert.That(() => RefsOfflineBlockCloner.CloneWholeFile(volume, "source.bin", "destination.bin"), Throws.TypeOf<NotSupportedException>());
      Assert.That(Hash(volume), Is.EqualTo(before));
    });
  }
}
