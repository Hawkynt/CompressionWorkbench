namespace Compression.Core.Deflate;

public static partial class ZopfliDeflater {
  /// <summary>A match candidate from the hash chain</summary>
  internal readonly record struct LzMatch(int Length, int Distance);
}
