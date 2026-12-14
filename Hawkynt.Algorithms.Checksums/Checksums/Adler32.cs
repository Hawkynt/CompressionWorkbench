#if NET8_0_OR_GREATER
using System.Runtime.Intrinsics;
#endif

namespace Compression.Core.Checksums;

/// <summary>
/// Adler-32 checksum as used by zlib, with Nmax optimization and SIMD vectorization.
/// </summary>
public sealed class Adler32 : IChecksum {
  /// <summary>
  /// Initializes a new instance of <see cref="Adler32"/>.
  /// </summary>
  public Adler32() { }

  private const uint Mod = 65521; // largest prime less than 2^16
  private const int Nmax = 5552;  // max bytes before modulus is needed

  private uint _a = 1;
  private uint _b;

  /// <summary>
  /// Gets the current checksum value.
  /// </summary>
  /// <inheritdoc />
  public uint Value => (this._b << 16) | this._a;

  /// <summary>
  /// Resets the checksum to its initial state.
  /// </summary>
  /// <inheritdoc />
  public void Reset() {
    this._a = 1;
    this._b = 0;
  }

  /// <summary>
  /// Updates the checksum with the supplied data.
  /// </summary>
  /// <inheritdoc />
  public void Update(byte b) {
    this._a = (this._a + b) % Adler32.Mod;
    this._b = (this._b + this._a) % Adler32.Mod;
  }

  /// <summary>
  /// Updates the checksum with the supplied data.
  /// </summary>
  /// <inheritdoc />
  public void Update(ReadOnlySpan<byte> data) => Adler32.Update(ref this._a, ref this._b, data);

  private static void Update(ref uint aRef, ref uint bRef, ReadOnlySpan<byte> data) {
    var a = aRef;
    var b = bRef;
    var offset = 0;
    var remaining = data.Length;

    while (remaining > 0) {
      var blockLen = Math.Min(remaining, Adler32.Nmax);

#if NET8_0_OR_GREATER
      if (Vector256.IsHardwareAccelerated && blockLen >= 32)
        UpdateSimd(data.Slice(offset, blockLen), ref a, ref b);
      else if (Vector128.IsHardwareAccelerated && blockLen >= 16)
        UpdateSimd128(data.Slice(offset, blockLen), ref a, ref b);
      else
#endif
        for (var i = 0; i < blockLen; ++i) {
          a += data[offset + i];
          b += a;
        }

      a %= Adler32.Mod;
      b %= Adler32.Mod;
      offset += blockLen;
      remaining -= blockLen;
    }

    aRef = a;
    bRef = b;
  }

#if NET8_0_OR_GREATER
  // Sum of n chunks of W bytes x_k, starting from a0 and b0, with S(x) the byte sum and
  // P(x) = W*x[0] + (W-1)*x[1] + ... + 1*x[W-1]:
  //   a = a0 + sum S(x_k)
  //   b = b0 + n*W*a0 + W * sum_k (S(x_0) + ... + S(x_(k-1))) + sum_k P(x_k)
  // Each term is gathered lane-wise across the whole block and reduced once at the end; the
  // earlier form reduced three vectors horizontally for every 32 bytes. An Nmax block is at most
  // 173 chunks, so no 32-bit lane can overflow: a running byte sum stays below 173 * 1020, its
  // prefix sum below 173^2 * 1020 and a weighted sum below 173 * 2 * 12240.
  private static void UpdateSimd(ReadOnlySpan<byte> block, ref uint a, ref uint b) {
    const int width = 32;
    var weightsLo = Vector256.Create((ushort)32, 31, 30, 29, 28, 27, 26, 25, 24, 23, 22, 21, 20, 19, 18, 17);
    var weightsHi = Vector256.Create((ushort)16, 15, 14, 13, 12, 11, 10, 9, 8, 7, 6, 5, 4, 3, 2, 1);
    var sums = Vector256<uint>.Zero;
    var prefixSums = Vector256<uint>.Zero;
    var weighted = Vector256<uint>.Zero;
    var chunks = block.Length / width;
    for (var k = 0; k < chunks; ++k) {
      var (lo, hi) = Vector256.Widen(Vector256.Create<byte>(block.Slice(k * width, width)));
      prefixSums += sums;
      var (sumLo, sumHi) = Vector256.Widen(lo + hi);
      sums += sumLo + sumHi;
      // At most 255 * (32 + 16) per 16-bit lane: the products cannot overflow before widening.
      var (productLo, productHi) = Vector256.Widen(lo * weightsLo + hi * weightsHi);
      weighted += productLo + productHi;
    }

    Finish(block, chunks * width, width, chunks, Vector256.Sum(sums), Vector256.Sum(prefixSums), Vector256.Sum(weighted), ref a, ref b);
  }

  /// <summary>The 16-byte form of <see cref="UpdateSimd"/>, for 128-bit hardware such as NEON.</summary>
  private static void UpdateSimd128(ReadOnlySpan<byte> block, ref uint a, ref uint b) {
    const int width = 16;
    var weightsLo = Vector128.Create((ushort)16, 15, 14, 13, 12, 11, 10, 9);
    var weightsHi = Vector128.Create((ushort)8, 7, 6, 5, 4, 3, 2, 1);
    var sums = Vector128<uint>.Zero;
    var prefixSums = Vector128<uint>.Zero;
    var weighted = Vector128<uint>.Zero;
    var chunks = block.Length / width;
    for (var k = 0; k < chunks; ++k) {
      var (lo, hi) = Vector128.Widen(Vector128.Create<byte>(block.Slice(k * width, width)));
      prefixSums += sums;
      var (sumLo, sumHi) = Vector128.Widen(lo + hi);
      sums += sumLo + sumHi;
      var (productLo, productHi) = Vector128.Widen(lo * weightsLo + hi * weightsHi);
      weighted += productLo + productHi;
    }

    Finish(block, chunks * width, width, chunks, Vector128.Sum(sums), Vector128.Sum(prefixSums), Vector128.Sum(weighted), ref a, ref b);
  }

#endif

  private static void Finish(ReadOnlySpan<byte> block, int done, int width, int chunks, uint sum, uint prefixSum, uint weighted, ref uint a, ref uint b) {
    // The combination can pass 2^32 within a block, so it is formed in 64 bits and reduced.
    var b64 = b + (ulong)chunks * (uint)width * a + (ulong)width * prefixSum + weighted;
    var a32 = a + sum;
    b64 %= Adler32.Mod;
    a32 %= Adler32.Mod;
    var b32 = (uint)b64;
    for (var i = done; i < block.Length; ++i) {
      a32 += block[i];
      b32 += a32;
    }

    a = a32;
    b = b32;
  }

  /// <summary>
  /// Computes the Adler-32 of the given data in a single call.
  /// </summary>
  /// <param name="data">The data to checksum.</param>
  /// <returns>The Adler-32 value.</returns>
  public static uint Compute(ReadOnlySpan<byte> data) {
    var a = 1u;
    var b = 0u;
    Adler32.Update(ref a, ref b, data);
    return (b << 16) | a;
  }
}
