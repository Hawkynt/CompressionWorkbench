using Compression.Registry;
using FileFormat.StuffItX;

namespace Compression.Tests.StuffItX;

/// <summary>
/// Password-protected StuffIt X archives we write: one cipher layer (AES-256, Blowfish, DES or RC4)
/// over the coded data stream, as StuffIt Deluxe 2009/2010 write them (see ReferenceVectors). These
/// tests pin the round trip through our reader; StuffIt Expander's check of the same archives is in
/// <see cref="StuffItXExpanderOracleTests"/>.
/// </summary>
[TestFixture]
public class StuffItXEncryptionWriterTests {
  private const string Password = StuffItXExpanderOracleTests.Password;

  private static byte[] Write(StuffItXCompression compression, StuffItXCipher cipher, string? password = Password)
    => StuffItXExpanderOracleTests.Write(compression, password, cipher);

  private static IEnumerable<TestCaseData> Combinations()
    => from cipher in Enum.GetValues<StuffItXCipher>()
       from compression in new[] { StuffItXCompression.Store, StuffItXCompression.Deflate, StuffItXCompression.Darkhorse, StuffItXCompression.Iron }
       select new TestCaseData(compression, cipher).SetName($"Given{cipher}Over{compression}_WhenWrittenAndRead_ThenEveryFileComesBack");

  [TestCaseSource(nameof(Combinations))]
  [Category("RoundTrip")]
  public void GivenACipher_WhenWrittenAndRead_ThenEveryFileComesBack(StuffItXCompression compression, StuffItXCipher cipher) {
    using var r = new StuffItXReader(new MemoryStream(Write(compression, cipher)), password: Password);
    foreach (var input in StuffItXExpanderOracleTests.Inputs().Where(i => i.Data != null)) {
      var e = r.Entries.Single(x => x.FullPath == input.Path);
      Assert.That(e.IsEncrypted, Is.True);
      Assert.That(r.Extract(e), Is.EqualTo(input.Data), input.Path);
    }
  }

  [TestCase(StuffItXCipher.Aes256, "AES-256")]
  [TestCase(StuffItXCipher.Blowfish, "Blowfish")]
  [TestCase(StuffItXCipher.Des, "DES")]
  [TestCase(StuffItXCipher.Rc4, "RC4")]
  [Category("HappyPath")]
  public void GivenACipher_WhenListed_ThenTheMethodNamesIt(StuffItXCipher cipher, string name) {
    using var r = new StuffItXReader(new MemoryStream(Write(StuffItXCompression.Deflate, cipher)), password: Password);
    Assert.That(r.Entries.First(e => !e.IsDirectory).Method, Is.EqualTo("Deflate+" + name));
  }

  [Test, Category("HappyPath")]
  public void GivenTheSameInputTwice_WhenEncrypted_ThenTheStreamsDifferByTheirRandomIv() =>
    Assert.That(Write(StuffItXCompression.Store, StuffItXCipher.Aes256), Is.Not.EqualTo(Write(StuffItXCompression.Store, StuffItXCipher.Aes256)));

  [Test, Category("Exception")]
  public void GivenTheWrongPassword_WhenExtracted_ThenItIsRefused() {
    using var r = new StuffItXReader(new MemoryStream(Write(StuffItXCompression.Deflate, StuffItXCipher.Aes256)), password: "not it");
    Assert.That(() => r.Extract(r.Entries.First(e => !e.IsDirectory)), Throws.InstanceOf<ArchivePasswordException>());
  }

  [TestCase("aes")]
  [TestCase("blowfish")]
  [TestCase("des")]
  [TestCase("rc4")]
  [Category("HappyPath")]
  public void GivenPasswordAndCipher_WhenCreatedThroughTheDescriptor_ThenTheArchiveReadsBackWithThePassword(string cipher) {
    using var ms = new MemoryStream();
    new StuffItXFormatDescriptor().Create(ms, [ArchiveInputInfo.InMemory("a.txt", "abc"u8.ToArray())],
      new FormatCreateOptions { Password = Password, EncryptionMethod = cipher });
    ms.Position = 0;
    using var r = new StuffItXReader(ms, password: Password);
    Assert.That(r.Entries.Single().IsEncrypted, Is.True);
    Assert.That(r.Extract(r.Entries.Single()), Is.EqualTo("abc"u8.ToArray()));
  }
}
