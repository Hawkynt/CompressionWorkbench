namespace Compression.Tests.Support;

/// <summary>
/// Runs shell commands that boot a libguestfs guest (<c>guestfish</c>). A guest takes seconds, but one
/// that stalls used to hold its test for ten minutes, and the next test met the same stall: together
/// they ran a CI job past its time limit. Here the test that meets the stall fails after a short limit,
/// and the tests after it skip.
/// </summary>
internal sealed class LibguestfsAppliance(
  TimeSpan limit,
  Func<string, TimeSpan, (string StdOut, string StdErr, int ExitCode, bool TimedOut)> run
) {
  /// <summary>
  /// The limit where the guest runs on KVM. The kernel-mount tests need 1 to 6 seconds each on the CI
  /// runners.
  /// </summary>
  private static readonly TimeSpan KvmLimit = TimeSpan.FromMinutes(2);

  /// <summary>
  /// The appliance the whole test run shares. Without a visible <c>/dev/kvm</c> (WSL, emulation) a
  /// guest is many times slower and keeps the general limit.
  /// </summary>
  private static readonly LibguestfsAppliance Shared = new(
    File.Exists("/dev/kvm") ? KvmLimit : ProcessOutput.DefaultTimeout,
    FsInteropToolbox.RunWsl);

  private volatile string? _stalled;

  /// <inheritdoc cref="RunGuest"/>
  public static (string StdOut, string StdErr, int ExitCode) Run(string linuxCommand) => Shared.RunGuest(linuxCommand);

  /// <summary>Runs <paramref name="linuxCommand"/>; skips the calling test when a guest stalled before.</summary>
  /// <exception cref="TimeoutException">The guest ran past the limit; it has been killed with its process tree.</exception>
  public (string StdOut, string StdErr, int ExitCode) RunGuest(string linuxCommand) {
    if (this._stalled is { } earlier)
      Assert.Ignore($"a libguestfs guest stalled earlier in this run: {earlier}");

    var (stdout, stderr, exitCode, timedOut) = run(linuxCommand, limit);
    if (!timedOut)
      return (stdout, stderr, exitCode);

    this._stalled = linuxCommand;
    throw new TimeoutException($"'{linuxCommand}' did not finish within {limit.TotalSeconds:0} s and was killed.");
  }
}
