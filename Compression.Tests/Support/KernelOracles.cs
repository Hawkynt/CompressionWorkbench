namespace Compression.Tests.Support;

/// <summary>
/// What a missing or unbootable kernel oracle (the Reiser4 short-key kernel, the linux-tux3 kernel)
/// means. On a developer machine it skips the test; the kernel-oracles workflow builds them and sets
/// <c>CWB_REQUIRE_KERNEL_ORACLES=1</c>, which turns the same absence into a failure, so that job can
/// never pass by skipping.
/// </summary>
internal static class KernelOracles {

  internal static bool Required => Environment.GetEnvironmentVariable("CWB_REQUIRE_KERNEL_ORACLES") == "1";

  /// <summary>Skips with <paramref name="reason" />, or fails with it when the oracles are required.</summary>
  internal static void Unavailable(string reason) {
    if (Required) Assert.Fail(reason + " (CWB_REQUIRE_KERNEL_ORACLES=1: the kernel oracles must run here).");
    Assert.Ignore(reason);
  }
}
