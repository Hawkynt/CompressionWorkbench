using System.IO.Compression;
using System.Text;
using Compression.Lib;
using Compression.Registry;
using Det = Compression.Lib.FormatDetector;

namespace Compression.Tests.FormatDetectorTests;

/// <summary>
/// A signature of fewer than 16 fixed bits is a hint: content alone names the format only when the
/// structure behind the hint is there. Arbitrary data that merely starts with such a byte is Unknown.
/// </summary>
[TestFixture]
public sealed class HintSignatureDetectionTests {
  private const int TrsdosGat = 17 * 18 * 256;

  /// <summary>Every byte some format registers as a hint at the start of a file.</summary>
  private static readonly byte[] Hints = [0x01, 0x03, 0x08, 0x1A, 0x30, 0x3A, 0x40, 0x47, 0x60, 0x9C];

  private string _dir = null!;

  [SetUp]
  public void SetUp() => this._dir = Directory.CreateTempSubdirectory("cwb_hint_").FullName;

  [TearDown]
  public void TearDown() {
    try { Directory.Delete(this._dir, true); } catch (IOException) { }
  }

  private string Write(string name, byte[] content) {
    var path = Path.Combine(this._dir, name);
    File.WriteAllBytes(path, content);
    return path;
  }

  private static byte[] Noise(int length, int seed = 7) {
    var noise = new byte[length];
    new Random(seed).NextBytes(noise);
    return noise;
  }

  // ── noise ────────────────────────────────────────────────────────

  [Test, Category("EdgeCase")]
  public void GivenNoise_WhenItStartsWithAnyByte_ThenNoFormatClaimsIt() {
    var noise = Noise(5000);
    var claimed = new List<string>();
    for (var first = 0; first < 256; ++first) {
      noise[0] = (byte)first;
      using var stream = new MemoryStream(noise);
      var format = Det.DetectByContent(stream);
      if (format != Det.Format.Unknown)
        claimed.Add($"{first:X2}={format}");
    }

    Assert.That(claimed, Is.Empty);
  }

  [TestCase("noise")]
  [TestCase("noise.img")]
  [TestCase("noise.raw")]
  [TestCase("noise.xyz")]
  [Category("EdgeCase")]
  public void GivenNoiseInAFile_WhenItStartsWithAHint_ThenNoFormatClaimsIt(string name) {
    var noise = Noise(5000);
    var claimed = new List<string>();
    foreach (var hint in Hints) {
      noise[0] = hint;
      var format = Det.Detect(this.Write(name, noise));
      if (format != Det.Format.Unknown)
        claimed.Add($"{hint:X2}={format}");
    }

    Assert.That(claimed, Is.Empty);
  }

  /// <summary>
  /// Short noise leaves the least to check, so many samples are tried. A format with a longer
  /// signature may still meet one of them; the formats behind the hints may not.
  /// </summary>
  [TestCase(16)]
  [TestCase(600)]
  [Category("EdgeCase")]
  public void GivenManyNoiseSamples_WhenTheyStartWithAHint_ThenNoFormatOfAHintClaimsThem(int length) {
    var claimed = new List<string>();
    foreach (var hint in Hints)
      for (var seed = 0; seed < 50; ++seed) {
        var noise = Noise(length, seed);
        noise[0] = hint;
        using var stream = new MemoryStream(noise);
        var format = Det.DetectByContent(stream).ToString();
        if (FormatRegistry.GetById(format) is IHeaderConfirmation)
          claimed.Add($"{hint:X2}, seed {seed}: {format}");
        else if (format != "Unknown")
          TestContext.Out.WriteLine($"{hint:X2}, seed {seed}: {format}");
      }

    Assert.That(claimed, Is.Empty);
  }

  [TestCase(TrsdosGat + 0xCD, 0xFE)]
  [TestCase(0x23D, 0x01)]
  [TestCase(0x23D, 0x08)]
  [TestCase(0x23D, 0x09)]
  [Category("EdgeCase")]
  public void GivenNoise_WhenOneByteDeepInsideMatches_ThenNoFormatClaimsIt(int offset, int value) {
    var noise = Noise(200_000);
    noise[0] = 0;
    noise[offset] = (byte)value;

    Assert.That(Det.Detect(this.Write("noise", noise)), Is.EqualTo(Det.Format.Unknown));
  }

  [TestCase(0, 0x60)]
  [TestCase(TrsdosGat + 0xCD, 0xFE)]
  [Category("EdgeCase")]
  public void GivenAPartitionOfNoise_WhenItMeetsAHint_ThenNoFilesystemIsNamed(int offset, int value) {
    var noise = Noise(200_000);
    noise[0] = 0;
    noise[offset] = (byte)value;

    Assert.That(InnerFsDetector.Detect(new MemoryStream(noise))?.Id, Is.Null);
  }

  [TestCase(512)]
  [TestCase(8192)]
  [Category("HappyPath")]
  public void GivenAGemdosPartition_WhenItsSectorsAreLarge_ThenItIsStillGemdos(int bytesPerSector) {
    var volume = Written("Gemdos");
    volume[12] = (byte)(bytesPerSector >> 8);

    Assert.That(InnerFsDetector.Detect(new MemoryStream(volume))?.Id, Is.EqualTo("Gemdos"));
  }

  // ── files other programs wrote, without a suffix ─────────────────

  /// <summary>The first three packets of <c>ffmpeg -f lavfi -i sine -c:a mp2 -f mpegts</c>.</summary>
  private const string FfmpegTransportStream =
    "H4sIAAAAAAAC/3N3EBRgcPqgysB4kIHhP+N/BsY/DSIeQoxsbm65BanpnMGpRWWZyakGhuU1zqf+Dy7g7sAgwMCwgRfsdgbGDwxaG1k2/R8awD" +
    "0A6HamDUJgtz9k+MDADCKut7nEDH63AwBf96NhNAIAAA==";

  /// <summary>Three frames of <c>ffmpeg -f lavfi -i sine=sample_rate=16000 -c:a sbc -f sbc</c>.</summary>
  private const string FfmpegSbc =
    "H4sIAAAAAAAC/wGAAX/+nDE8CLAAAAAqlJbiKV1qASa0Dhp91eKsWE8h52GFz+Mrc1VhmJuC8cEFphxuUC4nzSeN9WZOLUzx+N59zqZ3sxt2J9" +
    "bZtsT2Jx9qI3Ma7mJxhmYLAEKt6WRuCc9VtB1p2WT/148CCR6NyS9bzqJ6KGQHQoSaCNpaE/yT8yKBt6GcMTwIsAAAAOCsVwlnYXnuRwvTYHnH" +
    "30T0vL3YonJwVvbPJ4H3J40cVwoX5IGv96fyGW4nIKKoxqnZHn3A2Ensp5HIGjJtPrnmXoYNVqZxnGYZHu2TvRpH4Z3FOmrtoIXXYgHMRsaZpX" +
    "I30NPPZJoo2f0cgSl236WLHRsQn24H4pwxPAiwAAAAFZeCyjhcfoJkg5BcifkcyM1PFcimlY9P67TgZajeYwmiuhkhZaACdu+eagbibQlBEcgc" +
    "da+Lx5YebkodwDW+ycejgdH1Km8ohdggG45AxegiffuwpBPhcciX+o+RCXefiXcuKm8dfaekAIR+2ljcieXVY3UhagfiubHJ5IABAAA=";

  /// <summary>A throw-away certificate, <c>openssl pkcs12 -export -nokeys</c>.</summary>
  private const string OpenSslPfx =
    "H4sIAAAAAAAC/zNoYmpnYmQ2aGIyZePUavNo+87LyM64oIlJjaWJSQkoLAfEUggpNqAUN1CInYmRAUgxIGkyiIdzWHkNggwMEVweAxUWAZlJDG" +
    "/j7hrzti6O397fFjiFiYmDwYCHjQOiiImTlcFAlo0zoc2DMZWZhVGLRcBrJmvXsUsLA+f9mV4npnFJuKGJcUJfYWCbpf0L3ueT5nMVLNms8MH/" +
    "ZsufbWHzmeuO829P0JnpU69/Tk9Pat19tjuF8/+dt95tqdP5JtbZoUB92jlpOzWXa/desU91eZ3mpr5k8x2nE4GTfvZbZJgVFta4HPldpzBFtp" +
    "hrAWOSuklsrPaJzQ5XtQVi7jFyV8ifF5fzz7487YadaUyIMZfn7pjutRuvih9TFhZ2X5O/j21q2ft107doH17wul3FYYGfHn/kLcf+poibE7Le" +
    "rdIoulj33Vg8PlWr6enBFT7mWiVv/gVHpdV7fI9eIh+a6vBkpdl0B1/ViS2LNj5+UuKhGZz1II0v5OKu85+NJ9i07alxyOTY7zpz6c/Xe1zudu" +
    "g8e/LzxkO2S1sMpV4ylYYbXZ2hK/1pwdM/9w4EMQV/eGQZNPP3v/hSHXPNSp/+twmztHc998lZqirIuea2wL4fa/NncHpLbLmQ+Vj5xI7/ptL+" +
    "T5gf7OCw030SJr0/WDimQS1/StWivcVPnzxa/afv9cVnKy7pftikqru/5MHj7zZXfV9feWSlKHd3r+U2Aw3GRy0HDz+5rbTH2sDTwNCAFx5tTI" +
    "ysDCwK/B81D74Xk//xbZ99YMXKeRrHXuVtvj/r0nGnb09qUpO4j7IITLlSozTPIpyzMuWJfvXzrpmgtAAA7dRmB4sCAAA=";

  private static byte[] Unpack(string base64) {
    using var gzip = new GZipStream(new MemoryStream(Convert.FromBase64String(base64)), CompressionMode.Decompress);
    using var plain = new MemoryStream();
    gzip.CopyTo(plain);
    return plain.ToArray();
  }

  [TestCase(FfmpegTransportStream, "MpegTs")]
  [TestCase(FfmpegSbc, "Sbc")]
  [TestCase(OpenSslPfx, "Pkcs12")]
  [Category("HappyPath")]
  public void GivenAForeignFile_WhenItHasNoSuffix_ThenItIsRecognised(string packed, string expected)
    => Assert.That(Det.Detect(this.Write("file", Unpack(packed))).ToString(), Is.EqualTo(expected));

  /// <summary>Output of GNU <c>objcopy -I binary -O ihex</c>.</summary>
  [Test, Category("HappyPath")]
  public void GivenIntelHexFromObjcopy_WhenItHasNoSuffix_ThenItIsRecognised() {
    const string hex = ":100000007F454C4602010100000000000000000096\r\n"
      + ":1000100003003E000100000010E8010000000000A5\r\n:08002000400000000000000098\r\n:00000001FF\r\n";

    Assert.That(Det.Detect(this.Write("firmware", Encoding.ASCII.GetBytes(hex))), Is.EqualTo(Det.Format.IntelHex));
  }

  [Test, Category("HappyPath")]
  public void GivenTheCompactProCorpus_WhenTheFilesHaveNoSuffix_ThenTheyAreRecognised() {
    var assembly = typeof(HintSignatureDetectionTests).Assembly;
    var corpus = assembly.GetManifestResourceNames().Where(n => n.StartsWith("CompactProVectors.") && n.EndsWith(".cpt")).ToList();
    var missed = new List<string>();
    foreach (var name in corpus) {
      using var archive = assembly.GetManifestResourceStream(name)!;
      using var content = new MemoryStream();
      archive.CopyTo(content);
      if (Det.Detect(this.Write("file", content.ToArray())) != Det.Format.CompactPro)
        missed.Add(name);
    }

    Assert.Multiple(() => {
      Assert.That(corpus, Is.Not.Empty);
      Assert.That(missed, Is.Empty);
    });
  }

  // ── files this library writes, without a suffix ──────────────────

  private static byte[] Written(string format) {
    using var output = new MemoryStream();
    switch (format) {
      case "Arc":
        using (var arc = new FileFormat.Arc.ArcWriter(output, leaveOpen: true))
          arc.AddEntry("A.TXT", "alpha"u8);
        break;
      case "CompactPro":
        var compactPro = new FileFormat.CompactPro.CompactProWriter();
        compactPro.AddFile("a", Noise(3_000_000)); // the directory lies far behind the bytes that are probed
        compactPro.WriteTo(output);
        break;
      case "Gemdos":
        var gemdos = new FileSystem.Gemdos.GemdosWriter();
        gemdos.AddFile("A.TXT", "alpha"u8.ToArray());
        return gemdos.Build();
      case "Trsdos":
        var trsdos = new FileSystem.Trsdos.TrsdosWriter();
        trsdos.AddFile("A.TXT", "alpha"u8.ToArray());
        return trsdos.Build();
      case "Qnx4":
        var qnx4 = new FileSystem.Qnx4.Qnx4Writer();
        qnx4.AddFile("a.txt", "alpha"u8.ToArray());
        qnx4.WriteTo(output);
        break;
      case "TiTxt":
        return "@F000\r\n01 02 03\r\nq\r\n"u8.ToArray();
      case "Onnx": // ir_version 8, producer_name "test", graph { name "g" }, opset_import { version 13 }
        return [0x08, 8, 0x12, 4, .. "test"u8, 0x3A, 3, 0x12, 1, (byte)'g', 0x42, 2, 0x10, 13];
      case "MacriumPreX":
        var block = new byte[200];
        block[0] = 0x03;
        block[1] = 200;
        block[7] = 0x10; // 1 MiB once decoded
        return block;
    }
    return output.ToArray();
  }

  [TestCase("Arc")]
  [TestCase("CompactPro")]
  [TestCase("Gemdos")]
  [TestCase("MacriumPreX")]
  [TestCase("Onnx")]
  [TestCase("Qnx4")]
  [TestCase("TiTxt")]
  [TestCase("Trsdos")]
  [Category("HappyPath")]
  public void GivenAWrittenFile_WhenItHasNoSuffix_ThenItIsRecognised(string format)
    => Assert.That(Det.Detect(this.Write("file", Written(format))).ToString(), Is.EqualTo(format));

  // ── the structure behind the hint is damaged ─────────────────────

  [TestCase("Arc", 1, 12)]
  [TestCase("Arc", 2, 0)]
  [TestCase("Arc", 18, 0x7F)]
  [TestCase("CompactPro", 1, 2)]
  [TestCase("CompactPro", 4, 0x7F)]
  [TestCase("Gemdos", 12, 0x77)]
  [TestCase("Gemdos", 13, 3)]
  [TestCase("MacriumPreX", 4, 0x7F)]
  [TestCase("MacriumPreX", 1, 201)]
  [TestCase("Onnx", 1, 99)]
  [TestCase("Onnx", 2, 0x4A)]
  [TestCase("Qnx4", 0x200, 0x2E)]
  [TestCase("TiTxt", 7, 0x5A)]
  [TestCase("Trsdos", TrsdosGat + 2 * 256 + 5, 0x01)]
  [Category("EdgeCase")]
  public void GivenAWrittenFile_WhenItsStructureIsDamaged_ThenTheHintAloneDoesNotNameIt(string format, int offset, int value) {
    var file = Written(format);
    file[offset] = (byte)value;

    Assert.That(Det.Detect(this.Write("file", file)).ToString(), Is.Not.EqualTo(format));
  }

  /// <summary>Behind its own suffix a file still opens as what it is called.</summary>
  [Test, Category("HappyPath")]
  public void GivenAnUnusualFile_WhenItHasItsOwnSuffix_ThenTheSuffixDecides()
    => Assert.That(Det.Detect(this.Write("stream.ts", [0x47, 1, 2, 3, 4])), Is.EqualTo(Det.Format.MpegTs));

  /// <summary>A new format with a one-byte signature has to say how its files are told from noise.</summary>
  [Test, Category("HappyPath")]
  public void GivenEveryRegisteredDescriptor_WhenItHasAHint_ThenItConfirmsHeaders() {
    FormatRegistration.EnsureInitialized();

    var unconfirmed = FormatRegistry.All
      .Where(d => d is not IHeaderConfirmation && d.MagicSignatures.Any(s => s.IsHint))
      .Select(d => d.Id);

    Assert.That(unconfirmed, Is.Empty);
  }

  [Test, Category("HappyPath")]
  public void GivenAMaskedSignature_WhenItsBitsAreCounted_ThenOnlyTheMaskCounts()
    => Assert.Multiple(() => {
      Assert.That(new MagicSignature([0x60, 0, 0, 0], Mask: [0xFF, 0, 0, 0]).IsHint, Is.True);
      Assert.That(new MagicSignature([0x60, 0x10], Mask: [0xFF, 0x7F]).FixedBits, Is.EqualTo(15));
      Assert.That(new MagicSignature([0x1F, 0x8B]).IsHint, Is.False);
    });
}
