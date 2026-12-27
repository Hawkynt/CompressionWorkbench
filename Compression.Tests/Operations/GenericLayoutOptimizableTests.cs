#pragma warning disable CS1591
using Compression.Lib;
using Compression.Registry;
using Compression.Tests.Support;

namespace Compression.Tests.Operations;

/// <summary>
/// Behavioural honesty test for every creatable format that advertises
/// <see cref="ILayoutOptimizable"/>. Analysis and rebuild must both execute, and
/// rebuilding with default geometry must keep whatever the reader could retrieve
/// before it ran.
/// </summary>
[TestFixture]
public class GenericLayoutOptimizableTests {

  private static IEnumerable<string> LayoutOptimizableIds() =>
    CapabilityImplementers.RegisteredIdsExposing(typeof(ILayoutOptimizable))
      .Where(id => FormatRegistry.GetArchiveOps(id) is IArchiveCreatable
                   && Enum.TryParse<FormatDetector.Format>(id, out _));

  [TestCaseSource(nameof(LayoutOptimizableIds))]
  public void AnalyzeAndRebuild_ExecuteAndPreserveProbeFilesByteForByte(string formatId) {
    var work = Path.Combine(Path.GetTempPath(), "cwb_genlayout_" + Guid.NewGuid().ToString("N")[..8]);
    Directory.CreateDirectory(work);
    try {
      var ops = FormatRegistry.GetArchiveOps(formatId)!;
      var probe = MaintenanceOperationProbe.CreateImage(formatId, work);
      var optimizable = (ILayoutOptimizable)ops;
      int before;
      using (var source = File.OpenRead(probe.Path))
        before = MaintenanceOperationProbe.ListFiles(ops, source).Count;

      using (var source = File.OpenRead(probe.Path)) {
        var analysis = optimizable.AnalyzeLayout(source);
        Assert.That(analysis, Is.Not.Null, $"{formatId}: AnalyzeLayout returned null.");
        Assert.That(analysis.ImageSize, Is.GreaterThanOrEqualTo(0), $"{formatId}: AnalyzeLayout returned an invalid image size.");
      }

      using var rebuilt = ScratchImage.Create();
      using (var source = File.OpenRead(probe.Path))
        optimizable.RebuildStreaming(source, rebuilt, new LayoutRebuildOptions());

      Assert.That(rebuilt.Length, Is.GreaterThan(0), $"{formatId}: layout rebuild produced an empty image.");
      Assert.That(MaintenanceOperationProbe.ListFiles(ops, rebuilt), Has.Count.GreaterThanOrEqualTo(before),
        $"{formatId}: layout rebuild dropped entries the reader listed before it ran.");
      if (probe.PayloadObservable)
        MaintenanceOperationProbe.AssertProbeFiles(ops, rebuilt, formatId);
    } finally {
      try { Directory.Delete(work, true); } catch { /* best effort */ }
    }
  }
}
