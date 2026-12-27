using System.Text;
using FileFormat.Pack200;

namespace Compression.Tests.Pack200;

/// <summary>
/// Unit tests for the Pack200 (JSR-200) band codings, the segment decoder, and the
/// format descriptor. A hand-built minimal segment exercises the full header +
/// constant-pool + class band walk without any external tooling.
/// </summary>
[TestFixture]
public class Pack200Tests {

  // ── BHSD coding encoder (test-side inverse of the reader) ─────────────────

  /// <summary>Encodes the unsigned magnitude <paramref name="u"/> with a (B,H) coding.</summary>
  private static void EncodeMagnitude(List<byte> outp, long u, int b, int h) {
    var l = 256 - h;
    for (var i = 0; ; ++i) {
      if (i == b - 1) { outp.Add((byte)(u & 0xFF)); return; }
      if (u < l) { outp.Add((byte)u); return; }
      var r = (u - l) % h;
      outp.Add((byte)(l + r));
      u = (u - l) / h;
    }
  }

  /// <summary>Folds a signed value to its unsigned magnitude for S in {0,1}.</summary>
  private static long EncodeSign(long v, int s) {
    if (s == 0) return v;
    if (s == 1) return v >= 0 ? 2 * v : -2 * v - 1;
    throw new NotSupportedException("test encoder supports S in {0,1}");
  }

  /// <summary>Encodes a whole band of literal (or cumulative, when D=1) values.</summary>
  private static void EncodeBand(List<byte> outp, Pack200Coding c, params long[] values) {
    long running = 0;
    foreach (var target in values) {
      var v = c.D != 0 ? target - running : target;
      if (c.D != 0) running = target;
      EncodeMagnitude(outp, EncodeSign(v, c.S), c.B, c.H);
    }
  }

  private static void U5(List<byte> outp, long v) => EncodeBand(outp, Pack200Coding.Unsigned5, v);

  // ── Coding round-trips ────────────────────────────────────────────────────

  [Category("HappyPath")]
  [TestCase(0L)]
  [TestCase(1L)]
  [TestCase(63L)]
  [TestCase(191L)]
  [TestCase(192L)]
  [TestCase(1000L)]
  [TestCase(1783068244L)]
  public void Unsigned5_RoundTrips(long value) {
    var bytes = new List<byte>();
    U5(bytes, value);
    var r = new Pack200BandReader(bytes.ToArray());
    Assert.That(r.ReadValue(Pack200Coding.Unsigned5), Is.EqualTo(value));
  }

  [Category("Boundary")]
  [TestCase(0L)]
  [TestCase(5L)]
  [TestCase(-5L)]
  [TestCase(-1L)]
  [TestCase(123456L)]
  [TestCase(-123456L)]
  public void Signed5_RoundTrips(long value) {
    var bytes = new List<byte>();
    EncodeBand(bytes, Pack200Coding.Signed5, value);
    var r = new Pack200BandReader(bytes.ToArray());
    Assert.That(r.ReadValue(Pack200Coding.Signed5), Is.EqualTo(value));
  }

  [Category("HappyPath")]
  [Test]
  public void Delta5_Band_AccumulatesSignedDeltas() {
    // Matches the calibrated cp_Utf8_prefix example: raw bytes [10,10,9,9,8]
    // decode (S=1) to [5,5,-5,-5,4] then accumulate to [5,10,5,0,4].
    var bytes = new byte[] { 10, 10, 9, 9, 8 };
    var r = new Pack200BandReader(bytes);
    Assert.That(r.ReadBand(Pack200Coding.Delta5, 5),
      Is.EqualTo(new long[] { 5, 10, 5, 0, 4 }));
  }

  [Category("HappyPath")]
  [Test]
  public void Udelta5_Band_AccumulatesUnsignedDeltas() {
    var bytes = new byte[] { 1, 1, 1, 1, 1, 1 };
    var r = new Pack200BandReader(bytes);
    Assert.That(r.ReadBand(Pack200Coding.Udelta5, 6),
      Is.EqualTo(new long[] { 1, 2, 3, 4, 5, 6 }));
  }

  // ── Detection ─────────────────────────────────────────────────────────────

  [Category("HappyPath")]
  [Test]
  public void Detect_RawMagic() =>
    Assert.That(Pack200Reader.LooksLikePack200([0xCA, 0xFE, 0xD0, 0x0D, 0x00]), Is.True);

  [Category("HappyPath")]
  [Test]
  public void Detect_GzipEnvelope() =>
    Assert.That(Pack200Reader.LooksLikePack200([0x1F, 0x8B, 0x08, 0x00]), Is.True);

  [Category("EdgeCase")]
  [Test]
  public void Detect_RejectsOther() =>
    Assert.That(Pack200Reader.LooksLikePack200([0x50, 0x4B, 0x03, 0x04]), Is.False);

  [Category("HappyPath")]
  [Test]
  public void Descriptor_Magic_IsCafeD00d() {
    var d = new Pack200FormatDescriptor();
    Assert.That(d.MagicSignatures[0].Bytes, Is.EqualTo(new byte[] { 0xCA, 0xFE, 0xD0, 0x0D }));
  }

  // ── Hand-built minimal segment ────────────────────────────────────────────

  /// <summary>
  /// Builds a single Pack200 segment (options = 0, default codings) whose UTF-8 pool
  /// is [ "", "Hello", "java/lang/Object" ], with two Class entries and one defined
  /// class "Hello" without members. No JDK tooling required.
  /// </summary>
  private static byte[] BuildMinimalSegment() {
    var b = new List<byte>();
    b.AddRange(Pack200Reader.Magic);      // magic
    U5(b, 7);                              // minver
    U5(b, 150);                            // majver
    U5(b, 0);                              // options = 0 (no file headers / numbers / special)

    U5(b, 3);                              // cp_Utf8_count
    U5(b, 0);                              // cp_String_count
    U5(b, 2);                              // cp_Class_count
    U5(b, 0);                              // cp_Signature_count
    U5(b, 0);                              // cp_Descr_count
    U5(b, 0);                              // cp_Field_count
    U5(b, 0);                              // cp_Method_count
    U5(b, 0);                              // cp_Imethod_count
    U5(b, 0);                              // ic_count
    U5(b, 0);                              // default_class_minver
    U5(b, 52);                             // default_class_majver
    U5(b, 1);                              // class_count

    // cp_Utf8 bands. entry1="Hello", entry2="java/lang/Object" (no shared prefix).
    EncodeBand(b, Pack200Coding.Delta5, 0);           // prefix (count-2 = 1 value)
    EncodeBand(b, Pack200Coding.Unsigned5, 5, 16);    // suffix lengths
    foreach (var ch in "Hellojava/lang/Object")       // chars (CHAR3)
      EncodeBand(b, Pack200Coding.Char3, ch);
    // big_suffix / big_chars are empty (no zero-length suffixes)

    // cp_Class -> Utf8 indices [1, 2] (ascending, UDELTA5)
    EncodeBand(b, Pack200Coding.Udelta5, 1, 2);

    EncodeBand(b, Pack200Coding.Delta5, 0);           // class_this -> "Hello"
    EncodeBand(b, Pack200Coding.Delta5, 1);           // class_super -> "java/lang/Object"
    EncodeBand(b, Pack200Coding.Delta5, 0);           // class_interface_count
    EncodeBand(b, Pack200Coding.Delta5, 0);           // class_field_count
    EncodeBand(b, Pack200Coding.Delta5, 0);           // class_method_count
    EncodeBand(b, Pack200Coding.Unsigned5, 0x21);     // class_flags_lo: public, super

    return b.ToArray();
  }

  [Category("HappyPath")]
  [Test]
  public void MinimalSegment_Decodes_ClassName() {
    var seg = new Pack200Reader().Read(new MemoryStream(BuildMinimalSegment()));
    Assert.Multiple(() => {
      Assert.That(seg.Status, Is.EqualTo(Pack200DecodeStatus.Full));
      Assert.That(seg.ClassCount, Is.EqualTo(1));
      Assert.That(seg.Utf8Count, Is.EqualTo(3));
      Assert.That(seg.MajVersion, Is.EqualTo(150));
      Assert.That(seg.DefaultClassMajVersion, Is.EqualTo(52));
      Assert.That(seg.ClassNames, Is.EqualTo(new[] { "Hello" }));
    });
  }

  [Category("HappyPath")]
  [Test]
  public void Descriptor_List_ReturnsClassEntry() {
    var d = new Pack200FormatDescriptor();
    var entries = d.List(new MemoryStream(BuildMinimalSegment()), null);
    Assert.That(entries, Has.Count.EqualTo(1));
    Assert.That(entries[0].Name, Is.EqualTo("Hello.class"));
    Assert.That(entries[0].Method, Is.EqualTo("pack200"));
  }

  /// <summary>The class file the minimal segment stands for, written out by hand.</summary>
  private static readonly byte[] _minimalClass = [
    0xCA, 0xFE, 0xBA, 0xBE, 0, 0, 0, 52,
    0, 5,
    1, 0, 5, .. "Hello"u8,
    1, 0, 16, .. "java/lang/Object"u8,
    7, 0, 1,
    7, 0, 2,
    0, 0x21, 0, 3, 0, 4,
    0, 0, 0, 0, 0, 0, 0, 0,
  ];

  [Category("HappyPath")]
  [Test]
  public void MinimalSegment_BecomesAClassFile() {
    var files = new Pack200Reader().ReadFiles(new MemoryStream(BuildMinimalSegment()));
    Assert.That(files.Select(f => f.Name), Is.EqualTo(new[] { "Hello.class" }));
    Assert.That(files[0].Data.ToArray(), Is.EqualTo(_minimalClass));
  }

  [Category("EdgeCase")]
  [Test]
  public void GzipWrapped_MinimalSegment_Decodes() {
    var raw = BuildMinimalSegment();
    using var gzMs = new MemoryStream();
    using (var gz = new System.IO.Compression.GZipStream(gzMs, System.IO.Compression.CompressionMode.Compress, leaveOpen: true))
      gz.Write(raw);
    gzMs.Position = 0;
    var seg = new Pack200Reader().Read(gzMs);
    Assert.That(seg.ClassNames, Is.EqualTo(new[] { "Hello" }));
  }

  [Category("ExceptionalCase")]
  [Test]
  public void List_NonPack200_ReturnsEmpty() {
    var d = new Pack200FormatDescriptor();
    var entries = d.List(new MemoryStream(Encoding.ASCII.GetBytes("not a pack file")), null);
    Assert.That(entries, Is.Empty);
  }

  // ── Band coding specifiers (section 6.7) ──────────────────────────────────

  [Category("HappyPath")]
  [Test]
  public void CanonicalCodings_FollowTheTableOfTheSpecification() => Assert.Multiple(() => {
    Assert.That(Pack200Coding.Canonical, Has.Count.EqualTo(115));
    Assert.That(Pack200Coding.Canonical[1 - 1], Is.EqualTo(new Pack200Coding(1, 256, 0, 0)));
    Assert.That(Pack200Coding.Canonical[16 - 1], Is.EqualTo(new Pack200Coding(4, 256, 1, 1)));
    Assert.That(Pack200Coding.Canonical[17 - 1], Is.EqualTo(new Pack200Coding(5, 4, 0, 0)));
    Assert.That(Pack200Coding.Canonical[43 - 1], Is.EqualTo(new Pack200Coding(5, 64, 2, 1)));
    Assert.That(Pack200Coding.Canonical[47 - 1], Is.EqualTo(new Pack200Coding(2, 192, 0, 0)));
    Assert.That(Pack200Coding.Canonical[69 - 1], Is.EqualTo(new Pack200Coding(2, 248, 1, 1)));
    Assert.That(Pack200Coding.Canonical[93 - 1], Is.EqualTo(new Pack200Coding(4, 192, 0, 0)));
    Assert.That(Pack200Coding.Canonical[115 - 1], Is.EqualTo(new Pack200Coding(4, 248, 1, 1)));
  });

  // SIGNED5 announces specifier XB as the value -1-XB, which is the byte 2*XB+1.
  [Category("HappyPath")]
  [TestCase(new byte[] { 1, 128, 0 }, TestName = "Specifier_Default_KeepsThePrimaryCoding")]
  [TestCase(new byte[] { 3, 64, 0 }, TestName = "Specifier_Canonical_ReplacesThePrimaryCoding")]
  public void Specifier_Decodes(byte[] band)
    => Assert.That(new Pack200BandReader(band).ReadBand(Pack200Coding.Signed5, 2), Is.EqualTo(new long[] { 64, 0 }));

  [Category("HappyPath")]
  [Test]
  public void Specifier_Run_SwitchesTheCodingAfterItsLength() {
    // 117 + 4 (KB follows) + 16 (B is default): two values as BYTE1, then SIGNED5.
    var bytes = new List<byte>();
    EncodeBand(bytes, Pack200Coding.Signed5, -1 - 137);
    bytes.AddRange([200, 7]);
    EncodeBand(bytes, Pack200Coding.Signed5, -3);
    var reader = new Pack200BandReader([.. bytes]) { BandHeaders = new byte[] { 1, 1 } };
    Assert.That(reader.ReadBand(Pack200Coding.Signed5, 3), Is.EqualTo(new long[] { 200, 7, -3 }));
  }

  [Category("HappyPath")]
  [Test]
  public void Specifier_Population_MixesTableAndOtherValues() {
    // 141 + 1 (table default) + 2 (rest default) + 4 (tokens as bytes); the table 1000, -5 ends with its last value.
    var bytes = new List<byte>();
    EncodeBand(bytes, Pack200Coding.Signed5, -1 - 148);
    EncodeBand(bytes, Pack200Coding.Signed5, 1000, -5, -5);
    bytes.AddRange([1, 0, 2, 1]);
    EncodeBand(bytes, Pack200Coding.Signed5, 42);
    var reader = new Pack200BandReader([.. bytes]);
    Assert.That(reader.ReadBand(Pack200Coding.Signed5, 4), Is.EqualTo(new long[] { 1000, 42, -5, 1000 }));
  }

  [Category("Boundary")]
  [Test]
  public void DeltaBand_OfASmallCoding_WrapsIntoItsRange() {
    // (1,256,0,1) holds 0..255, so its sums are taken modulo 256.
    var reader = new Pack200BandReader([3 * 2 + 1, 250, 10]);
    Assert.That(reader.ReadBand(Pack200Coding.Signed5, 2), Is.EqualTo(new long[] { 250, 4 }));
  }

  // ── Archives of the JDK's pack200 ─────────────────────────────────────────

  internal static readonly string[] Vectors = ["default.pack.gz", "effort9.pack", "stripped.pack", "layouts.pack", "nested.pack"];

  internal static byte[] Vector(string name) {
    using var stream = typeof(Pack200Tests).Assembly.GetManifestResourceStream("Pack200Vectors." + name)
      ?? throw new FileNotFoundException(name);
    using var copy = new MemoryStream();
    stream.CopyTo(copy);
    return copy.ToArray();
  }

  /// <summary>What unpack200 wrote for an archive: digest, size and name of every file.</summary>
  private static string[] Expected(string name)
    => [.. Encoding.UTF8.GetString(Vector("unpack200.txt")).Split('\n', StringSplitOptions.TrimEntries)
      .Where(l => l.StartsWith(name + " ", StringComparison.Ordinal)).Select(l => l[(name.Length + 1)..])];

  private static string Describe(ReadOnlySpan<byte> data, string name)
    => $"{Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(data))} {data.Length} {name}";

  [Category("HappyPath")]
  [TestCaseSource(nameof(Vectors))]
  public void Vector_UnpacksAsUnpack200Does(string name) {
    var expected = Expected(name);
    Assert.That(expected, Is.Not.Empty);
    var files = new Pack200Reader().ReadFiles(new MemoryStream(Vector(name)));
    Assert.That(files.Select(f => Describe(f.Data.Span, f.Name)), Is.EqualTo(expected));
  }

  [Category("HappyPath")]
  [Test]
  public void ConcatenatedSegments_AddUp() {
    byte[] both = [.. Vector("effort9.pack"), .. Vector("nested.pack")];
    var files = new Pack200Reader().ReadFiles(new MemoryStream(both));
    Assert.That(files.Select(f => Describe(f.Data.Span, f.Name)), Is.EqualTo(Expected("effort9.pack").Concat(Expected("nested.pack"))));
  }

  [Category("HappyPath")]
  [Test]
  public void Segment_NamesItsClasses() {
    var segment = new Pack200Reader().Read(new MemoryStream(Vector("default.pack.gz")));
    Assert.Multiple(() => {
      Assert.That(segment.Status, Is.EqualTo(Pack200DecodeStatus.Full));
      Assert.That(segment.ClassNames, Has.Count.EqualTo(13).And.Contains("demo/Sample$Member$Deep"));
      Assert.That(segment.ResourceFileCount, Is.EqualTo(3), "two folders and readme.txt");
    });
  }

  [Category("HappyPath")]
  [Test]
  public void Descriptor_ListsAndExtracts() {
    var dir = Path.Combine(Path.GetTempPath(), "cwb_pack200_" + Guid.NewGuid().ToString("N"));
    try {
      var descriptor = new Pack200FormatDescriptor();
      Assert.That(descriptor.Capabilities.HasFlag(Compression.Registry.FormatCapabilities.CanExtract), Is.True);

      using var stream = new MemoryStream(Vector("default.pack.gz"));
      var entries = descriptor.List(stream, null);
      Assert.That(entries.Select(e => $"{e.OriginalSize} {e.Name}"), Is.EqualTo(Expected("default.pack.gz").Select(l => l[65..])));
      Assert.That(entries.Single(e => e.Name == "readme.txt").LastModified, Is.EqualTo(DateTimeOffset.FromUnixTimeSeconds(1700000000).UtcDateTime));

      stream.Position = 0;
      descriptor.Extract(stream, dir, null, null);
      Assert.Multiple(() => {
        Assert.That(File.ReadAllText(Path.Combine(dir, "readme.txt")), Is.EqualTo("hello resource\n"));
        Assert.That(Directory.Exists(Path.Combine(dir, "empty")), Is.True);
        Assert.That(new FileInfo(Path.Combine(dir, "demo", "Sample.class")).Length, Is.EqualTo(entries.Single(e => e.Name == "demo/Sample.class").OriginalSize));
      });
    } finally {
      if (Directory.Exists(dir))
        Directory.Delete(dir, true);
    }
  }

  [Category("ExceptionalCase")]
  [Test]
  public void DamagedArchive_IsRejected() {
    var data = Vector("effort9.pack");
    var random = new Random(200);
    for (var i = 0; i < 2000; ++i) {
      var damaged = data.ToArray();
      damaged[random.Next(damaged.Length)] = (byte)random.Next(256);
      if (i % 8 == 0)
        damaged = damaged[..random.Next(damaged.Length)];
      try {
        new Pack200Reader().ReadFiles(new MemoryStream(damaged));
      } catch (InvalidDataException) {
        // the only failure a damaged archive may cause
      }
    }

    Assert.Throws<InvalidDataException>(() => new Pack200Reader().ReadFiles(new MemoryStream(data[..^1])));
    Assert.Throws<InvalidDataException>(() => new Pack200FormatDescriptor().Extract(new MemoryStream(data[..^1]), Path.GetTempPath(), null, null));
  }
}
