using System.Diagnostics;
using System.IO.Compression;

namespace Compression.Tests.Cli;

/// <summary>
/// A <c>cwb</c> command that fails says so in one line on standard error and by its exit code; the
/// stack trace appears only when <c>CWB_STACKTRACE=1</c> asks for it.
/// </summary>
[TestFixture]
[Category("End2End")]
public class CliErrorLineTests {
  private string _dir = null!;

  [OneTimeSetUp]
  public void CreateInputs() {
    this._dir = Path.Combine(Path.GetTempPath(), $"cwb_clierr_{Guid.NewGuid():N}");
    Directory.CreateDirectory(this._dir);
    var text = string.Join('\n', Enumerable.Range(1, 20_000));
    File.WriteAllText(this.PathOf("a.txt"), text);

    using (var gz = new MemoryStream()) {
      using (var packer = new GZipStream(gz, CompressionLevel.Optimal, leaveOpen: true))
        packer.Write(System.Text.Encoding.ASCII.GetBytes(text));
      File.WriteAllBytes(this.PathOf("cut.gz"), gz.ToArray()[..9000]);
    }

    using (var zip = ZipFile.Open(this.PathOf("whole.zip"), ZipArchiveMode.Create))
      zip.CreateEntryFromFile(this.PathOf("a.txt"), "a.txt");
    File.WriteAllBytes(this.PathOf("cut.zip"), File.ReadAllBytes(this.PathOf("whole.zip"))[..9000]);
  }

  [OneTimeTearDown]
  public void DeleteInputs() => Directory.Delete(this._dir, recursive: true);

  [TestCase("DEFLATE stream is truncated", "extract", "cut.gz", "-o", "gz")]
  [TestCase("end of central directory", "extract", "cut.zip", "-o", "zip")]
  [TestCase("end of central directory", "list", "cut.zip")]
  [TestCase("end of central directory", "info", "cut.zip")]
  [TestCase("end of central directory", "add", "cut.zip", "a.txt")]
  [TestCase("end of central directory", "remove", "cut.zip", "a.txt")]
  [TestCase("end of central directory", "replace", "cut.zip", "a.txt", "a.txt")]
  [TestCase("end of central directory", "convert", "cut.zip", "out.7z")]
  [TestCase("Cannot list format", "list", "a.txt")]
  [TestCase("Cannot determine format from extension: .nosuch", "create", "x.nosuch", "a.txt")]
  public void Given_ACommandThatCannotSucceed_When_Run_Then_OneErrorLineNamesTheReason(string reason, params string[] args) {
    var damaged = File.ReadAllBytes(this.PathOf("cut.zip"));

    var (code, _, error) = this.Run(null, args);

    Assert.Multiple(() => {
      Assert.That(code, Is.EqualTo(1), error);
      Assert.That(Lines(error), Has.Length.EqualTo(1), error);
      Assert.That(error, Does.StartWith("FAILED: ").And.Contains(reason));
      Assert.That(File.ReadAllBytes(this.PathOf("cut.zip")), Is.EqualTo(damaged), "the input stays as it was");
    });
  }

  [Test]
  public void Given_AnEncryptedArchive_When_InfoIsRunWithAWrongPassword_Then_TheExitCodeIsThree() {
    var created = this.Run(null, "create", "secret.7z", "a.txt", "-p", "right", "-eh");
    Assert.That(created.Code, Is.Zero, created.Error);

    var (code, _, error) = this.Run(null, "info", "secret.7z", "-p", "wrong");

    Assert.That(code, Is.EqualTo(3), error);
    Assert.That(Lines(error), Has.Length.EqualTo(1), error);
  }

  [Test]
  public void Given_AStackTraceIsAskedFor_When_ACommandFails_Then_ItIsPrinted() {
    var (code, _, error) = this.Run("1", "list", "cut.zip");

    Assert.That(code, Is.EqualTo(1), error);
    Assert.That(error, Does.StartWith("FAILED: ").And.Contains("InvalidDataException").And.Contains("   at "));
  }

  private string PathOf(string name) => Path.Combine(this._dir, name);

  private static string[] Lines(string text) => text.Split('\n', StringSplitOptions.RemoveEmptyEntries);

  private (int Code, string Output, string Error) Run(string? stackTrace, params string[] args) {
    var start = StartInfo();
    start.WorkingDirectory = this._dir;
    start.RedirectStandardOutput = start.RedirectStandardError = true;
    start.UseShellExecute = false;
    start.Environment["CWB_STACKTRACE"] = stackTrace ?? "";
    foreach (var argument in args)
      start.ArgumentList.Add(argument);
    using var process = Process.Start(start)!;
    var (output, error) = process.ReadOutput();
    return (process.ExitCode, output, error);
  }

  // The project builds a Windows host; its managed assembly runs under any "dotnet".
  private static ProcessStartInfo StartInfo() {
#if DEBUG
    const string configuration = "Debug";
#else
    const string configuration = "Release";
#endif
    var root = Path.GetFullPath(Path.Combine(TestContext.CurrentContext.TestDirectory, "..", "..", "..", ".."));
    var output = Path.Combine(root, "Compression.CLI", "bin", configuration, "net10.0");
    var name = OperatingSystem.IsWindows() ? "cwb.exe" : "cwb.dll";
    var path = new[] { Path.Combine(output, "win-x64", name), Path.Combine(output, name) }.FirstOrDefault(File.Exists);
    if (path == null)
      Assert.Ignore($"The CLI was not built under {output}.");
    if (OperatingSystem.IsWindows())
      return new(path!);
    var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet");
    start.ArgumentList.Add(path!);
    return start;
  }
}
