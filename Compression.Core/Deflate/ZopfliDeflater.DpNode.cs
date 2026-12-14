namespace Compression.Core.Deflate;

public static partial class ZopfliDeflater {
  /// <summary>A node in the DP optimal-parse graph</summary>
  internal struct DpNode {
    public long Cost;
    public int Length;
    public int Distance;
  }
}
