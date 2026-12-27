using System.Buffers.Binary;
using FileSystem.Refs;

namespace Compression.Tests.Refs;

/// <summary>
/// The ReFS formatter: what it writes is read back by this repository's reader and editors, and,
/// where CWB_REFS_EMPTY_DIR names a directory holding the empty volume Windows Server 2022 formatted
/// (the capture workflow's empty variant, <c>refs-edits-windows-2022/empty/base.refs</c>), every
/// table row and page header matches that volume apart from the volume's own identifiers.
/// </summary>
[TestFixture]
public sealed class RefsVolumeFormatterTests {
  /// <summary>A seekable stream that keeps only the 64 KiB blocks written (zeros elsewhere), so a volume of 1 to 4 GiB costs the test host only what the formatter writes.</summary>
  private sealed class SparseStream : Stream {
    private const int Block = 65536;
    private readonly Dictionary<long, byte[]> _blocks = [];
    private long _length;
    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => true;
    public override long Length => this._length;
    public override long Position { get; set; }
    public override void Flush() { }
    public override void SetLength(long value) {
      if (value < this._length) foreach (var key in this._blocks.Keys.Where(k => k * Block >= value).ToList()) this._blocks.Remove(key);
      this._length = value;
    }
    public override long Seek(long offset, SeekOrigin origin) => this.Position = origin switch {
      SeekOrigin.Begin => offset, SeekOrigin.Current => this.Position + offset, _ => this._length + offset,
    };
    public override int Read(byte[] buffer, int offset, int count) {
      count = (int)Math.Max(0, Math.Min(count, this._length - this.Position));
      for (var done = 0; done < count;) {
        var at = this.Position + done;
        var take = (int)Math.Min(count - done, Block - at % Block);
        if (this._blocks.TryGetValue(at / Block, out var block)) block.AsSpan((int)(at % Block), take).CopyTo(buffer.AsSpan(offset + done));
        else buffer.AsSpan(offset + done, take).Clear();
        done += take;
      }
      this.Position += count;
      return count;
    }
    public override void Write(byte[] buffer, int offset, int count) {
      for (var done = 0; done < count;) {
        var at = this.Position + done;
        var take = (int)Math.Min(count - done, Block - at % Block);
        if (!this._blocks.TryGetValue(at / Block, out var block)) this._blocks[at / Block] = block = new byte[Block];
        buffer.AsSpan(offset + done, take).CopyTo(block.AsSpan((int)(at % Block)));
        done += take;
      }
      this.Position += count;
      this._length = Math.Max(this._length, this.Position);
    }
  }
  /// <summary>The partition the capture workflow formats: 1 GiB VHD less the 1 MiB partition offset.</summary>
  private const long PartitionBytes = 1072627712;

  private static SparseStream Fresh(string label = "CWB", int seed = 7) {
    var stream = new SparseStream();
    RefsVolumeFormatter.Format(stream, new RefsFormatOptions(PartitionBytes, label, new DateTime(2026, 11, 25, 12, 0, 0, DateTimeKind.Utc), seed));
    stream.Position = 0;
    return stream;
  }

  private static byte[] ReadAt(Stream stream, long offset, int count) {
    var bytes = new byte[count];
    stream.Position = offset;
    stream.ReadExactly(bytes);
    return bytes;
  }

  [Test]
  public void GivenAFreshVolume_WhenItIsOpened_ThenItsHeaderBootstrapAndChecksumsHold() {
    using var stream = Fresh();
    Assert.That(stream.Length, Is.EqualTo(PartitionBytes));
    var header = RefsVolumeHeader.TryParse(ReadAt(stream, 0, 512));
    Assert.Multiple(() => {
      Assert.That(header.Valid, Is.True);
      Assert.That(header.FsrsChecksumValid, Is.True, "boot sector checksum");
      Assert.That(header.MajorVersion, Is.EqualTo(3));
      Assert.That(header.MinorVersion, Is.EqualTo(7));
      Assert.That(header.TotalClusters, Is.EqualTo((ulong)(RefsVolumeFormatter.Geometry / 4096)));
    });
    var backup = RefsVolumeHeader.TryParse(ReadAt(stream, RefsVolumeFormatter.Geometry - 512, 512));
    Assert.That(backup.FsrsChecksumValid, Is.True, "the boot sector copy at the volume's end");
    var metadata = RefsMetadataReader.Open(stream);
    Assert.That(metadata.Roots.Count, Is.EqualTo(13));
    Assert.That(new RefsMetadataGraph(stream, metadata).FindStaleReferences(), Is.Empty, "every page-reference checksum");
  }

  [Test]
  public void GivenAFreshVolume_WhenListed_ThenItHoldsNoFiles() {
    using var stream = Fresh();
    var entries = new RefsFormatDescriptor().List(stream, null);
    Assert.That(entries.Where(static e => !e.IsDirectory && !e.Name.StartsWith("System Volume Information", StringComparison.Ordinal)
      && !e.Name.Contains("metadata.ini", StringComparison.Ordinal) && !e.Name.StartsWith("$", StringComparison.Ordinal)), Is.Empty);
  }

  [Test]
  public void GivenAFreshVolume_WhenADirectoryIsCreated_ThenItIsListed() {
    using var stream = Fresh();
    new RefsFormatDescriptor().Add(stream, [new Compression.Registry.ArchiveInputInfo("new-folder", "new-folder", true)]);
    stream.Position = 0;
    Assert.That(new RefsFormatDescriptor().List(stream, null).Any(static e => e.IsDirectory && e.Name == "new-folder"), Is.True);
    stream.Position = 0;
    var metadata = RefsMetadataReader.Open(stream);
    Assert.That(new RefsMetadataGraph(stream, metadata).FindStaleReferences(), Is.Empty);
    // The only template a fresh volume offers is System Volume Information (hidden, system, its
    // own descriptor); the new directory is a plain one with the root's descriptor.
    var rootRows = metadata.WalkTree(RefsInPlaceRename.ResolveDirectoryRoot(metadata, ""), true).ToList();
    var nameRow = rootRows.Single(static r => r.Key.Length > 4 && System.Text.Encoding.Unicode.GetString(r.Key, 4, r.Key.Length - 4) == "new-folder");
    Assert.That(BinaryPrimitives.ReadUInt32LittleEndian(nameRow.Value.AsSpan(0x40)), Is.EqualTo(0x10000000u), "attributes");
    var rootHeader = rootRows.Single(static r => r.Key.Length == 4);
    var folderHeader = metadata.WalkTree(RefsInPlaceRename.ResolveDirectoryRoot(metadata, "new-folder"), true).Single(static r => r.Key.Length == 4);
    Assert.That(folderHeader.Value.AsSpan(0x50, 8).ToArray(), Is.EqualTo(rootHeader.Value.AsSpan(0x50, 8).ToArray()), "security descriptor");
    Assert.That(BinaryPrimitives.ReadUInt32LittleEndian(folderHeader.Value.AsSpan(0x48)), Is.EqualTo(0x10000000u), "header attributes");
  }

  [Test]
  public void GivenIntegrityStreamsOn64KiBClusters_WhenFormatted_ThenItIsRefused()
    => Assert.Throws<NotSupportedException>(() => RefsVolumeFormatter.Format(new MemoryStream(), new RefsFormatOptions(RefsVolumeFormatter.Geometry, IntegrityStreams: true, ClusterSize: 65536)));

  [TestCase(512)]
  [TestCase(8192)]
  public void GivenAnotherClusterSize_WhenFormatted_ThenItIsRefused(int clusterSize)
    => Assert.Throws<NotSupportedException>(() => RefsVolumeFormatter.Format(new MemoryStream(), new RefsFormatOptions(RefsVolumeFormatter.Geometry, ClusterSize: clusterSize)));

  [TestCase(4096, false)]
  [TestCase(4096, true)]
  [TestCase(65536, false)]
  [TestCase(4096, false, 31)]
  [TestCase(4096, true, 63)]
  public void GivenAFreshVolumeOfAClusterSize_WhenDirectoriesAndFilesAreMade_ThenTheyAreReadBack(int clusterSize, bool integrity, int containers = 15) {
    using var stream = new SparseStream();
    var bytes = containers * 64L * 1024 * 1024;
    Assert.That(RefsVolumeFormatter.Geometries, Does.Contain(bytes));
    RefsVolumeFormatter.Format(stream, new RefsFormatOptions(bytes, "CWB", Seed: 5, IntegrityStreams: integrity, ClusterSize: clusterSize));
    stream.Position = 0;
    var fresh = RefsMetadataReader.Open(stream);
    Assert.Multiple(() => {
      Assert.That(fresh.ClusterSize, Is.EqualTo(clusterSize));
      Assert.That(fresh.Header.TotalClusters, Is.EqualTo((ulong)(bytes / clusterSize)));
      Assert.That(new RefsMetadataGraph(stream, fresh).FindStaleReferences(), Is.Empty, "fresh");
    });
    var descriptor = new RefsFormatDescriptor();
    var files = new Dictionary<string, byte[]> {
      ["top.txt"] = "hello"u8.ToArray(),
      ["a/b/deep.bin"] = Enumerable.Range(0, 200000).Select(static i => (byte)(i * 7)).ToArray(),
    };
    foreach (var dir in new[] { "a", "a/b" }) descriptor.Add(stream, [new Compression.Registry.ArchiveInputInfo(dir, dir, true)]);
    foreach (var (name, data) in files) descriptor.Add(stream, [Compression.Registry.ArchiveInputInfo.InMemory(name, data)]);
    stream.Position = 0;
    var metadata = RefsMetadataReader.Open(stream);
    Assert.That(new RefsMetadataGraph(stream, metadata).FindStaleReferences(), Is.Empty);
    var outDir = Path.Combine(Path.GetTempPath(), "cwb_refs_geo_" + Guid.NewGuid().ToString("N")[..8]);
    try {
      stream.Position = 0;
      descriptor.Extract(stream, outDir, null, null);
      Assert.Multiple(() => {
        foreach (var (name, data) in files)
          Assert.That(File.ReadAllBytes(Path.Combine(outDir, name.Replace('/', Path.DirectorySeparatorChar))), Is.EqualTo(data), name);
      });
    } finally {
      try { Directory.Delete(outDir, recursive: true); } catch { /* best effort */ }
    }
  }

  [Test]
  public void GivenAFreshIntegrityVolume_WhenADirectoryAndAFileAreMade_ThenBothAreIntegrityStreams() {
    using var stream = new SparseStream();
    RefsVolumeFormatter.Format(stream, new RefsFormatOptions(RefsVolumeFormatter.Geometry, "CWB", Seed: 7, IntegrityStreams: true));
    var descriptor = new RefsFormatDescriptor();
    descriptor.Add(stream, [new Compression.Registry.ArchiveInputInfo("a", "a", true)]);
    var data = Enumerable.Range(0, 9000).Select(static i => (byte)(i * 11)).ToArray();
    descriptor.Add(stream, [Compression.Registry.ArchiveInputInfo.InMemory("a/f.bin", data)]);
    stream.Position = 0;
    var metadata = RefsMetadataReader.Open(stream);
    var rootRows = metadata.WalkTree(RefsInPlaceRename.ResolveDirectoryRoot(metadata, ""), true).ToList();
    var nameRow = rootRows.Single(static r => r.Key.Length > 4 && System.Text.Encoding.Unicode.GetString(r.Key, 4, r.Key.Length - 4) == "a");
    var header = metadata.WalkTree(RefsInPlaceRename.ResolveDirectoryRoot(metadata, "a"), true).Single(static r => r.Key.Length == 4);
    var file = new RefsNamespaceReader(metadata).ReadAll().Single(static f => f.Path == "a/f.bin");
    Assert.Multiple(() => {
      Assert.That(BinaryPrimitives.ReadUInt32LittleEndian(rootRows.Single(static r => r.Key.Length == 4).Value.AsSpan(0x48)), Is.EqualTo(0x8000u), "root header");
      Assert.That(BinaryPrimitives.ReadUInt32LittleEndian(nameRow.Value.AsSpan(0x40)), Is.EqualTo(0x10008000u), "name row attributes");
      Assert.That(BinaryPrimitives.ReadUInt32LittleEndian(header.Value.AsSpan(0x48)), Is.EqualTo(0x8000u), "directory header attributes, as Windows writes them");
      Assert.That(BinaryPrimitives.ReadUInt16LittleEndian(metadata.TryReadReferencedPage(RefsInPlaceRename.ResolveDirectoryRoot(metadata, ""), true)!.AsSpan(0x66)), Is.EqualTo(1), "root table descriptor");
      Assert.That(BinaryPrimitives.ReadUInt16LittleEndian(metadata.TryReadReferencedPage(RefsInPlaceRename.ResolveDirectoryRoot(metadata, "a"), true)!.AsSpan(0x66)), Is.EqualTo(1), "directory table descriptor");
      Assert.That(file.Extents.All(static e => (e.Flags >> 16) > 0x18), Is.True, "the file's extent entries carry cluster checksums");
      Assert.That(new RefsMetadataGraph(stream, metadata).FindStaleReferences(), Is.Empty);
    });
  }

  [Test]
  public void GivenAFreshVolume_WhenDirectoriesAreCreated_ThenTheObjectTableRecordsTheHighestNumber() {
    using var stream = Fresh();
    var descriptor = new RefsFormatDescriptor();
    Assert.That(HighestObject(stream), Is.EqualTo(0x701UL), "fresh: System Volume Information");
    descriptor.Add(stream, [new Compression.Registry.ArchiveInputInfo("one", "one", true)]);
    descriptor.Add(stream, [new Compression.Registry.ArchiveInputInfo("two", "two", true)]);
    descriptor.Add(stream, [new Compression.Registry.ArchiveInputInfo("one/inner", "one/inner", true)]);
    stream.Position = 0;
    var metadata = RefsMetadataReader.Open(stream);
    var objects = metadata.WalkRoot(0).Select(static r => BinaryPrimitives.ReadUInt64LittleEndian(r.Key.AsSpan(8))).ToList();
    var graph = new RefsMetadataGraph(stream, metadata);
    var objectTable = graph.ReadPage(graph.Pages.Single(static p => p.TableId == 2).PhysicalHead);
    var objectCopy = graph.ReadPage(graph.Pages.Single(static p => p.TableId == 4).PhysicalHead);
    var links = RefsPageEditor.ReadRows(graph.ReadPage(graph.Pages.Single(static p => p.TableId == 3).PhysicalHead)).Rows
      .Select(static r => (Parent: BinaryPrimitives.ReadUInt64LittleEndian(r.Key.AsSpan(8)), Child: BinaryPrimitives.ReadUInt64LittleEndian(r.Key.AsSpan(24)))).ToList();
    Assert.Multiple(() => {
      Assert.That(objects, Does.Contain(0x702UL).And.Contain(0x703UL).And.Contain(0x704UL));
      Assert.That(HighestObject(stream), Is.EqualTo(0x704UL));
      Assert.That(links, Is.EqualTo(new[] { (0x600UL, 0x520UL), (0x600UL, 0x701UL), (0x600UL, 0x702UL), (0x600UL, 0x703UL), (0x702UL, 0x704UL) }), "parent-child rows, sorted");
      Assert.That(objectCopy.AsSpan(0x50).SequenceEqual(objectTable.AsSpan(0x50)), Is.True, "the object table's copy follows it");
      Assert.That(graph.FindStaleReferences(), Is.Empty);
    });

    static ulong HighestObject(SparseStream volume) {
      volume.Position = 0;
      var metadata = RefsMetadataReader.Open(volume);
      var page = new RefsMetadataGraph(volume, metadata).ReadPage(metadata.WalkRoot(0).First().PhysicalPageLcn);
      return BinaryPrimitives.ReadUInt64LittleEndian(page.AsSpan(0x88));
    }
  }

  [Test]
  public void GivenAFreshVolume_WhenFilesAreAdded_ThenTheyAreReadBack() {
    using var stream = Fresh();
    var descriptor = new RefsFormatDescriptor();
    var files = new Dictionary<string, byte[]> {
      ["one.txt"] = "hello ReFS"u8.ToArray(),
      ["big.bin"] = Enumerable.Range(0, 70000).Select(static i => (byte)(i * 7)).ToArray(),
      ["sub/inner.bin"] = Enumerable.Range(0, 5000).Select(static i => (byte)(i ^ 0x5A)).ToArray(),
    };
    descriptor.Add(stream, [new Compression.Registry.ArchiveInputInfo("sub", "sub", true)]);
    foreach (var (name, data) in files) descriptor.Add(stream, [Compression.Registry.ArchiveInputInfo.InMemory(name, data)]);
    stream.Position = 0;
    var metadata = RefsMetadataReader.Open(stream);
    Assert.That(new RefsMetadataGraph(stream, metadata).FindStaleReferences(), Is.Empty);
    var outDir = Path.Combine(Path.GetTempPath(), "cwb_refs_fresh_" + Guid.NewGuid().ToString("N")[..8]);
    try {
      stream.Position = 0;
      descriptor.Extract(stream, outDir, null, null);
      Assert.Multiple(() => {
        foreach (var (name, data) in files)
          Assert.That(File.ReadAllBytes(Path.Combine(outDir, name.Replace('/', Path.DirectorySeparatorChar))), Is.EqualTo(data), name);
      });
    } finally {
      try { Directory.Delete(outDir, recursive: true); } catch { /* best effort */ }
    }
  }

  [Test]
  public void GivenFilesInNestedDirectories_WhenCreated_ThenEveryFileAndDirectoryIsReadBack() {
    var files = new Dictionary<string, byte[]> {
      ["top.txt"] = "top"u8.ToArray(),
      ["a/b/c/deep.bin"] = Enumerable.Range(0, 9000).Select(static i => (byte)(i * 3)).ToArray(),
      ["a/side.bin"] = Enumerable.Range(0, 4096).Select(static i => (byte)i).ToArray(),
    };
    using var stream = new SparseStream();
    var descriptor = new RefsFormatDescriptor();
    descriptor.Create(stream,
      [.. files.Select(static f => Compression.Registry.ArchiveInputInfo.InMemory(f.Key, f.Value)),
       new Compression.Registry.ArchiveInputInfo("empty", "empty", true)],
      new Compression.Registry.FormatCreateOptions());
    stream.Position = 0;
    var entries = new RefsNamespaceReader(RefsMetadataReader.Open(stream)).ReadAll();
    Assert.That(entries.Where(static e => e.IsDirectory).Select(static e => e.Path),
      Is.SupersetOf(new[] { "a", "a/b", "a/b/c", "empty" }));
    var outDir = Path.Combine(Path.GetTempPath(), "cwb_refs_create_" + Guid.NewGuid().ToString("N")[..8]);
    try {
      stream.Position = 0;
      descriptor.Extract(stream, outDir, null, null);
      Assert.Multiple(() => {
        foreach (var (name, data) in files)
          Assert.That(File.ReadAllBytes(Path.Combine(outDir, name.Replace('/', Path.DirectorySeparatorChar))), Is.EqualTo(data), name);
      });
    } finally {
      try { Directory.Delete(outDir, recursive: true); } catch { /* best effort */ }
    }
  }

  [Test]
  public void GivenAnEmptyFile_WhenCreated_ThenItIsRefused() {
    using var stream = new SparseStream();
    Assert.Throws<NotSupportedException>(() => new RefsFormatDescriptor().Create(stream,
      [Compression.Registry.ArchiveInputInfo.InMemory("zero.bin", Array.Empty<byte>())],
      new Compression.Registry.FormatCreateOptions()));
    Assert.That(stream.Length, Is.Zero, "nothing is written");
  }

  [Test]
  public void GivenTwoInputsWithOneName_WhenCreated_ThenItIsRefused() {
    using var stream = new SparseStream();
    Assert.Throws<ArgumentException>(() => new RefsFormatDescriptor().Create(stream,
      [Compression.Registry.ArchiveInputInfo.InMemory("x.bin", [1]), Compression.Registry.ArchiveInputInfo.InMemory("X.BIN", [2])],
      new Compression.Registry.FormatCreateOptions()));
  }

  [Test]
  public void GivenTheSameSeed_WhenFormattedTwice_ThenTheVolumesAreIdentical() {
    using var a = Fresh(seed: 3);
    using var b = Fresh(seed: 3);
    Assert.That(b.Length, Is.EqualTo(a.Length));
    const int chunk = 1 << 20;
    for (long at = 0; at < a.Length; at += chunk) {
      var count = (int)Math.Min(chunk, a.Length - at);
      Assert.That(ReadAt(a, at, count).AsSpan().SequenceEqual(ReadAt(b, at, count)), Is.True, $"bytes from {at}");
    }
  }

  [Test]
  public void GivenAnotherSeed_WhenFormatted_ThenTheIdentifiersDiffer() {
    using var a = Fresh(seed: 3);
    using var b = Fresh(seed: 4);
    Assert.That(BinaryPrimitives.ReadUInt64LittleEndian(ReadAt(a, 0x38, 8)), Is.Not.EqualTo(BinaryPrimitives.ReadUInt64LittleEndian(ReadAt(b, 0x38, 8))), "serial numbers");
  }

  [TestCase(RefsVolumeFormatter.Geometry - 4096)]
  [TestCase(RefsVolumeFormatter.Geometry + 64L * 1024 * 1024)]
  [TestCase(2L * 1024 * 1024 * 1024)]
  public void GivenAnUnsupportedSize_WhenFormatted_ThenItIsRefusedWithoutWriting(long bytes) {
    using var stream = new SparseStream();
    Assert.Throws<NotSupportedException>(() => RefsVolumeFormatter.Format(stream, new RefsFormatOptions(bytes)));
    Assert.That(stream.Length, Is.Zero);
  }

  [Test]
  public void GivenALabelLongerThan32Characters_WhenFormatted_ThenItIsRejected() {
    using var stream = new SparseStream();
    Assert.Throws<ArgumentException>(() => RefsVolumeFormatter.Format(stream, new RefsFormatOptions(PartitionBytes, new string('x', 33))));
    Assert.That(stream.Length, Is.Zero);
  }

  [Category("ExternalFsInterop")]
  [TestCase("empty", false, 4096)]
  [TestCase("emptyintegrity", true, 4096)]
  [TestCase("empty64k", false, 65536)]
  [TestCase("empty2g", false, 4096)]
  [TestCase("empty4g", false, 4096)]
  public void GivenTheEmptyVolumeWindowsFormatted_WhenComparedWithOurs_ThenEveryRowAndPageHeaderMatches(string variant, bool integrity, int clusterSize) {
    var dir = Environment.GetEnvironmentVariable("CWB_REFS_EMPTY_DIR");
    var path = dir is null ? null : Path.Combine(dir, "refs-edits-windows-2022", variant, "base.refs");
    if (path is null || !File.Exists(path)) Assert.Ignore("CWB_REFS_EMPTY_DIR does not hold the empty volume Windows Server 2022 formatted.");
    using var windows = File.OpenRead(path);
    var mw = RefsMetadataReader.Open(windows);
    // Our volume with Windows' label and the time Windows last mounted it (every row's timestamp).
    var mounted = DateTime.FromFileTimeUtc(BinaryPrimitives.ReadInt64LittleEndian(
      mw.WalkTree(RefsInPlaceRename.ResolveDirectoryRoot(mw, ""), true).First(static r => r.Key.Length == 4).Value.AsSpan(0x28)));
    using var ours = new SparseStream();
    RefsVolumeFormatter.Format(ours, new RefsFormatOptions(new FileInfo(path).Length, "CWB", mounted, 1, integrity, clusterSize));
    var mo = RefsMetadataReader.Open(ours);
    var differences = new List<string>();
    void Compare(string label, RefsMetadataReader m1, RefsPageReference r1, RefsMetadataReader m2, RefsPageReference r2, bool virtualAddresses, Func<string, int, bool> ignore) {
      var a = m1.WalkTree(r1, virtualAddresses).ToDictionary(static r => Convert.ToHexString(r.Key), static r => r.Value);
      var b = m2.WalkTree(r2, virtualAddresses).ToDictionary(static r => Convert.ToHexString(r.Key), static r => r.Value);
      foreach (var key in a.Keys.Union(b.Keys)) {
        if (!a.TryGetValue(key, out var va) || !b.TryGetValue(key, out var vb)) { differences.Add($"{label} {key}: present on one side only"); continue; }
        if (va.Length != vb.Length) { differences.Add($"{label} {key}: {va.Length} vs {vb.Length} bytes"); continue; }
        for (var i = 0; i < va.Length; ++i)
          if (va[i] != vb[i] && !ignore(key, i)) { differences.Add($"{label} {key}: byte 0x{i:X}"); break; }
      }
    }
    // Object-table rows: their checksums (0x48..0x50) follow the pages' contents, which carry the
    // volume's own identifiers; past the declared trailer Windows leaves whatever its buffer held.
    // On the integrity, 2 GiB and 4 GiB volumes Windows placed the pages in their containers
    // elsewhere than on the plain 1 GiB one (our layout follows that one), so there the page
    // addresses in the object rows (0x20..0x40) and the allocators' bitmaps differ by placement
    // alone: their rows' keys and words up to 0x10 are compared, the counts and bits are not.
    var placed = variant is "emptyintegrity" or "empty2g" or "empty4g";
    bool ObjectRow(string key, int i) => i is >= 0x48 and < 0x50 || (placed && i is >= 0x20 and < 0x40) || i >= 0xD0 || (i >= 0xC8 && !key.EndsWith("0600000000000000", StringComparison.Ordinal) && !key.EndsWith("0107000000000000", StringComparison.Ordinal) && !key.EndsWith("2005000000000000", StringComparison.Ordinal));
    for (var root = 0; root < 13; ++root) {
      Compare($"root {root}", mw, mw.Roots[root], mo, mo.Roots[root], root is not (7 or 8 or 12),
        root is 0 or 5 ? ObjectRow : placed && root is 1 or 2 or 12 ? static (_, i) => i >= 0x10 : static (_, _) => false);
    }
    // The volumes captured after the first one: System Volume Information's security descriptor
    // (table 0x530, its header +0x50) names the formatting machine's own group, and Windows set
    // some times a moment after the format time (directory and record times 0x28..0x48, name-row
    // times 0x10..0x30, the volume's 0xA0); the metadata directory's file-number row for the
    // reparse index ends in whatever Windows' buffer held (0x26..).
    var later = variant != "empty";
    bool Time(string key, int i) => later && ((key.StartsWith("30", StringComparison.Ordinal) && key.Length > 8 && (i is >= 0x10 and < 0x30 || i is >= 0x28 and < 0x48)) || (key == "10000000" && i is >= 0x28 and < 0x48));
    var wo = mw.WalkRoot(0).ToDictionary(static r => BinaryPrimitives.ReadUInt64LittleEndian(r.Key.AsSpan(8)));
    var oo = mo.WalkRoot(0).ToDictionary(static r => BinaryPrimitives.ReadUInt64LittleEndian(r.Key.AsSpan(8)));
    foreach (var (oid, row) in wo) {
      if (!oo.TryGetValue(oid, out var mine)) { differences.Add($"object 0x{oid:X} missing"); continue; }
      if (later && oid == 0x530) continue;
      // The volume information's format time (0x90) is the time Windows formatted, not the one it last mounted.
      Compare($"object 0x{oid:X}", mw, RefsPageReference.Parse(row.Value.AsSpan(0x20)), mo, RefsPageReference.Parse(mine.Value.AsSpan(0x20)), true,
        oid switch {
          0x500 or 0x501 => (key, i) => key == "2005000000000000" && (i is >= 0x90 and < 0x98 || (later && i is >= 0xA0 and < 0xA8)),
          0x701 => (key, i) => Time(key, i) || (later && key == "10000000" && i is >= 0x50 and < 0x54),
          0x520 => (key, i) => Time(key, i) || (later && key.StartsWith("20000080", StringComparison.Ordinal) && i >= 0x26),
          _ => Time,
        });
    }
    Assert.That(differences, Is.Empty);
  }
}
