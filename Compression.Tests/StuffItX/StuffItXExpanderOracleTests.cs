using System.Security.Cryptography;
using FileFormat.StuffItX;

namespace Compression.Tests.StuffItX;

/// <summary>
/// StuffIt Expander 2011 for Windows (15.0.8, run under wine on a private X display, see
/// tools/foreign-os-oracles/stuffit-expander.sh) as the oracle for the archives we write. The test
/// with <c>CWB_SITX_EXPORT</c> writes the set; the script expands each archive into
/// <c>&lt;CWB_SITX_EXPANDED&gt;/&lt;name&gt;</c>; the comparison test checks every file, its folder
/// included, byte for byte.
/// </summary>
[TestFixture]
[Category("ExternalInterop")]
public class StuffItXExpanderOracleTests {
  private static readonly DateTime When = new(2011, 3, 4, 5, 6, 7, DateTimeKind.Utc);

  internal static List<StuffItXWriter.Input> Inputs() => [
    new("hello.txt", "hello sitx for StuffIt Expander\n"u8.ToArray(), When),
    new("docs/fox.txt", System.Text.Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("The quick brown fox jumps over the lazy dog.\n", 300))), When),
    new("docs/deep/noise.bin", Noise(70_001), When), // more than one 64 KiB block
    new("docs/words.txt", Words(90_000), When), // text a Burrows-Wheeler coder wins on, so Blend picks Cyanide
    new("empty dir", null, When),
  ];

  /// <summary>Pseudo-random English-like text: words drawn from a small vocabulary.</summary>
  internal static byte[] Words(int n) {
    string[] vocabulary = ["the", "archive", "stream", "block", "of", "and", "a", "coder", "data", "stuffit", "expander", "rank",
      "symbol", "model", "is", "to", "in", "with", "byte", "file", "folder", "sorted", "context", "range"];
    var random = new Random(5);
    var sb = new System.Text.StringBuilder(n + 16);
    while (sb.Length < n) {
      sb.Append(vocabulary[random.Next(vocabulary.Length)]);
      sb.Append(random.Next(12) == 0 ? ".\n" : " ");
    }
    return System.Text.Encoding.ASCII.GetBytes(sb.ToString(0, n));
  }

  private static byte[] Noise(int n) {
    var b = new byte[n];
    new Random(11).NextBytes(b);
    return b;
  }

  /// <summary>One archive of the set: its name, how it is written and the password Expander needs.</summary>
  internal sealed record Case(string Name, Func<byte[]> Write, string? Password = null);

  /// <summary>
  /// Every coder we write, unencrypted and under AES-256, and every cipher over a stored and a
  /// Deflate stream.
  /// </summary>
  internal static IEnumerable<Case> Set() {
    var coders = new[] { StuffItXCompression.Store, StuffItXCompression.Deflate, StuffItXCompression.Darkhorse,
      StuffItXCompression.Brimstone, StuffItXCompression.Cyanide, StuffItXCompression.Blend, StuffItXCompression.Iron,
      StuffItXCompression.Obscured };
    foreach (var c in coders)
      yield return new($"plain-{c}".ToLowerInvariant(), () => Write(c));
    // Every cipher over a stored and a coded stream, and AES-256 over every coder.
    foreach (var cipher in Enum.GetValues<StuffItXCipher>())
      foreach (var c in new[] { StuffItXCompression.Store, StuffItXCompression.Deflate })
        yield return new($"{cipher}-{c}".ToLowerInvariant(), () => Write(c, Password, cipher), Password);
    foreach (var c in coders.Except([StuffItXCompression.Store, StuffItXCompression.Deflate]))
      yield return new($"aes256-{c}".ToLowerInvariant(), () => Write(c, Password, StuffItXCipher.Aes256), Password);
  }

  /// <summary>The password of the protected archives in the set.</summary>
  internal const string Password = "s3cret pass";

  internal static byte[] Write(StuffItXCompression compression, string? password = null, StuffItXCipher cipher = StuffItXCipher.Aes256) {
    using var ms = new MemoryStream();
    StuffItXWriter.Write(ms, Inputs(), compression, StuffItXPreprocess.None, password, cipher);
    return ms.ToArray();
  }

  [Test]
  public void GivenTheSet_WhenExported_ThenEachArchiveIsWrittenWithItsPassword() {
    var dir = Environment.GetEnvironmentVariable("CWB_SITX_EXPORT");
    if (string.IsNullOrEmpty(dir)) Assert.Ignore("CWB_SITX_EXPORT is not set.");
    Directory.CreateDirectory(dir);
    foreach (var c in Set()) {
      File.WriteAllBytes(Path.Combine(dir, c.Name + ".sitx"), c.Write());
      if (c.Password is { } p) File.WriteAllText(Path.Combine(dir, c.Name + ".password"), p);
    }

    Assert.That(Directory.GetFiles(dir, "*.sitx"), Has.Length.GreaterThanOrEqualTo(Set().Count()));
  }

  [Test]
  public void GivenTheSetsText_WhenBlendCodesIt_ThenSomeSegmentIsCyanide() {
    using var r = new StuffItXReader(new MemoryStream(Write(StuffItXCompression.Blend)));
    var (payload, _) = r.StreamPayload(r.StreamIds.Single());
    // a segment header: 0x77, coding 2 (Cyanide), big-endian size, then Cyanide's leading byte 0x16
    var cyanide = Enumerable.Range(0, payload.Length - 7).Any(i => payload[i] == 0x77 && payload[i + 1] == 2
      && System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(payload.AsSpan(i + 2)) is > 0 and <= 0x10000 && payload[i + 6] == 0x16);
    Assert.That(cyanide, Is.True, "the oracle set should make Blend choose Cyanide for a segment");
  }

  private static IEnumerable<TestCaseData> Names() => Set().Select(c => new TestCaseData(c.Name).SetName("Expander_" + c.Name));

  [TestCaseSource(nameof(Names))]
  public void GivenStuffItExpanderExpandedOurArchive_WhenTheFilesAreCompared_ThenEveryFileAndFolderCameBack(string name) {
    var root = Environment.GetEnvironmentVariable("CWB_SITX_EXPANDED");
    var dir = string.IsNullOrEmpty(root) ? null : Path.Combine(root, name);
    if (dir is null || !Directory.Exists(dir)) {
      Assert.Ignore($"CWB_SITX_EXPANDED holds no Expander output for {name}.");
      return;
    }

    var files = Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)
      .Select(f => Path.GetRelativePath(dir, f).Replace('\\', '/')).ToList();
    Assert.That(files, Is.EquivalentTo(Inputs().Where(i => i.Data != null).Select(i => i.Path)));
    foreach (var input in Inputs()) {
      var path = Path.Combine(dir, input.Path.Replace('/', Path.DirectorySeparatorChar));
      if (input.Data is null) {
        Assert.That(Directory.Exists(path), input.Path + " was not created");
        continue;
      }

      Assert.That(SHA256.HashData(File.ReadAllBytes(path)), Is.EqualTo(SHA256.HashData(input.Data)), input.Path);
    }
  }
}
