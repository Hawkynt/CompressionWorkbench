using System.Buffers.Binary;
using Compression.Lib;
using Compression.Registry;
using Compression.Tests.ConversionMatrix;

namespace Compression.Tests.Lib;

/// <summary>
/// An entry of unknown length that outgrows memory waits in a file until the archive is written. The
/// archive must be the one the same bytes give from memory, however often its format reads an input,
/// and the file must be gone afterwards. The entry written with its length declared is the oracle.
/// </summary>
[TestFixture]
public class ArchiveWriterSpillTests {

  private const string EntryName = "DATA.BIN";
  private const string Intact = " intact";

  private string _dir = null!;
  private string _spills = null!;

  [SetUp]
  public void SetUp() {
    this._dir = Path.Combine(Path.GetTempPath(), "cwb-spill-" + Guid.NewGuid().ToString("N")[..8]);
    this._spills = Path.Combine(this._dir, "spills");
    Directory.CreateDirectory(this._spills);
  }

  [TearDown]
  public void TearDown() {
    try { Directory.Delete(this._dir, recursive: true); } catch { /* best-effort */ }
  }

  /// <summary>Every format that reads the streams itself. An mtree manifest holds no contents.</summary>
  private static IEnumerable<string> StreamingTargets()
    => ConversionMatrixSupport.AllTargets().Where(ConversionMatrixSupport.OverridesCreateFromStreams).Select(d => d.Id).Where(id => id != "Mtree");

  [Test, Category("RoundTrip")]
  public void SpilledEntry_GivesTheSameArchiveAsOneFromMemory(
      [ValueSource(nameof(StreamingTargets))] string formatId, [Values(4096, 5 << 20)] int size) {
    // The large size is for formats that write a file in several runs. These two do not, and pack it for half a minute.
    if (formatId is "Rar" or "SevenZip")
      size = Math.Min(size, 1 << 18);
    var payload = new byte[size];
    new Random(size).NextBytes(payload);

    var expected = this.Write(formatId, payload, spill: false);
    var actual = this.Write(formatId, payload, spill: true);

    Assert.Multiple(() => {
      if (expected.Error is null)
        Assert.That(expected.Entries, Has.Some.EndsWith(Intact), "the oracle itself lost the contents");
      Assert.That(actual.Error, Is.EqualTo(expected.Error));
      Assert.That(actual.Entries, Is.EqualTo(expected.Entries));
      Assert.That(Directory.GetFiles(this._spills), Is.Empty, "a spill file was left behind");
    });
  }

  [Test, Category("RoundTrip")]
  public void SpilledSparseImage_IsExpandedIntoAndroidSuper() {
    // One RAW block, two blocks of 0xAABBCCDD, one hole.
    var raw = new byte[4096];
    new Random(1).NextBytes(raw);
    var image = new byte[4 * raw.Length];
    raw.CopyTo(image, 0);
    for (var i = raw.Length; i < 3 * raw.Length; i += 4)
      BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(i), 0xAABBCCDD);
    using var sparse = new MemoryStream();
    Span<byte> header = stackalloc byte[28];
    BinaryPrimitives.WriteUInt32LittleEndian(header, 0xED26FF3A);
    BinaryPrimitives.WriteUInt16LittleEndian(header[4..], 1);
    BinaryPrimitives.WriteUInt16LittleEndian(header[8..], 28);
    BinaryPrimitives.WriteUInt16LittleEndian(header[10..], 12);
    BinaryPrimitives.WriteInt32LittleEndian(header[12..], raw.Length);
    BinaryPrimitives.WriteInt32LittleEndian(header[16..], 4);
    BinaryPrimitives.WriteInt32LittleEndian(header[20..], 3);
    sparse.Write(header);
    Chunk(0xCAC1, 1, raw);
    Chunk(0xCAC2, 2, [0xDD, 0xCC, 0xBB, 0xAA]);
    Chunk(0xCAC3, 1, []);

    var result = this.Write("AndroidSuper", sparse.ToArray(), spill: true, "vendor_a.simg", image);

    Assert.Multiple(() => {
      Assert.That(result.Error, Is.Null);
      Assert.That(result.Entries, Does.Contain("vendor_a.img" + Intact));
      Assert.That(Directory.GetFiles(this._spills), Is.Empty);
    });

    void Chunk(ushort type, int blocks, byte[] data) {
      Span<byte> chunk = stackalloc byte[12];
      chunk.Clear();
      BinaryPrimitives.WriteUInt16LittleEndian(chunk, type);
      BinaryPrimitives.WriteInt32LittleEndian(chunk[4..], blocks);
      BinaryPrimitives.WriteInt32LittleEndian(chunk[8..], chunk.Length + data.Length);
      sparse.Write(chunk);
      sparse.Write(data);
    }
  }

  [Test, Category("ErrorHandling")]
  public void CancelledWriter_DeletesTheSpillFilesOfFinishedEntries() {
    using (var writer = this.Open("Zip", "cancelled")) {
      using (var entry = writer.CreateFileEntry(EntryName))
        entry.Write(new byte[1000]);
      Assert.That(Directory.GetFiles(this._spills), Has.Length.EqualTo(1));
      writer.Cancel();
    }
    Assert.That(Directory.GetFiles(this._spills), Is.Empty);
  }

  [Test, Category("ErrorHandling")]
  public void WriterDisposedWithAnOpenEntry_DeletesTheSpillFiles() {
    var writer = this.Open("Zip", "open");
    using (var entry = writer.CreateFileEntry(EntryName))
      entry.Write(new byte[1000]);
    writer.CreateFileEntry("B.BIN").Write(new byte[1000]);
    Assert.That(Directory.GetFiles(this._spills), Has.Length.EqualTo(2));

    Assert.Throws<InvalidOperationException>(writer.Dispose);
    Assert.That(Directory.GetFiles(this._spills), Is.Empty);
  }

  private ArchiveWriter Open(string formatId, string name) {
    var writer = ArchiveWriter.Create(Path.Combine(this._dir, name), formatId);
    writer.SpillThresholdBytes = 0;
    writer.SpillDirectory = this._spills;
    return writer;
  }

  /// <summary>
  /// Writes one entry; gives the names the archive then holds, marking those with the expected contents, or the type
  /// of the error. Generated entries count by name only: some hold a random volume id.
  /// </summary>
  private (string? Error, string[] Entries) Write(string formatId, byte[] payload, bool spill, string entryName = EntryName, byte[]? contents = null) {
    contents ??= payload;
    var name = spill ? "spilled" : "memory";
    var path = Path.Combine(this._dir, name);
    try {
      using var writer = this.Open(formatId, name);
      using var entry = spill ? writer.CreateFileEntry(entryName) : writer.CreateFileEntry(entryName, payload.LongLength);
      entry.Write(payload);
    } catch (Exception e) when (e is not AssertionException) {
      return (e.GetType().Name, []);
    }

    var target = Path.Combine(this._dir, name + ".out");
    Directory.CreateDirectory(target);
    using (var archive = File.OpenRead(path))
      FormatRegistry.GetArchiveOps(formatId)!.Extract(archive, target, null, null);
    return (null, [.. Directory.GetFiles(target, "*", SearchOption.AllDirectories)
      .Select(f => Path.GetRelativePath(target, f).Replace('\\', '/') + (File.ReadAllBytes(f).AsSpan().SequenceEqual(contents) ? Intact : ""))
      .Order(StringComparer.Ordinal)]);
  }
}
