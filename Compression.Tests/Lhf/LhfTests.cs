using System.Buffers.Binary;
using System.Text;
using FileFormat.Lhf;

namespace Compression.Tests.Lhf;

[TestFixture]
public class LhfTests {
  private static string VectorPath(string name)
    => Path.Combine(Documentation.FilesystemReadmeIsCurrentTests.RepositoryRoot(), "Compression.Tests", "Lhf", "ReferenceVectors", name);

  /// <summary>The files the vectors were made from (see ReferenceVectors/README.md).</summary>
  private static Dictionary<string, byte[]> SourceFiles() {
    var files = XMash.XMashTests.TestFloppyFiles();
    files.Remove("zeros.bin");
    files["sub/nested.txt"] = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("nested file in a sub directory\n", 40)));
    files["empty.txt"] = [];
    files["banner.txt"] = "CWB test banner\nsecond line\n"u8.ToArray();
    files["big.txt"] = BigText();
    return files;
  }

  // 100,000 bytes of xorshift-chosen words with the odd raw word mixed in.
  private static byte[] BigText() {
    string[] words = ["alpha", "beta", "gamma", "delta", "epsilon", "zeta", "eta", "theta", "iota", "kappa"];
    var big = new List<byte>(100_100);
    var y = 0x9E3779B9u;
    while (big.Count < 100_000) {
      y ^= y << 13; y ^= y >> 17; y ^= y << 5;
      big.AddRange(Encoding.ASCII.GetBytes(words[y % 10]));
      big.Add((y & 0x700) == 0 ? (byte)'\n' : (byte)' ');
      if ((y & 0xF0000) == 0)
        for (var s = 0; s < 32; s += 8) big.Add((byte)(y >> s));
    }
    return [.. big.Take(100_000)];
  }

  // ── Archives written by LhF 1.03 ────────────────────────────────────────────

  [Test, Category("RealFiles")]
  public void ProducerArchive_EveryFileMatchesTheSource() {
    var r = new LhfReader(File.OpenRead(VectorPath("packed.f")));
    var expected = SourceFiles();
    var files = r.Entries.Where(e => !e.IsDirectory).ToList();
    Assert.That(files.Select(e => e.Name), Is.EquivalentTo(expected.Keys));
    foreach (var e in files)
      Assert.That(r.Extract(e), Is.EqualTo(expected[e.Name]), e.Name);
  }

  [Test, Category("RealFiles")]
  public void ProducerArchive_KeepsMethodsDirectoriesAndMetadata() {
    var r = new LhfReader(File.OpenRead(VectorPath("packed.f")));
    var byName = r.Entries.ToDictionary(e => e.Name);
    Assert.That(r.UsedLength, Is.EqualTo(0x7FFFFFFF));
    Assert.That(byName["emptydir"].IsDirectory, Is.True);
    Assert.That(byName["big.txt"], Has.Property(nameof(LhfEntry.IsStored)).False.And.Property(nameof(LhfEntry.StoredSize)).EqualTo(19692));
    // noise.bin grew (3,044 for 3,000 bytes) but LhF kept it packed; banner.txt and empty.txt are stored.
    Assert.That((byName["noise.bin"].IsStored, byName["noise.bin"].StoredSize), Is.EqualTo((false, 3044L)));
    Assert.That((byName["banner.txt"].IsStored, byName["empty.txt"].IsStored), Is.EqualTo((true, true)));
    Assert.That(byName["readme.txt"].Comment, Is.EqualTo("a file note"));
    Assert.That(byName["table.bin"].Protection, Is.EqualTo(0x70)); // s, p, a
    Assert.That(byName["noise.bin"].Protection, Is.EqualTo(0x02)); // not executable
    // The dates LhF 1.03 itself lists for these entries.
    Assert.That(byName["table.bin"].LastModified, Is.EqualTo(new DateTime(1999, 12, 31, 23, 59, 59)));
    Assert.That(byName["readme.txt"].LastModified, Is.EqualTo(new DateTime(1978, 1, 1, 0, 0, 0)));
    Assert.That(byName["noise.bin"].LastModified, Is.EqualTo(new DateTime(1980, 2, 29, 12, 34, 56)));
    Assert.That(byName["big.txt"].LastModified, Is.EqualTo(new DateTime(2004, 3, 2, 1, 2, 3)));
    Assert.That(byName["empty.txt"].LastModified, Is.EqualTo(new DateTime(2021, 2, 1, 22, 0, 1)));
  }

  [Test, Category("RealFiles")]
  public void ProducerArchive_Stored_MatchesTheSource() {
    var r = new LhfReader(File.OpenRead(VectorPath("stored.f")));
    var expected = SourceFiles();
    Assert.That(r.Entries.Select(e => e.Name), Is.EqualTo(new[] { "readme.txt", "sub/nested.txt" }));
    Assert.That(r.Entries.All(e => e.IsStored), Is.True);
    foreach (var e in r.Entries)
      Assert.That(r.Extract(e), Is.EqualTo(expected[e.Name]), e.Name);
  }

  [Test, Category("HappyPath")]
  public void Descriptor_ListsAndExtracts() {
    var d = new LhfFormatDescriptor();
    using var fs = File.OpenRead(VectorPath("packed.f"));
    var list = d.List(fs, null);
    Assert.That(list, Has.Count.EqualTo(8));
    Assert.That(list.Single(e => e.Name == "emptydir").IsDirectory, Is.True);
    var dir = Path.Combine(Path.GetTempPath(), "cwb-lhf-" + Guid.NewGuid().ToString("N"));
    try {
      fs.Position = 0;
      d.Extract(fs, dir, null, null);
      Assert.That(File.ReadAllBytes(Path.Combine(dir, "sub", "nested.txt")), Is.EqualTo(SourceFiles()["sub/nested.txt"]));
      Assert.That(Directory.Exists(Path.Combine(dir, "emptydir")), Is.True);
    } finally {
      if (Directory.Exists(dir)) Directory.Delete(dir, true);
    }
  }

  [Test, Category("HappyPath")]
  public void Magic_IsDetectedAsLhf() {
    var head = File.ReadAllBytes(VectorPath("stored.f"))[..64];
    Assert.That(Compression.Lib.FormatDetector.DetectByMagic(head).ToString(), Is.EqualTo("Lhf"));
  }

  // ── Synthetic edges ─────────────────────────────────────────────────────────

  private static byte[] Entry(string name, byte[] data, uint size, bool comment = false) {
    var field = Encoding.Latin1.GetBytes(name + "\0");
    if (field.Length % 2 != 0) field = [.. field, 0];
    var h = new byte[16];
    h[0] = comment ? (byte)1 : (byte)0;
    BinaryPrimitives.WriteUInt16BigEndian(h.AsSpan(2), (ushort)field.Length);
    BinaryPrimitives.WriteUInt32BigEndian(h.AsSpan(4), (uint)data.Length);
    BinaryPrimitives.WriteUInt32BigEndian(h.AsSpan(8), size);
    return [.. h, .. field, .. data];
  }

  private static byte[] Archive(params byte[][] entries) => [.. "LhF\0"u8, 0x7F, 0xFF, 0xFF, 0xFF, .. entries.SelectMany(e => e)];

  [Test, Category("Boundary")]
  public void HeaderOnly_HasNoEntries() => Assert.That(new LhfReader(new MemoryStream(Archive())).Entries, Is.Empty);

  [Test, Category("Boundary")]
  public void EndOffset_StopsTheWalk() {
    var data = Archive(Entry("a", [1, 2], 0), Entry("b", [3], 0));
    BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(4), (uint)(8 + 16 + 2 + 2));
    Assert.That(new LhfReader(new MemoryStream(data)).Entries.Single().Name, Is.EqualTo("a"));
  }

  [Test, Category("Exception")]
  public void EntryPastTheEnd_Throws_ButListFallsBack() {
    var data = File.ReadAllBytes(VectorPath("stored.f"))[..^100];
    Assert.Throws<InvalidDataException>(() => _ = new LhfReader(new MemoryStream(data)));
    Assert.That(new LhfFormatDescriptor().List(new MemoryStream(data), null).Single().Name, Is.EqualTo("FULL.f"));
  }

  [Test, Category("Exception")]
  public void DamagedPackedData_Throws() {
    var data = File.ReadAllBytes(VectorPath("packed.f"));
    var r = new LhfReader(new MemoryStream(data));
    var big = r.Entries.Single(e => e.Name == "big.txt");
    for (var i = 0; i < 64; ++i) data[big.DataOffset + 100 + i] ^= 0x5A;
    var damaged = new LhfReader(new MemoryStream(data));
    Assert.Throws<InvalidDataException>(() => damaged.Extract(damaged.Entries.Single(e => e.Name == "big.txt")));
  }

  [Test, Category("Exception")]
  public void EmptyBlock_Throws() => Assert.Throws<InvalidDataException>(() => LhfDecoder.Decode(new byte[8], 10));

  [Test, Category("Boundary")]
  [TestCase(1u << 22, 1976, 1, 1)]
  [TestCase(0x08400000u, 1978, 1, 1)]
  public void Date_DayFieldIsZeroBased(uint raw, int year, int month, int day)
    => Assert.That(LhfReader.DecodeDate(raw)!.Value.Date, Is.EqualTo(new DateTime(year, month, day)));

  [Test, Category("Boundary")]
  public void Date_InvalidMonth_IsNull() => Assert.That(LhfReader.DecodeDate(15u << 22), Is.Null);
}
