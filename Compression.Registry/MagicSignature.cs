using System.Numerics;

namespace Compression.Registry;

/// <summary>
/// A magic-byte signature for format identification.
/// </summary>
/// <param name="Bytes">The magic bytes to match.</param>
/// <param name="Offset">Byte offset from the start of the file where the signature appears.</param>
/// <param name="Confidence">Detection confidence (0.0 - 1.0).</param>
/// <param name="Mask">Optional bitmask applied before comparison (null = exact match).</param>
public sealed record MagicSignature(byte[] Bytes, int Offset = 0, double Confidence = 0.90, byte[]? Mask = null) {
  /// <summary>Fewest fixed bits with which a signature identifies a format on its own.</summary>
  public const int IdentifyingBits = 16;

  /// <summary>Number of bits a file must match: eight per byte, or the bits the mask keeps.</summary>
  public int FixedBits {
    get {
      if (this.Mask == null) return this.Bytes.Length * 8;
      var bits = 0;
      foreach (var mask in this.Mask)
        bits += BitOperations.PopCount(mask);
      return bits;
    }
  }

  /// <summary>
  /// True when arbitrary data meets the signature too easily to be named by it; see
  /// <see cref="IHeaderConfirmation"/>.
  /// </summary>
  public bool IsHint => this.FixedBits < IdentifyingBits;
}
