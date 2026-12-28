using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Compression.Registry;
using Compression.Registry.Streaming;
using Compression.Tests.Support;
using FileFormat.AndroidSparse;
using FileFormat.AndroidSuper;
using F = Compression.Lib.FormatDetector;

namespace Compression.Tests.AndroidSuper;

/// <summary>
/// Android logical partitions against images AOSP's <c>lpmake</c> and <c>lpadd</c> made: what we read
/// equals what went in, and what we write equals their images byte for byte. See
/// ReferenceVectors/README.md; the layout is docs/ANDROID-SUPER-ON-DISK.md.
/// </summary>
[TestFixture]
public sealed class AndroidSuperTests {

  private const int Geometry = 4096, GeometryCopy = 8192, Metadata = 12288, MetadataMax = 65536;
  private const string TailHash = "7b331c02e313c7599d5a90212e17e6d3cb729bd2e1c9b873c302a63c95a2f9bf";

  private static readonly AndroidSuperFormatDescriptor Descriptor = new();
  private string _dir = null!;

  [SetUp]
  public void SetUp() => this._dir = Directory.CreateTempSubdirectory("cwb_super_").FullName;

  [TearDown]
  public void TearDown() => Directory.Delete(this._dir, true);

  private static byte[] Vector(string name) => Resource($"AndroidSuperVectors.{name}.img.gz");

  private static byte[] Resource(string name) {
    using var file = typeof(AndroidSuperTests).Assembly.GetManifestResourceStream(name)
      ?? throw new FileNotFoundException(name);
    using var gzip = new GZipStream(file, CompressionMode.Decompress);
    using var result = new MemoryStream();
    gzip.CopyTo(result);
    return result.ToArray();
  }

  /// <summary>The contents make.sh gives a partition: every 4 KiB block repeats a line naming it and the block.</summary>
  private static byte[] Part(string name, int blocks) {
    var result = new byte[blocks * 4096];
    for (var block = 0; block < blocks; ++block) {
      var line = Encoding.ASCII.GetBytes($"{name} {block:D6}\n");
      for (var i = 0; i < 4096; ++i) result[block * 4096 + i] = line[i % line.Length];
    }
    return result;
  }

  private static MemoryStream Editable(byte[] image) {
    var stream = new MemoryStream();
    stream.Write(image);
    stream.Position = 0;
    return stream;
  }

  private static string[] Names(Stream image) => [.. Descriptor.List(image, null).Select(e => e.Name)];
  private static byte[] Read(Stream image, string name) => ((IArchiveFormatOperations)Descriptor).ExtractEntryToMemory(image, name, null);

  private static byte[] Create(string? ini, params (string Name, byte[] Data)[] parts) {
    var inputs = parts.Select(p => ArchiveInputInfo.InMemory(p.Name, p.Data)).ToList();
    if (ini is not null) inputs.Insert(0, ArchiveInputInfo.InMemory("metadata.ini", Encoding.UTF8.GetBytes(ini)));
    using var output = new MemoryStream();
    Descriptor.Create(output, inputs, new());
    return output.ToArray();
  }

  /// <summary>Recomputes the checksums of one metadata copy after a test changed its tables or header.</summary>
  private static void Reseal(byte[] image, int at) {
    var header = image.AsSpan(at, BinaryPrimitives.ReadInt32LittleEndian(image.AsSpan(at + 8)));
    SHA256.HashData(image.AsSpan(at + header.Length, BinaryPrimitives.ReadInt32LittleEndian(header[44..])), header[48..80]);
    header[12..44].Clear();
    SHA256.HashData(header, header[12..44]);
  }

  // ── reading ──────────────────────────────────────────────────────────

  [Test]
  public void Basic_ListsAndExtractsWhatLpmakeWasGiven() {
    using var image = new MemoryStream(Vector("basic"));
    Assert.That(Descriptor.List(image, null).Select(e => (e.Name, e.OriginalSize)).Skip(1), Is.EqualTo(new[] {
      ("system_a.img", 1228800L), ("vendor_a.img", 163840L), ("product_b.img", 0L), ("odm_a.img", 12288L),
    }));

    Descriptor.Extract(image, this._dir, null, null);
    Assert.Multiple(() => {
      Assert.That(File.ReadAllBytes(Path.Combine(this._dir, "system_a.img")), Is.EqualTo(Part("system_a", 300)));
      Assert.That(File.ReadAllBytes(Path.Combine(this._dir, "vendor_a.img")), Is.EqualTo(Part("vendor_a", 40)));
      Assert.That(File.ReadAllBytes(Path.Combine(this._dir, "odm_a.img")), Is.EqualTo(Part("odm_a", 3)));
      Assert.That(new FileInfo(Path.Combine(this._dir, "product_b.img")).Length, Is.Zero);
      Assert.That(File.ReadAllText(Path.Combine(this._dir, "metadata.ini")), Does.Contain("[group.main_a]\nmaximum_size = 3145728\n"));
    });
  }

  [Test]
  public void PartitionInTwoExtents_ReadsInOrder() {
    using var image = new MemoryStream(Vector("replaced"));
    Assert.That(Names(image), Is.EqualTo(new[] { "metadata.ini", "system_a.img", "odm_a.img", "vendor_a.img" }));
    Assert.That(Read(image, "vendor_a.img"), Is.EqualTo(Part("big", 400)));
  }

  [Test]
  public void VirtualAb_ExpandedHeaderReads() {
    using var image = new MemoryStream(Vector("virtualab"));
    Assert.That(Read(image, "system.img"), Is.EqualTo(Part("system", 20)));
    Assert.That(Encoding.UTF8.GetString(Read(image, "metadata.ini")), Does.Contain("virtual_ab = 1").And.Contain("metadata_slot_count = 3"));
  }

  [Test]
  public void SuperEmpty_ShowsItsDefinitionsAndNoContents() {
    using var image = new MemoryStream(Vector("empty"));
    Assert.That(Names(image), Is.EqualTo(new[] { "metadata.ini" }));
    Assert.That(Encoding.UTF8.GetString(Read(image, "metadata.ini")), Does.Contain("[partition.vendor_a]"));
    Assert.Throws<NotSupportedException>(() => ((IArchiveModifiable)Descriptor).Remove(Editable(Vector("empty")), ["vendor_a.img"]));
  }

  [Test]
  public void SplitSet_IsCompletedFromTheSameDirectory() {
    foreach (var name in new[] { "super_system", "super_vendor" })
      File.WriteAllBytes(Path.Combine(this._dir, name + ".img"), Vector(name));
    using var image = File.OpenRead(Path.Combine(this._dir, "super_system.img"));
    Assert.Multiple(() => {
      Assert.That(Read(image, "system.img"), Is.EqualTo(Part("system", 20)));
      Assert.That(Read(image, "vendor.img"), Is.EqualTo(Part("vendor", 300)));
      Assert.That(Convert.ToHexStringLower(SHA256.HashData(Read(image, "tail.img"))), Is.EqualTo(TailHash));
    });
  }

  [Test]
  public void SplitSet_WithoutItsOtherDevice_ExtractsTheRestAndSaysWhatIsMissing() {
    using var image = new MemoryStream(Vector("super_system"));
    var error = Assert.Throws<IOException>(() => Descriptor.Extract(image, this._dir, null, null));
    Assert.That(error!.Message, Does.Contain("'tail'").And.Contain("super_vendor.img"));
    Assert.That(File.ReadAllBytes(Path.Combine(this._dir, "system.img")), Is.EqualTo(Part("system", 20)));
    Assert.That(File.Exists(Path.Combine(this._dir, "tail.img")), Is.False);
  }

  [TestCase(Geometry, TestName = "DamagedGeometry_CopyIsUsed")]
  [TestCase(Metadata + 200, TestName = "DamagedMetadata_CopyIsUsed")]
  public void DamagedOriginal_CopyIsUsed(int damaged) {
    var bytes = Vector("basic");
    bytes[damaged] ^= 0xFF;
    using var image = new MemoryStream(bytes);
    Assert.That(Read(image, "vendor_a.img"), Is.EqualTo(Part("vendor_a", 40)));
  }

  [Test]
  public void NoIntactMetadata_IsRefused() {
    var bytes = Vector("basic");
    for (var copy = 0; copy < 4; ++copy) bytes[Metadata + copy * MetadataMax + 200] ^= 0xFF;
    Assert.Throws<InvalidDataException>(() => Descriptor.List(new MemoryStream(bytes), null));
  }

  [Test]
  public void TruncatedImage_ExtractsWhatIsThere() {
    using var image = new MemoryStream(Vector("basic")[..(6144 * 512 + 4096)]);
    var error = Assert.Throws<IOException>(() => Descriptor.Extract(image, this._dir, null, null));
    Assert.That(error!.Message, Does.Contain("'vendor_a'").And.Contain("'odm_a'"));
    Assert.That(File.ReadAllBytes(Path.Combine(this._dir, "system_a.img")), Is.EqualTo(Part("system_a", 300)));
  }

  [Test]
  public void ZeroExtentAndSlotSuffix_FollowTheDefinition() {
    // odm_a (fourth partition, third extent) becomes a slot-suffixed partition of zeros, in every copy.
    var bytes = Vector("basic");
    for (var copy = 0; copy < 4; ++copy) {
      var tables = Metadata + copy * MetadataMax + 128;
      BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(tables + 3 * 52 + 36), 3);
      var extent = bytes.AsSpan(tables + 4 * 52 + 2 * 24, 24);
      BinaryPrimitives.WriteInt32LittleEndian(extent[8..], 1);
      extent[12..].Clear();
      Reseal(bytes, Metadata + copy * MetadataMax);
    }
    using var image = new MemoryStream(bytes);
    Assert.That(Names(image)[^1], Is.EqualTo("odm_a_a.img"));
    Assert.That(Read(image, "odm_a_a.img"), Is.EqualTo(new byte[12288]));
  }

  [Test]
  public void SlotsThatDiffer_AreBothListed_AndNotEdited() {
    // In slot 1 (both copies) vendor_a shrinks to one block.
    var bytes = Vector("basic");
    foreach (var copy in new[] { 1, 3 }) {
      var at = Metadata + copy * MetadataMax;
      BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(at + 128 + 4 * 52 + 24), 8);
      Reseal(bytes, at);
    }
    using var image = Editable(bytes);
    Assert.That(Names(image)[^1], Is.EqualTo("slot1/vendor_a.img"));
    Assert.That(Names(image), Has.Length.EqualTo(6));
    Assert.That(Read(image, "slot1/vendor_a.img"), Is.EqualTo(Part("vendor_a", 1)));
    Assert.That(Read(image, "vendor_a.img"), Is.EqualTo(Part("vendor_a", 40)));
    Assert.Throws<NotSupportedException>(() => ((IArchiveModifiable)Descriptor).Remove(image, ["odm_a.img"]));
    Assert.That(image.ToArray(), Is.EqualTo(bytes));
  }

  [TestCase("basic")]
  [TestCase("empty")]
  public void ImgFile_IsRecognisedByContent(string vector) {
    var path = Path.Combine(this._dir, "some.img");
    File.WriteAllBytes(path, Vector(vector));
    Assert.That(F.Detect(path).ToString(), Is.EqualTo("AndroidSuper"));
  }

  // ── writing ──────────────────────────────────────────────────────────

  /// <summary>The parameters make.sh gives <c>basic</c>.</summary>
  private const string BasicIni = """
    [group.main_a]
    maximum_size = 3145728
    [group.main_b]
    maximum_size = 0
    [partition.system_a]
    group = main_a
    attributes = readonly
    [partition.vendor_a]
    group = main_a
    attributes = none
    [partition.product_b]
    group = main_b
    attributes = readonly
    [partition.odm_a]
    attributes = readonly
    """;

  [Test]
  public void Create_EqualsLpmake() {
    var ours = Create(BasicIni, ("odm_a.img", Part("odm_a", 3)), ("product_b.img", []), ("vendor_a.img", Part("vendor_a", 40)), ("system_a.img", Part("system_a", 300)));
    Assert.That(ours.AsSpan().SequenceEqual(Vector("basic")), Is.True);
  }

  [TestCase("basic")]
  [TestCase("room")]
  [TestCase("added")]
  [TestCase("virtualab")]
  public void ExtractedAndRecreated_IsTheSameImage(string vector) {
    var original = Vector(vector);
    using var image = new MemoryStream(original);
    var parts = Descriptor.List(image, null).Select(e => (e.Name, Read(image, e.Name))).ToArray();
    Assert.That(Create(null, parts).AsSpan().SequenceEqual(original), Is.True);
  }

  [Test]
  public void Create_PadsToABlock_AndReadsBack() {
    using var image = new MemoryStream(Create(null, ("a.img", [1, 2, 3])));
    Assert.That(Read(image, "a.img"), Is.EqualTo(new byte[] { 1, 2, 3 }.Concat(new byte[4093])));
  }

  [Test]
  public void Create_RefusesWhatCannotBeRight() {
    Assert.Multiple(() => {
      Assert.Throws<ArgumentException>(() => Create(null, (new string('n', 37) + ".img", [1])));
      Assert.Throws<ArgumentException>(() => Create(null, ("a.img", [1]), ("sub/a.img", [2])));
      Assert.Throws<ArgumentException>(() => Create("[group.g]\nmaximum_size = 4096\n[partition.a]\ngroup = g\n", ("a.img", new byte[8192])));
      Assert.Throws<ArgumentException>(() => Create("[partition.a]\ngroup = nowhere\n", ("a.img", [1])));
      Assert.Throws<ArgumentException>(() => Create("[device.super]\nsize = 2097152\n", ("a.img", new byte[2097152])));
    });
  }

  [Test]
  public void Add_EqualsLpadd() {
    using var image = Editable(Vector("room"));
    Descriptor.Add(image, [ArchiveInputInfo.InMemory("extra.img", Part("vendor_a", 40))]);
    var ours = image.ToArray();
    Assert.That(ours.AsSpan().SequenceEqual(Vector("added")), Is.True);
  }

  [Test]
  public void Replace_EqualsLpadd() {
    using var image = Editable(Vector("room"));
    Descriptor.Add(image, [ArchiveInputInfo.InMemory("vendor_a.img", Part("big", 400))]);
    Assert.That(image.ToArray().AsSpan().SequenceEqual(Vector("replaced")), Is.True);
  }

  // ── Android sparse images as inputs ──────────────────────────────────

  /// <summary>The sparse image img2simg makes; <c>AndroidSparseTests</c> compares ours with it.</summary>
  private static byte[] Sparse(byte[] raw) {
    using var output = new MemoryStream();
    new AndroidSparseFormatDescriptor().Create(output, [ArchiveInputInfo.InMemory("raw.img", raw)], new());
    return output.ToArray();
  }

  private static byte[] SparseVector(string name) => Resource($"AndroidSparseVectors.{name}.simg.gz");

  [TestCase(".img")]
  [TestCase(".simg")]
  public void Create_FromSparseImages_EqualsLpmake(string extension) {
    var ours = Create(BasicIni, ("product_b.img", []), ("system_a" + extension, Sparse(Part("system_a", 300))),
      ("vendor_a" + extension, Sparse(Part("vendor_a", 40))), ("odm_a.img", Part("odm_a", 3)));
    Assert.That(ours.AsSpan().SequenceEqual(Vector("basic")), Is.True);
  }

  [Test]
  public void Add_OfASparseImage_EqualsLpadd() {
    using var image = Editable(Vector("room"));
    Descriptor.Add(image, [ArchiveInputInfo.InMemory("extra.img", Sparse(Part("vendor_a", 40)))]);
    Assert.That(image.ToArray().AsSpan().SequenceEqual(Vector("added")), Is.True);
  }

  [Test]
  public void Replace_ByASparseImage_EqualsLpadd() {
    using var image = Editable(Vector("room"));
    Descriptor.Add(image, [ArchiveInputInfo.InMemory("vendor_a.img", Sparse(Part("big", 400)))]);
    Assert.That(image.ToArray().AsSpan().SequenceEqual(Vector("replaced")), Is.True);
  }

  /// <summary>Holes, fills and a CRC32 chunk: the image <c>lpadd room.img NAME default NAME.simg</c> leaves.</summary>
  [TestCase("ext4", "07e2a2bf062768f47f3012c24ed4b1acaea3c4669d1886332066f36785915c27")]
  [TestCase("fills", "b4575f2a605900ee895937d3ef129b87e9b561c306fd134d67d04ded7716eecc")]
  public void Add_OfASparseImageWithHoles_EqualsLpadd(string name, string hash) {
    using var image = Editable(Vector("room"));
    Descriptor.Add(image, [ArchiveInputInfo.InMemory(name + ".simg", SparseVector(name))]);
    Assert.That(Convert.ToHexStringLower(SHA256.HashData(image.ToArray())), Is.EqualTo(hash));
  }

  [Test]
  public void CreateFromStreams_ThatCannotSeek_ExpandsSparseImages() {
    var sparse = Sparse(Part("vendor_a", 40));
    using var output = new MemoryStream();
    Descriptor.CreateFromStreams(output, [new("vendor_a.img", sparse.Length, false, () => new GZipStream(new MemoryStream(Zipped(sparse)), CompressionMode.Decompress))], new());
    Assert.That(Read(output, "vendor_a.img"), Is.EqualTo(Part("vendor_a", 40)));

    static byte[] Zipped(byte[] data) {
      using var result = new MemoryStream();
      using (var gzip = new GZipStream(result, CompressionLevel.Fastest)) gzip.Write(data);
      return result.ToArray();
    }
  }

  [Test]
  public void SparseImage_FromAFile_IsClosedAgain() {
    var path = Path.Combine(this._dir, "vendor_a.simg");
    File.WriteAllBytes(path, Sparse(Part("vendor_a", 40)));
    using var output = new MemoryStream();
    Descriptor.Create(output, [new(path, "vendor_a.simg", false)], new());
    Assert.That(Read(output, "vendor_a.img"), Is.EqualTo(Part("vendor_a", 40)));
    Assert.DoesNotThrow(() => File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None).Dispose());
  }

  private static IEnumerable<TestCaseData> UnusableSparseImages() {
    var good = SparseVector("fills");
    yield return new TestCaseData(good[..8]).SetArgDisplayNames("header cut short");
    yield return new TestCaseData(good[..5000]).SetArgDisplayNames("cut short");
    yield return new TestCaseData(Changed(16)).SetArgDisplayNames("other block count");
    yield return new TestCaseData(Changed(good.Length - 1)).SetArgDisplayNames("other CRC");
    yield return new TestCaseData(Changed(4)).SetArgDisplayNames("later major version");

    byte[] Changed(int at) {
      var result = (byte[])good.Clone();
      ++result[at];
      return result;
    }
  }

  [TestCaseSource(nameof(UnusableSparseImages))]
  public void UnusableSparseImage_IsRefused_AndChangesNothing(byte[] sparse) {
    var before = Vector("room");
    using var image = Editable(before);
    var error = Assert.Throws<ArgumentException>(() => Descriptor.Add(image, [ArchiveInputInfo.InMemory("good.img", Part("odm_a", 3)), ArchiveInputInfo.InMemory("bad.img", sparse)]));
    Assert.Multiple(() => {
      Assert.That(error!.Message, Does.Contain("'bad.img'").And.Contain("Android sparse:"));
      Assert.That(image.ToArray().AsSpan().SequenceEqual(before), Is.True);
      Assert.Throws<ArgumentException>(() => Create(null, ("bad.img", sparse)));
    });
  }

  [Test]
  public void SparseAndRawImageOfOnePartition_AreRefused()
    => Assert.Throws<ArgumentException>(() => Create(null, ("a.img", Part("a", 1)), ("a.simg", Sparse(Part("a", 1)))));

  /// <summary>Only a sparse image gives up the extension: any other file keeps the name it came with.</summary>
  [Test]
  public void RawImageNamedSimg_KeepsItsName() {
    using var image = new MemoryStream(Create(null, ("a.simg", Part("a", 1))));
    Assert.That(Names(image)[^1], Is.EqualTo("a.simg.img"));
  }

  [Test]
  public void Remove_LeavesTheOthers_AndWipesTheContents() {
    using var image = Editable(Vector("room"));
    Descriptor.Remove(image, ["vendor_a.img", "metadata.ini"]);
    Assert.That(Names(image), Is.EqualTo(new[] { "metadata.ini", "system_a.img", "odm_a.img" }));
    Assert.That(Read(image, "system_a.img"), Is.EqualTo(Part("system_a", 300)));
    Assert.That(image.ToArray().AsSpan().IndexOf("vendor_a"u8), Is.EqualTo(-1));
  }

  [Test]
  public void Add_ThatDoesNotFit_ChangesNothing() {
    var before = Vector("room");
    using var image = Editable(before);
    Assert.Throws<ArgumentException>(() => Descriptor.Add(image, [ArchiveInputInfo.InMemory("extra.img", new byte[7 << 20])]));
    Assert.That(image.ToArray().AsSpan().SequenceEqual(before), Is.True);
  }

  [Test]
  public void Purge_LeavesAValidEmptyImage() {
    using var image = Editable(Vector("room"));
    ((IArchivePurgeable)Descriptor).Purge(image);
    Assert.That(Names(image), Is.EqualTo(new[] { "metadata.ini" }));
  }
}
