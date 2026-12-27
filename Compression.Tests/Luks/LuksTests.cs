using System.Buffers.Binary;
using Compression.Registry;
using FileFormat.Luks;

namespace Compression.Tests.Luks;

[TestFixture]
public class LuksTests {
  internal static byte[] SamplePayload(int sectors, int seed) {
    var data = new byte[sectors * 512];
    new Random(seed).NextBytes(data);
    return data;
  }

  internal static byte[] Create(byte[] payload, string password, int iterations = 1000) {
    using var ms = new MemoryStream();
    LuksVolume.WriteLuks1(ms, payload, password, iterations);
    return ms.ToArray();
  }

  internal static byte[] Decrypt(byte[] image, string password) {
    using var s = new MemoryStream(image);
    var v = LuksVolume.Read(s);
    var key = v.Unlock(s, password);
    using var o = new MemoryStream();
    v.DecryptPayload(s, key, o);
    return o.ToArray();
  }

  [Test]
  public void GivenIeee1619Vector1_WhenXtsEncrypts_ThenTheCiphertextMatches() {
    // XTS-AES-128, key1 = key2 = 0, data unit 0, 32 zero bytes (IEEE P1619/D16 Annex B, vector 1).
    var sector = new byte[512];
    using (var c = new LuksCipher("aes", "xts-plain64", new byte[32]))
      c.Encrypt(sector, 0);
    Assert.That(Convert.ToHexStringLower(sector.AsSpan(0, 32)),
      Is.EqualTo("917cf69ebd68b2ec9b9fe9a3eadda692cd43d2f59598ed858c02c2652fbf922e"));
  }

  [TestCase("xts-plain64", 64)]
  [TestCase("xts-plain", 32)]
  [TestCase("cbc-essiv:sha256", 32)]
  [TestCase("cbc-plain64", 16)]
  public void GivenEachSupportedMode_WhenRoundTripped_ThenIdentical(string mode, int keyBytes) {
    var data = SamplePayload(4, 1);
    var copy = (byte[])data.Clone();
    var key = new byte[keyBytes];
    new Random(2).NextBytes(key);
    using var c = new LuksCipher("aes", mode, key);
    c.Encrypt(copy, 77);
    Assert.That(copy, Is.Not.EqualTo(data));
    c.Decrypt(copy, 77);
    Assert.That(copy, Is.EqualTo(data));
  }

  [Test]
  public void GivenOurLuks1Volume_WhenOpenedWithThePassphrase_ThenThePayloadComesBack() {
    var payload = SamplePayload(64, 3);
    var image = Create(payload, "correct horse");
    Assert.That(image.AsSpan(0, 6).SequenceEqual(LuksVolume.Magic), Is.True);
    Assert.That(BinaryPrimitives.ReadUInt32BigEndian(image.AsSpan(104)), Is.EqualTo(4096));
    Assert.That(image.Length, Is.EqualTo(4096 * 512 + payload.Length));
    Assert.That(Decrypt(image, "correct horse"), Is.EqualTo(payload));
  }

  [Test]
  public void GivenTheWrongPassphrase_WhenUnlocking_ThenInvalidData()
    => Assert.Throws<InvalidDataException>(() => Decrypt(Create(SamplePayload(2, 4), "right"), "wrong"));

  [Test]
  public void GivenNoPassphrase_WhenExtracting_ThenItAsksForOneButMetadataIsWritten() {
    var image = Create(SamplePayload(2, 5), "pw");
    var dir = Path.Combine(Path.GetTempPath(), "cwb-luks-" + Guid.NewGuid().ToString("N"));
    try {
      Assert.Throws<ArchivePasswordException>(() => new LuksFormatDescriptor().Extract(new MemoryStream(image), dir, null, null));
      Assert.That(File.ReadAllText(Path.Combine(dir, "metadata.ini")), Does.Contain("version=1").And.Contain("cipher=aes-xts-plain64"));
    } finally {
      try { Directory.Delete(dir, true); } catch { /* best effort */ }
    }
  }

  [Test]
  public void GivenTheDescriptor_WhenCreatingWithOptions_ThenListAndExtractWork() {
    var payload = SamplePayload(8, 6);
    var path = Path.GetTempFileName();
    var dir = Path.Combine(Path.GetTempPath(), "cwb-luks-" + Guid.NewGuid().ToString("N"));
    try {
      File.WriteAllBytes(path, payload);
      using var ms = new MemoryStream();
      var d = new LuksFormatDescriptor();
      d.Create(ms, [new ArchiveInputInfo(path, "volume.img", false)], new FormatCreateOptions {
        Password = "pw", FormatSpecific = new() { ["Iterations"] = "1000" },
      });
      var listed = d.List(new MemoryStream(ms.ToArray()), null);
      Assert.That(listed.Single(e => e.Name == "volume.img").IsEncrypted, Is.True);
      d.Extract(new MemoryStream(ms.ToArray()), dir, "pw", null);
      Assert.That(File.ReadAllBytes(Path.Combine(dir, "volume.img")), Is.EqualTo(payload));
    } finally {
      File.Delete(path);
      try { Directory.Delete(dir, true); } catch { /* best effort */ }
    }
  }

  [Test]
  public void GivenNoPassphrase_WhenCreating_ThenRefused()
    => Assert.Throws<ArgumentException>(() => new LuksFormatDescriptor().Create(new MemoryStream(), [], new FormatCreateOptions()));

  [Test]
  public void GivenAPartialSector_WhenCreating_ThenRefused()
    => Assert.Throws<ArgumentException>(() => LuksVolume.WriteLuks1(new MemoryStream(), new byte[100], "pw", 1000));

  [Test]
  public void GivenTooFewIterations_WhenCreating_ThenRefused()
    => Assert.Throws<ArgumentOutOfRangeException>(() => LuksVolume.WriteLuks1(new MemoryStream(), new byte[512], "pw", 10));

  [Test]
  public void GivenACorruptKeySlotState_WhenRead_ThenInvalidDataAndListFallsBack() {
    var image = Create(SamplePayload(1, 7), "pw");
    image[208] = 0x12;
    Assert.Throws<InvalidDataException>(() => LuksVolume.Read(new MemoryStream(image)));
    Assert.That(new LuksFormatDescriptor().List(new MemoryStream(image), null).Single().Name, Is.EqualTo("FULL.luks"));
  }

  [Test]
  public void GivenADamagedVolumeKeyDigest_WhenUnlocking_ThenNoSlotOpens() {
    var image = Create(SamplePayload(1, 8), "pw");
    image[112] ^= 1;
    Assert.Throws<InvalidDataException>(() => Decrypt(image, "pw"));
  }

  [Test]
  public void GivenNoMagic_WhenRead_ThenInvalidData()
    => Assert.Throws<InvalidDataException>(() => LuksVolume.Read(new MemoryStream(new byte[1024])));

  [Test]
  public void GivenAnUnsupportedCipher_WhenConstructing_ThenNotSupported()
    => Assert.Throws<NotSupportedException>(() => new LuksCipher("anubis", "xts-plain64", new byte[64]));

  /// <summary>
  /// SHA-256 of 8 KiB encrypted from IV sector 0x1_0000_0005 on, as libgcrypt 1.12.5 (every row) and
  /// the Linux 7.3 kernel's crypto API (the XTS rows) encrypt it; see ReferenceVectors/README.md.
  /// </summary>
  [TestCase("aes", "xts-plain64", 64, 512, "d4555ead547f9b1fdc66eb433b661cb21f8edd4bcbe3ca96474c7edb4fc8817e")]
  [TestCase("aes", "xts-plain64", 64, 4096, "424c6139b6deadec5f2dee195d5289d92dae9ebe391764e7eae7231d3116db53")]
  [TestCase("aes", "xts-plain", 32, 512, "da6126105ecff4c6f0305b4784412cc36da087d11a96b0902dd9a34e66f2c460")]
  [TestCase("aes", "cbc-essiv:sha256", 32, 512, "10bdfee3c30f9127ee6188e96a0cae3726d8c6e4b2c35529f836c718140cb248")]
  [TestCase("aes", "cbc-plain64", 16, 4096, "fbe7ce076457715fb2175235be9db061727895a5f933d1592e4dc455e4f5676e")]
  [TestCase("aes", "cbc-plain", 24, 512, "c74798c952ac8f1bfe086612f1560e6f24abb26d14b2817d1ccf1529e879ed36")]
  [TestCase("serpent", "xts-plain64", 64, 512, "8e91900c1fc7bea324666733ea016e5a1d6040e4be75d332f3633312bc494c4e")]
  [TestCase("serpent", "xts-plain64", 64, 4096, "d8862b6ac668595c8a7d77f9718b05083304d4eb28ffed0e2c80e15f717941c5")]
  [TestCase("serpent", "xts-plain", 32, 512, "57065cd143ad498bba4ac76306a09b7431080e668daf2101b85decb038e599ec")]
  [TestCase("serpent", "cbc-essiv:sha256", 32, 512, "e22f78eae5dfbac696d7cfb0559fd3fe1c080aaf5b046a654780f5dbd8cb4582")]
  [TestCase("serpent", "cbc-plain64", 16, 4096, "3e51bfe9e54850bda6e43aa464b76d5ad1cdb80cda27ed5e039879134223db76")]
  [TestCase("serpent", "cbc-plain", 24, 512, "a26f61cf9d6f9930e4f844381999affedb4476b510eeb558f18ce74701bc1b89")]
  [TestCase("twofish", "xts-plain64", 64, 512, "16cdf56ab28a9f24f75f274d97487864cea20ec2df01e8ce54b2f66aad446c67")]
  [TestCase("twofish", "xts-plain64", 64, 4096, "52b3f7f860247ac026999e67a9d45aad316cf8d8c226f924454cf2240ab1c626")]
  [TestCase("twofish", "xts-plain", 32, 512, "e0a65e4e01ce7b49ca304c04cc9cfe3aa2fdfc25660d04c35b1cbfdb8df06ac2")]
  [TestCase("twofish", "cbc-essiv:sha256", 32, 512, "3ce55738e45a813c2fd1d5dcb187326e412d03b76b173488cba1cd5beea64cb8")]
  [TestCase("twofish", "cbc-plain64", 16, 4096, "b3a35483154ffd5ce6b19c4c3ae14867e3f60d5b56d752f37ff9033c27b9c993")]
  [TestCase("twofish", "cbc-plain", 32, 512, "9ff63fd4f8fca88f4d6714ade243d15ace080dcde9e6bba8ce60e4728b8912fb")]
  [TestCase("camellia", "xts-plain64", 64, 512, "b3e4b8e1023e87779120bb6ced9864cf6406b57ec735ad9b74ecd815810b9b21")]
  [TestCase("camellia", "xts-plain64", 64, 4096, "74c04b4e3eeacdd234f7e434b653aa31fc3222ff98999101a69d654f09e3721c")]
  [TestCase("camellia", "xts-plain", 32, 512, "708fb1f397de5374309d67711272f89d54f05402a6ec762130813519da9922a7")]
  [TestCase("camellia", "cbc-essiv:sha256", 32, 512, "f5fb88807d4649a1a84d2b745a5d7d2044c295deda9fe44bd484b3a8ce69cf49")]
  [TestCase("camellia", "cbc-plain64", 16, 4096, "c47bce473802a613b3dd20ac33f2dcf1322fdbbf3a1862edb70674da02802e3a")]
  [TestCase("camellia", "cbc-plain", 24, 512, "99600124e0fbd9c82b1e556688b165ff6e0dd459d02a6a7e7a6ca0fad3819b09")]
  public void GivenLibgcryptAndKernelOutput_WhenWeEncryptAndDecrypt_ThenBothDirectionsMatch(string cipher, string mode, int keyBytes, int sectorSize, string sha256) {
    var key = Enumerable.Range(0, keyBytes).Select(static i => (byte)(i * 7 + 3)).ToArray();
    var plain = Enumerable.Range(0, 8192).Select(static i => (byte)(i * i + i / 256)).ToArray();
    var data = (byte[])plain.Clone();
    using var c = new LuksCipher(cipher, mode, key);
    c.Encrypt(data, 0x1_0000_0005, sectorSize);
    Assert.That(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(data)), Is.EqualTo(sha256));
    c.Decrypt(data, 0x1_0000_0005, sectorSize);
    Assert.That(data, Is.EqualTo(plain));
  }

  private static byte[] Reference(string name) {
    using var s = typeof(LuksTests).Assembly.GetManifestResourceStream($"Luks.{name}.luks.gz")!;
    using var gz = new System.IO.Compression.GZipStream(s, System.IO.Compression.CompressionMode.Decompress);
    using var ms = new MemoryStream();
    gz.CopyTo(ms);
    return ms.ToArray();
  }

  /// <summary>Volumes cryptsetup 2.8.9 formatted, their payload encrypted by the kernel; see ReferenceVectors/README.md.</summary>
  [TestCase("serpent-ripemd160", 1, "serpent")]
  [TestCase("twofish-whirlpool", 1, "twofish")]
  [TestCase("camellia-sha512", 2, "camellia")]
  public void GivenACryptsetupReferenceVolume_WhenOpened_ThenThePayloadMatches(string name, int version, string cipher) {
    var image = Reference(name);
    var volume = LuksVolume.Read(new MemoryStream(image));
    Assert.That((volume.Version, volume.Cipher, volume.CipherMode), Is.EqualTo((version, cipher, "xts-plain64")));
    Assert.That(Decrypt(image, "cwb reference passphrase"), Is.EqualTo(Enumerable.Range(0, 8192).Select(static i => (byte)(i * 31 + (i >> 8) * 7)).ToArray()));
    Assert.Throws<InvalidDataException>(() => Decrypt(image, "another passphrase"));
  }

  [Test]
  public void GivenEachCipherAndVersion_WhenCreatedThroughTheDescriptor_ThenItsHeaderNamesItAndThePayloadComesBack(
      [Values("aes", "serpent", "twofish", "camellia")] string cipher, [Values("1", "2")] string version, [Values] bool byMethod) {
    var payload = SamplePayload(8, 9);
    var options = new FormatCreateOptions(byMethod ? $"{cipher}-xts-plain64" : null) {
      Password = "pw", FormatSpecific = new() { ["Iterations"] = "1000", ["Version"] = version },
    };
    if (!byMethod) options.FormatSpecific["Cipher"] = cipher;
    using var ms = new MemoryStream();
    new LuksFormatDescriptor().Create(ms, [ArchiveInputInfo.InMemory("volume.img", payload)], options);
    var volume = LuksVolume.Read(ms);
    Assert.That((volume.Version.ToString(), volume.Cipher, volume.KeySlots[0].Cipher), Is.EqualTo((version, cipher, cipher)));
    Assert.That(Decrypt(ms.ToArray(), "pw"), Is.EqualTo(payload));
  }

  [Test]
  public void GivenAnUnknownCipher_WhenCreating_ThenRefusedBeforeAnythingIsWritten() {
    using var ms = new MemoryStream();
    var options = new FormatCreateOptions { Password = "pw", FormatSpecific = new() { ["Cipher"] = "anubis" } };
    Assert.Throws<ArgumentException>(() => new LuksFormatDescriptor().Create(ms, [ArchiveInputInfo.InMemory("volume.img", new byte[512])], options));
    Assert.That(ms.Length, Is.Zero);
  }

  [TestCase("0000")]
  [TestCase("9999")]
  public void GivenALuks2SectorSizeNoKernelUses_WhenRead_ThenInvalidData(string size) {
    var image = Reference("camellia-sha512");
    var json = System.Text.Encoding.ASCII.GetString(image, 4096, 12288);
    var at = json.IndexOf("\"sector_size\":4096", StringComparison.Ordinal);
    Assert.That(at, Is.Positive);
    System.Text.Encoding.ASCII.GetBytes(size == "0000" ? "   0" : size).CopyTo(image, 4096 + at + "\"sector_size\":".Length);
    image.AsSpan(448, 64).Clear();
    System.Security.Cryptography.SHA256.HashData(image.AsSpan(0, 16384)).CopyTo(image, 448);
    Assert.That(() => LuksVolume.Read(new MemoryStream(image)), Throws.TypeOf<InvalidDataException>().With.Message.Contains("sector size"));
  }

  [TestCase(8, "anubis")]
  [TestCase(72, "tiger")]
  public void GivenAKeySlotWeCannotOpen_WhenUnlocking_ThenItIsUnsupportedRatherThanAWrongPassphrase(int field, string name) {
    var image = Create(SamplePayload(1, 10), "pw");
    image.AsSpan(field, 32).Clear();
    System.Text.Encoding.ASCII.GetBytes(name).CopyTo(image, field);
    using var s = new MemoryStream(image);
    Assert.That(() => LuksVolume.Read(s).TryUnlock(s, "pw"), Throws.TypeOf<NotSupportedException>().With.Message.Contains(name));
  }
}

/// <summary>
/// cryptsetup as the oracle, both ways: it opens our LUKS1 volumes (header, key slot, volume-key
/// digest) and its device-mapper view of them is our plaintext; and volumes it formats — LUKS1
/// and LUKS2, XTS and CBC-ESSIV, PBKDF2 key slots — decrypt with our reader to what was written
/// through its mapping. Needs root for the mapping (sudo). Skipped when cryptsetup is absent
/// unless <c>CWB_REQUIRE_CRYPTSETUP=1</c>.
/// </summary>
[TestFixture]
[Category("ExternalInterop")]
public class LuksExternalConformanceTests {
  private const string Passphrase = "cwb oracle passphrase";

  private static void RequireCryptsetup() {
    if (FsInteropToolbox.WslAvailable && FsInteropToolbox.WslHasTool("cryptsetup"))
      return;
    const string hint = "cryptsetup not installed: `sudo apt-get install -y cryptsetup-bin`.";
    if (Environment.GetEnvironmentVariable("CWB_REQUIRE_CRYPTSETUP") == "1") Assert.Fail(hint);
    Assert.Ignore(hint);
  }

  private static (string StdOut, string StdErr, int ExitCode) Run(string command) {
    var r = FsInteropToolbox.RunWsl(command);
    TestContext.Out.WriteLine($"{command} -> {r.ExitCode}\n{r.StdOut}\n{r.StdErr}");
    return r;
  }

  private static string Sudo(string command) => $"echo 1234 | sudo -S -p '' {command}";

  private string _tmp = null!;

  [SetUp]
  public void SetUp() {
    this._tmp = Path.Combine(Path.GetTempPath(), "cwb-luksx-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(this._tmp);
  }

  [TearDown]
  public void TearDown() {
    try { Directory.Delete(this._tmp, recursive: true); } catch { /* best effort */ }
  }

  /// <summary>Opens <paramref name="image"/> through device-mapper and copies the plaintext out (or in).</summary>
  private static (string Out, int Exit) ThroughMapping(string image, string passFile, string action) {
    var name = "cwb" + Guid.NewGuid().ToString("N")[..10];
    var r = Run(Sudo($"cryptsetup open --type luks --key-file {passFile} {image} {name}") + " && " +
                Sudo($"sh -c '{action.Replace("MAPPER", "/dev/mapper/" + name)}'") + "; rc=$?; " +
                Sudo($"cryptsetup close {name}") + "; exit $rc");
    return (r.StdOut + r.StdErr, r.ExitCode);
  }

  private string PassFile() {
    var p = Path.Combine(this._tmp, "pass.txt");
    File.WriteAllText(p, Passphrase);
    return FsInteropToolbox.WinToWsl(p);
  }

  [TestCase("aes", "sha256")]
  [TestCase("serpent", "ripemd160")]
  [TestCase("twofish", "whirlpool")]
  [TestCase("camellia", "sha512")]
  public void GivenOurLuks1Volume_WhenCryptsetupOpensIt_ThenItsMappingIsOurPlaintext(string cipher, string hash) {
    RequireCryptsetup();
    var payload = LuksTests.SamplePayload(256, 11);
    var image = Path.Combine(this._tmp, "ours.luks");
    using (var fs = File.Create(image))
      LuksVolume.WriteLuks1(fs, payload, Passphrase, 1000, hash, cipher: cipher);
    var wslImage = FsInteropToolbox.WinToWsl(image);

    var dump = Run($"cryptsetup luksDump {wslImage}");
    Assert.That(dump.ExitCode, Is.EqualTo(0), "luksDump refused our header");
    Assert.That(dump.StdOut, Does.Contain("Version:").And.Contain(cipher).And.Contain(hash));
    var test = Run($"cryptsetup open --test-passphrase --key-file {this.PassFile()} {wslImage}");
    Assert.That(test.ExitCode, Is.EqualTo(0), "cryptsetup does not accept our key slot");

    var outFile = Path.Combine(this._tmp, "plain.bin");
    var (_, exit) = ThroughMapping(wslImage, this.PassFile(), $"cat MAPPER > {FsInteropToolbox.WinToWsl(outFile)}");
    Assert.That(exit, Is.EqualTo(0));
    Assert.That(File.ReadAllBytes(outFile), Is.EqualTo(payload));
  }

  [TestCase("pbkdf2", "aes")]
  [TestCase("argon2id", "aes")]
  [TestCase("pbkdf2", "serpent")]
  [TestCase("argon2id", "twofish")]
  [TestCase("pbkdf2", "camellia")]
  public void GivenOurLuks2Volume_WhenCryptsetupOpensIt_ThenItsMappingIsOurPlaintext(string kdf, string cipher) {
    RequireCryptsetup();
    var payload = LuksTests.SamplePayload(256, 12);
    var image = Path.Combine(this._tmp, "ours2.luks");
    using (var fs = File.Create(image))
      LuksVolume.WriteLuks2(fs, payload, Passphrase, kdf == "pbkdf2" ? LuksKdf.Pbkdf2(1000) : LuksKdf.Argon2id(2, 8192, 2), label: "cwb", digestIterations: 1000, cipher: cipher);
    var wslImage = FsInteropToolbox.WinToWsl(image);

    var dump = Run($"cryptsetup luksDump {wslImage}");
    Assert.That(dump.ExitCode, Is.EqualTo(0), "luksDump refused our LUKS2 header");
    Assert.That(dump.StdOut, Does.Match(@"Version:\s+2").And.Contain(kdf).And.Contain("cwb").And.Contain($"{cipher}-xts-plain64"));
    Assert.That(dump.StdErr, Does.Not.Contain("orrupt").And.Not.Contain("checksum"), "cryptsetup distrusts one of our two headers");
    var test = Run($"cryptsetup open --test-passphrase --key-file {this.PassFile()} {wslImage}");
    Assert.That(test.ExitCode, Is.EqualTo(0), "cryptsetup does not accept our LUKS2 key slot");

    var outFile = Path.Combine(this._tmp, "plain2.bin");
    var (_, exit) = ThroughMapping(wslImage, this.PassFile(), $"cat MAPPER > {FsInteropToolbox.WinToWsl(outFile)}");
    Assert.That(exit, Is.EqualTo(0));
    Assert.That(File.ReadAllBytes(outFile), Is.EqualTo(payload));
  }

  /// <summary>
  /// The kernel as the filesystem oracle through both encryption layers: cryptsetup formats a
  /// LUKS2 volume, the kernel builds FAT inside it and stores a file; we mount that through the
  /// passphrase, read the file, write another, and the kernel reads ours back through
  /// cryptsetup's mapping after <c>fsck.vfat</c> finds nothing to repair.
  /// </summary>
  [Test]
  public void GivenAKernelWrittenFilesystemInLuks2_WhenWeMountItWritable_ThenBothSidesSeeEachOthersFiles() {
    RequireCryptsetup();
    var image = Path.Combine(this._tmp, "fs.luks");
    var wslImage = FsInteropToolbox.WinToWsl(image);
    var theirs = Path.Combine(this._tmp, "theirs.txt");
    File.WriteAllText(theirs, "written by the kernel");
    Assert.That(Run($"truncate -s 24M {wslImage} && cryptsetup luksFormat -q --type luks2 --pbkdf pbkdf2 --pbkdf-force-iterations 1000 " +
                    $"--key-file {this.PassFile()} {wslImage}").ExitCode, Is.EqualTo(0), "luksFormat failed");
    var mnt = "/tmp/cwb-mnt-" + Guid.NewGuid().ToString("N")[..8];
    var (log, exit) = ThroughMapping(wslImage, this.PassFile(),
      $"mkfs.vfat MAPPER >/dev/null && mkdir -p {mnt} && mount MAPPER {mnt} && cp {FsInteropToolbox.WinToWsl(theirs)} {mnt}/THEIRS.TXT && umount {mnt} && rmdir {mnt}");
    Assert.That(exit, Is.EqualTo(0), log);

    var ours = "written through our encrypted mount"u8.ToArray();
    using (var stream = new FileStream(image, FileMode.Open, FileAccess.ReadWrite)) {
      Compression.Lib.FormatRegistration.EnsureInitialized();
      using var session = Compression.Mounting.MountNamespaceResolver.Open("Luks", stream, new FilesystemOpenOptions(ReadOnly: false, LeaveOpen: true), Passphrase);
      var their = session.Lookup(session.RootNodeId, "THEIRS.TXT");
      Assert.That(their, Is.Not.Null, "the kernel's file is missing from our view");
      using (var handle = session.OpenFile(their!.Value, FileAccess.Read)) {
        var buffer = new byte[handle.Length];
        handle.Read(0, buffer);
        Assert.That(System.Text.Encoding.ASCII.GetString(buffer), Is.EqualTo("written by the kernel"));
      }
      var node = session.CreateFile(session.RootNodeId, "OURS.TXT");
      using (var handle = session.OpenFile(node, FileAccess.ReadWrite))
        handle.Write(0, ours);
      session.Flush();
    }

    var back = Path.Combine(this._tmp, "back.txt");
    (log, exit) = ThroughMapping(wslImage, this.PassFile(),
      $"fsck.vfat -n MAPPER && mkdir -p {mnt} && mount -o ro MAPPER {mnt} && cp {mnt}/OURS.TXT {FsInteropToolbox.WinToWsl(back)}; rc=$?; umount {mnt}; rmdir {mnt}; exit $rc");
    Assert.That(exit, Is.EqualTo(0), log);
    Assert.That(File.ReadAllBytes(back), Is.EqualTo(ours));
  }

  [TestCase("luks1", "aes-xts-plain64", 512)]
  [TestCase("luks1", "aes-cbc-essiv:sha256", 256)]
  [TestCase("luks2", "aes-xts-plain64", 512)]
  [TestCase("luks2", "aes-xts-plain64", 256)]
  [TestCase("luks2-argon2id", "aes-xts-plain64", 512)]
  [TestCase("luks2-argon2i", "aes-xts-plain64", 256)]
  [TestCase("luks1", "serpent-xts-plain64", 512, "ripemd160")]
  [TestCase("luks1", "twofish-cbc-essiv:sha256", 256, "whirlpool")]
  [TestCase("luks1", "serpent-cbc-plain64", 128)]
  [TestCase("luks1", "camellia-cbc-plain", 192)]
  [TestCase("luks2", "twofish-xts-plain64", 512)]
  [TestCase("luks2", "camellia-xts-plain64", 256, "sha512")]
  [TestCase("luks2-argon2id", "serpent-xts-plain64", 512)]
  public void GivenACryptsetupVolume_WhenWeOpenIt_ThenThePlaintextMatches(string type, string cipher, int keyBits, string hash = "sha256") {
    RequireCryptsetup();
    var image = Path.Combine(this._tmp, "theirs.luks");
    var wslImage = FsInteropToolbox.WinToWsl(image);
    var payload = LuksTests.SamplePayload(1024, keyBits + type.Length);
    var plain = Path.Combine(this._tmp, "plain.bin");
    File.WriteAllBytes(plain, payload);

    var pbkdf = type switch {
      "luks2" => "--type luks2 --pbkdf pbkdf2 --pbkdf-force-iterations 1000 ",
      "luks2-argon2id" => "--type luks2 --pbkdf argon2id --pbkdf-memory 1024 --pbkdf-parallel 2 --pbkdf-force-iterations 4 ",
      "luks2-argon2i" => "--type luks2 --pbkdf argon2i --pbkdf-memory 2048 --pbkdf-parallel 1 --pbkdf-force-iterations 4 ",
      _ => "--type luks1 --pbkdf-force-iterations 1000 ",
    };
    Assert.That(Run($"truncate -s 20M {wslImage} && cryptsetup luksFormat -q {pbkdf}" +
                    $"-c {cipher} -s {keyBits} --hash {hash} --key-file {this.PassFile()} {wslImage}").ExitCode, Is.EqualTo(0), "luksFormat failed");
    var (_, exit) = ThroughMapping(wslImage, this.PassFile(), $"dd if={FsInteropToolbox.WinToWsl(plain)} of=MAPPER bs=512 conv=notrunc status=none");
    Assert.That(exit, Is.EqualTo(0), "writing through the mapping failed");

    var image2 = File.ReadAllBytes(image);
    var ours = LuksTests.Decrypt(image2, Passphrase);
    Assert.That(ours.AsSpan(0, payload.Length).SequenceEqual(payload), Is.True, "our decryption differs from what cryptsetup encrypted");
  }
}
