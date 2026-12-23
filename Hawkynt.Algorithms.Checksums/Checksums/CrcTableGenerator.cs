namespace Compression.Core.Checksums;

/// <summary>
/// Generates CRC lookup tables for 16-, 32- and 64-bit reflected polynomials.
/// </summary>
/// <remarks>
/// The arithmetic runs in 64 bits for every width: a reflected CRC only shifts right and XORs with
/// the polynomial, so a value that starts below 2^w stays below it. This keeps one implementation
/// without generic math, which the older target frameworks of this package do not have.
/// </remarks>
internal static class CrcTableGenerator {
  /// <summary>
  /// Generates a 256-entry CRC-16 lookup table for the given reflected polynomial.
  /// </summary>
  internal static ushort[] Generate(ushort polynomial) {
    var wide = CrcTableGenerator._Generate(polynomial);
    var table = new ushort[256];
    for (var i = 0; i < 256; ++i)
      table[i] = (ushort)wide[i];

    return table;
  }

  /// <summary>
  /// Generates 4 slicing tables (256 entries each) for slicing-by-4 CRC-32 acceleration.
  /// Table 0 is the standard table; tables 1-3 are derived for multi-byte processing.
  /// </summary>
  internal static uint[][] GenerateSlicingTables(uint polynomial) {
    var wide = CrcTableGenerator._GenerateSlicing(polynomial);
    var tables = new uint[4][];
    for (var t = 0; t < 4; ++t) {
      tables[t] = new uint[256];
      for (var i = 0; i < 256; ++i)
        tables[t][i] = (uint)wide[t][i];
    }

    return tables;
  }

  /// <summary>
  /// Generates 4 slicing tables (256 entries each) for slicing-by-4 CRC-64 acceleration.
  /// Table 0 is the standard table; tables 1-3 are derived for multi-byte processing.
  /// </summary>
  internal static ulong[][] GenerateSlicingTables(ulong polynomial) => CrcTableGenerator._GenerateSlicing(polynomial);

  private static ulong[] _Generate(ulong polynomial) {
    var table = new ulong[256];
    for (var i = 0; i < 256; ++i) {
      var crc = (ulong)i;
      for (var j = 0; j < 8; ++j)
        crc = (crc & 1) != 0 ? (crc >> 1) ^ polynomial : crc >> 1;

      table[i] = crc;
    }

    return table;
  }

  private static ulong[][] _GenerateSlicing(ulong polynomial) {
    var tables = new ulong[4][];
    tables[0] = CrcTableGenerator._Generate(polynomial);
    for (var t = 1; t < 4; ++t) {
      tables[t] = new ulong[256];
      for (var i = 0; i < 256; ++i)
        tables[t][i] = (tables[t - 1][i] >> 8) ^ tables[0][(int)(tables[t - 1][i] & 0xFF)];
    }

    return tables;
  }
}
