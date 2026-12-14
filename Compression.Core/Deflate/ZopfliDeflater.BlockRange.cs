namespace Compression.Core.Deflate;

public static partial class ZopfliDeflater {
  /// <summary>Symbol index range for one DEFLATE block</summary>
  internal readonly record struct BlockRange(int Start, int End);
}
