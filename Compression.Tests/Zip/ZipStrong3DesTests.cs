using System.Buffers.Binary;
using FileFormat.Zip;

namespace Compression.Tests.Zip;

/// <summary>
/// PKWARE Strong Encryption with a password and three-key 3DES (algorithm 0x6603, 168-bit).
/// Real archives PKZIP 14.40 wrote (<c>pkzipc -add -cryptalgorithm=3des,168 -passphrase=secret123</c>)
/// pin the reader: set <c>CWB_PKZIP_SAMPLES</c> to a folder holding them next to the files they
/// were made from (<c>a.txt</c>, <c>b.bin</c>, <c>num.txt</c>). They come from an evaluation copy, so
/// they are not committed. The reverse direction (PKZIP extracting what we write) is recorded in
/// docs/ZIP-STRONG-3DES-ON-DISK.md.
/// </summary>
[TestFixture]
public class ZipStrong3DesTests {

  private const string Password = "secret123";
  private static readonly byte[] Pattern = [.. Enumerable.Range(0, 5000).Select(i => (byte)(i * 31 % 251))];

  private static MemoryStream Write(params (string Name, byte[] Data, ZipCompressionMethod Method)[] files) {
    var ms = new MemoryStream();
    using (var w = new ZipWriter(ms, leaveOpen: true, password: Password, encryptionMethod: ZipEncryptionMethod.PkwareStrong3Des168))
      foreach (var (name, data, method) in files)
        w.AddEntry(name, data, method);
    ms.Position = 0;
    return ms;
  }

  [TestCase(ZipCompressionMethod.Store)]
  [TestCase(ZipCompressionMethod.Deflate)]
  [Category("RoundTrip")]
  public void GivenA3DesEntry_WhenReadWithThePassword_ThenTheContentComesBack(ZipCompressionMethod method) {
    using var ms = Write(("b.bin", Pattern, method));
    using var r = new ZipReader(ms, password: Password);
    Assert.That(r.ExtractEntry(r.Entries[0]), Is.EqualTo(Pattern));
  }

  [TestCase(0)]
  [TestCase(7)]
  [TestCase(8)]
  [TestCase(9)]
  [Category("Boundary")]
  public void GivenPayloadsAroundThe3DesBlockSize_WhenRoundTripped_ThenPaddingIsStrippedExactly(int length) {
    var data = Enumerable.Range(0, length).Select(i => (byte)i).ToArray();
    var payload = ZipStrongEncryption.Encrypt(data, Password, ZipStrongEncryption.Alg3Des168);
    Assert.That(ZipStrongEncryption.Decrypt(payload, Password, 0, data.Length), Is.EqualTo(data));
  }

  [Test, Category("HappyPath")]
  public void GivenOur3DesArchive_WhenHeadersAreInspected_ThenTheyNameAlgorithm6603AndVersion50() {
    using var ms = Write(("a.txt", "x"u8.ToArray(), ZipCompressionMethod.Store));
    var bytes = ms.ToArray();
    Assert.That(BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(4)), Is.EqualTo(50), "version needed");
    Assert.That(BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(6)) & 0x41, Is.EqualTo(0x41));
    using var r = new ZipReader(new MemoryStream(bytes), password: Password);
    Assert.That(ZipStrongEncryption.AlgorithmOf(r.Entries[0].ExtraField), Is.EqualTo(ZipStrongEncryption.Alg3Des168));
  }

  [Test, Category("Exception")]
  public void GivenTheWrongPassword_WhenA3DesEntryIsExtracted_ThenItIsRefused() {
    using var ms = Write(("b.bin", Pattern, ZipCompressionMethod.Deflate));
    using var r = new ZipReader(ms, password: "secret124");
    Assert.Throws<InvalidDataException>(() => r.ExtractEntry(r.Entries[0]));
  }

  [Test, Category("Exception")]
  public void GivenA3DesPayloadCutMidBlock_WhenDecrypted_ThenItIsRefused() {
    var payload = ZipStrongEncryption.Encrypt(Pattern, Password, ZipStrongEncryption.Alg3Des168);
    Assert.Throws<InvalidDataException>(() => ZipStrongEncryption.Decrypt(payload.AsSpan(0, payload.Length - 3), Password, 0, Pattern.Length));
  }

  [Test, Category("Exception")]
  public void GivenTwoKey3Des_WhenDecrypted_ThenItIsNotSupported() {
    var payload = ZipStrongEncryption.Encrypt(Pattern, Password, ZipStrongEncryption.Alg3Des168);
    BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(24), 0x6609);
    Assert.Throws<NotSupportedException>(() => ZipStrongEncryption.Decrypt(payload, Password, 0, Pattern.Length));
  }

  private static string? Samples() {
    var dir = Environment.GetEnvironmentVariable("CWB_PKZIP_SAMPLES");
    return string.IsNullOrEmpty(dir) || !Directory.Exists(dir) ? null : dir;
  }

  [TestCase("p_3des_168.zip")]
  [TestCase("s_3des_168.zip")]
  [TestCase("p_aes_128.zip")]
  [TestCase("p_aes_256.zip")]
  [Category("ThemVsUs")]
  public void GivenAnArchivePkzipWrote_WhenReadWithThePassphrase_ThenEveryMemberEqualsItsSource(string name) {
    if (Samples() is not { } dir) {
      Assert.Ignore("CWB_PKZIP_SAMPLES is not set.");
      return;
    }

    var path = Path.Combine(dir, name);
    if (!File.Exists(path)) Assert.Ignore($"{name} is not in CWB_PKZIP_SAMPLES.");
    using var r = new ZipReader(File.OpenRead(path), password: Password);
    Assert.That(r.Entries, Is.Not.Empty);
    foreach (var e in r.Entries)
      Assert.That(r.ExtractEntry(e), Is.EqualTo(File.ReadAllBytes(Path.Combine(dir, e.FileName))), e.FileName);
  }

  /// <summary>
  /// PKZIP extracts what we write. Runs <c>pkzipc.exe</c> under wine in WSL from the prefix named by
  /// <c>CWB_PKZIPC_PREFIX</c> (a WSL path holding <c>drive_c/Program Files/PKWARE/PKZIPC</c>).
  /// </summary>
  [TestCase(ZipEncryptionMethod.PkwareStrong3Des168)]
  [TestCase(ZipEncryptionMethod.PkwareStrongAes256)]
  [Category("ExternalInterop")]
  public void GivenOurStrongEncryptedArchive_WhenPkzipExtractsIt_ThenEveryMemberComesBack(ZipEncryptionMethod encryption) {
    var prefix = Environment.GetEnvironmentVariable("CWB_PKZIPC_PREFIX");
    if (string.IsNullOrEmpty(prefix)) Assert.Ignore("CWB_PKZIPC_PREFIX is not set.");
    if (OperatingSystem.IsWindows() && !FsInteropToolbox.WslAvailable) Assert.Ignore("WSL is not available.");
    if (prefix.Contains(':')) prefix = FsInteropToolbox.WinToWsl(prefix).Trim('\''); // a Windows path to the prefix

    var dir = Directory.CreateTempSubdirectory("cwb_pkzipc_").FullName;
    try {
      var text = "PKZIP reads our strong encryption\n"u8.ToArray();
      var zip = Path.Combine(dir, "ours.zip");
      using (var fs = File.Create(zip))
      using (var w = new ZipWriter(fs, leaveOpen: true, password: Password, encryptionMethod: encryption)) {
        w.AddEntry("a.txt", text, ZipCompressionMethod.Store);
        w.AddEntry("b.bin", Pattern, ZipCompressionMethod.Deflate);
      }

      var outDir = Path.Combine(dir, "out");
      Directory.CreateDirectory(outDir);
      var pkzipc = $"{prefix}/drive_c/Program Files/PKWARE/PKZIPC/pkzipc.exe";
      var r = FsInteropToolbox.RunWsl(
        $"cd '{FsInteropToolbox.WinToWsl(outDir)}' && WINEPREFIX='{prefix}' WINEDEBUG=-all timeout 120 wine '{pkzipc}' -extract -passphrase={Password} -overwrite=all ../ours.zip < /dev/null"); // pkzipc takes a leading '/' for an option
      Assert.That(File.Exists(Path.Combine(outDir, "a.txt")), $"pkzipc extracted nothing:\n{r.StdOut}\n{r.StdErr}");
      Assert.That(File.ReadAllBytes(Path.Combine(outDir, "a.txt")), Is.EqualTo(text));
      Assert.That(File.ReadAllBytes(Path.Combine(outDir, "b.bin")), Is.EqualTo(Pattern));
    } finally {
      try { Directory.Delete(dir, true); } catch { /* best effort */ }
    }
  }

  [Test, Category("ThemVsUs")]
  public void GivenAnArchivePkzipWrote_WhenReadWithTheWrongPassphrase_ThenItIsRefused() {
    if (Samples() is not { } dir || !File.Exists(Path.Combine(dir, "p_3des_168.zip"))) {
      Assert.Ignore("CWB_PKZIP_SAMPLES does not hold p_3des_168.zip.");
      return;
    }

    using var r = new ZipReader(File.OpenRead(Path.Combine(dir, "p_3des_168.zip")), password: "secret124");
    Assert.Throws<InvalidDataException>(() => r.ExtractEntry(r.Entries[0]));
  }
}
