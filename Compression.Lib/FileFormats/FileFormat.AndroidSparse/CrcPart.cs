namespace FileFormat.AndroidSparse;

/// <summary>The CRC-32 of a piece of an image, joined to others without their data, so that a long run costs as little as a short one.</summary>
/// <param name="Crc">CRC-32 of the piece.</param>
/// <param name="Shift">x to the power of the piece's length in bits, modulo the CRC polynomial: what joining it does to the CRC before it.</param>
internal readonly record struct CrcPart(uint Crc, uint Shift) {
  // Polynomials are bit-reversed, as the CRC is: the top bit is x^0.
  private const uint Polynomial = 0xEDB88320, One = 1u << 31, OneByte = One >> 8;

  /// <summary>The piece of no bytes.</summary>
  public static readonly CrcPart Empty = new(0, One);

  /// <summary>A piece of <paramref name="length"/> bytes whose CRC-32 is known.</summary>
  public static CrcPart Of(uint crc, long length) => new(crc, new CrcPart(0, OneByte).Repeat(length).Shift);

  /// <summary>The two pieces one after the other.</summary>
  public static CrcPart operator +(CrcPart left, CrcPart right)
    => new(Multiply(left.Crc, right.Shift) ^ right.Crc, Multiply(left.Shift, right.Shift));

  /// <summary>This piece <paramref name="count"/> times.</summary>
  public CrcPart Repeat(long count) {
    var result = Empty;
    for (var power = this; count > 0; count >>= 1, power += power)
      if ((count & 1) != 0)
        result += power;
    return result;
  }

  private static uint Multiply(uint a, uint b) {
    var product = 0u;
    for (; a != 0; a <<= 1) {
      if ((a & One) != 0)
        product ^= b;
      b = (b & 1) != 0 ? (b >> 1) ^ Polynomial : b >> 1;
    }
    return product;
  }
}
