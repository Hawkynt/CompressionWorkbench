#pragma warning disable CS1591
using System.Diagnostics;
using Win32Exception = System.ComponentModel.Win32Exception;

namespace Compression.Tests.Firmware;

/// <summary>
/// binwalk v3 (<c>https://github.com/ReFirmLabs/binwalk</c>, MIT) as a black-box oracle: its
/// signature scan only reports most firmware headers after their own validation (a TRX only when
/// its CRC verifies, for one), so a description in its output is evidence the image is well formed.
/// Found as <c>binwalk</c> on the PATH or through <c>CWB_BINWALK</c>; v2 (the Python one) is not
/// accepted, because it does not validate.
/// </summary>
internal static class BinwalkOracle {

  private static readonly Lazy<string?> Tool = new(() => {
    foreach (var candidate in new[] { Environment.GetEnvironmentVariable("CWB_BINWALK"), "binwalk" }) {
      if (string.IsNullOrWhiteSpace(candidate)) continue;
      try {
        var (code, stdout, _) = Run(candidate, ["--version"]);
        if (code == 0 && stdout.Contains("binwalk 3", StringComparison.OrdinalIgnoreCase)) return candidate;
      } catch (Win32Exception) {
        // not there
      }
    }
    return null;
  });

  public static string Require() {
    if (Tool.Value is null) Assert.Ignore("binwalk v3 not found (cargo install binwalk, or set CWB_BINWALK).");
    return Tool.Value!;
  }

  /// <summary>The signature scan of <paramref name="data"/>, as binwalk prints it.</summary>
  public static string Scan(byte[] data) {
    var tool = Require();
    var path = Path.Combine(Path.GetTempPath(), "cwb_bw_" + Guid.NewGuid().ToString("N")[..10] + ".bin");
    File.WriteAllBytes(path, data);
    try {
      return FirstAnswer(() => Run(tool, [path]));
    } finally {
      try { File.Delete(path); } catch { /* best effort */ }
    }
  }

  /// <summary>How often a scan that lost its result is run before the oracle gives up.</summary>
  internal const int MaxRuns = 25;

  /// <summary>
  /// The output of the first run that reports on the file. binwalk 3.1.0 ends its main loop
  /// (<c>src/main.rs</c>) as soon as no worker is active, even when the worker has not started yet
  /// or its result still waits in the channel. It then prints "Analyzed 0 files", mostly with exit
  /// code 0: one run in five on a machine with three busy threads per core. Such a run says
  /// nothing about the image and is repeated; every other answer stands.
  /// </summary>
  /// <exception cref="InvalidOperationException">A run failed, or no run reported on the file.</exception>
  internal static string FirstAnswer(Func<(int ExitCode, string StdOut, string StdErr)> run) {
    for (var i = 0; i < MaxRuns; ++i) {
      var (code, stdout, stderr) = run();
      if (stdout.Contains("Analyzed 0 files", StringComparison.Ordinal)) continue;
      if (code != 0) throw new InvalidOperationException($"binwalk failed with exit code {code}:\n{stderr}");
      return stdout;
    }
    throw new InvalidOperationException($"binwalk reported on no file in {MaxRuns} runs.");
  }

  private static (int ExitCode, string StdOut, string StdErr) Run(string tool, IEnumerable<string> arguments) {
    var start = new ProcessStartInfo(tool) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
    foreach (var a in arguments) start.ArgumentList.Add(a);
    using var process = Process.Start(start)!;
    var (stdout, stderr) = process.ReadOutput();
    process.WaitForExit();
    return (process.ExitCode, stdout, stderr);
  }
}
