using System.Buffers.Binary;
using System.Security.Cryptography;

namespace FileFormat.Luks;

/// <summary>
/// The LUKS anti-forensic information splitter (AFsplit / AFmerge, LUKS1 specification §2.4):
/// a key is spread over <c>stripes</c> blocks joined by a hash-based diffusion.
/// </summary>
internal static class LuksAntiForensic {
  public static byte[] Merge(ReadOnlySpan<byte> material, int keyBytes, int stripes, LuksHash hash) {
    if (stripes < 1 || material.Length < (long)keyBytes * stripes)
      throw new InvalidDataException("LUKS: key material shorter than key size × stripes.");
    var d = new byte[keyBytes];
    for (var i = 0; i < stripes - 1; ++i) {
      Xor(d, material.Slice(i * keyBytes, keyBytes));
      Diffuse(d, hash);
    }
    Xor(d, material.Slice((stripes - 1) * keyBytes, keyBytes));
    return d;
  }

  public static byte[] Split(ReadOnlySpan<byte> key, int stripes, LuksHash hash) {
    var keyBytes = key.Length;
    var material = new byte[keyBytes * stripes];
    RandomNumberGenerator.Fill(material.AsSpan(0, keyBytes * (stripes - 1)));
    var d = new byte[keyBytes];
    for (var i = 0; i < stripes - 1; ++i) {
      Xor(d, material.AsSpan(i * keyBytes, keyBytes));
      Diffuse(d, hash);
    }
    var last = material.AsSpan((stripes - 1) * keyBytes, keyBytes);
    for (var k = 0; k < keyBytes; ++k) last[k] = (byte)(d[k] ^ key[k]);
    return material;
  }

  private static void Xor(Span<byte> target, ReadOnlySpan<byte> source) {
    for (var k = 0; k < target.Length; ++k) target[k] ^= source[k];
  }

  /// <summary>Hashes each digest-sized piece prefixed by its big-endian index; the last piece may be short.</summary>
  private static void Diffuse(Span<byte> block, LuksHash hash) {
    for (int i = 0, offset = 0; offset < block.Length; ++i, offset += hash.Size) {
      var piece = block.Slice(offset, Math.Min(hash.Size, block.Length - offset));
      var message = new byte[4 + piece.Length];
      BinaryPrimitives.WriteUInt32BigEndian(message, (uint)i);
      piece.CopyTo(message.AsSpan(4));
      hash.Compute(message).AsSpan(0, piece.Length).CopyTo(piece);
    }
  }
}
