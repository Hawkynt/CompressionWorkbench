namespace Hawkynt.Algorithms.Checksums;

internal static class ChecksumSizeSets {
  internal const int MaximumByteAlignedBits = int.MaxValue & ~7;

  internal static readonly IReadOnlyList<ChecksumSizeRange> Bits8 = Of(ChecksumSizeRange.Exact(8));
  internal static readonly IReadOnlyList<ChecksumSizeRange> Bits16 = Of(ChecksumSizeRange.Exact(16));
  internal static readonly IReadOnlyList<ChecksumSizeRange> Bits32 = Of(ChecksumSizeRange.Exact(32));
  internal static readonly IReadOnlyList<ChecksumSizeRange> Bits64 = Of(ChecksumSizeRange.Exact(64));
  internal static readonly IReadOnlyList<ChecksumSizeRange> Bits128 = Of(ChecksumSizeRange.Exact(128));
  internal static readonly IReadOnlyList<ChecksumSizeRange> PowerOfTwoOrByteAligned = Of(
    ChecksumSizeRange.Exact(1),
    ChecksumSizeRange.Exact(2),
    ChecksumSizeRange.Exact(4),
    new(8, MaximumByteAlignedBits, 8)
  );
  internal static readonly IReadOnlyList<ChecksumSizeRange> EvenPowerOfTwoOrByteAligned = Of(
    ChecksumSizeRange.Exact(2),
    ChecksumSizeRange.Exact(4),
    new(8, MaximumByteAlignedBits, 8)
  );
  internal static readonly IReadOnlyList<ChecksumSizeRange> Bits8To64 = Of(new ChecksumSizeRange(8, 64));

  // .NET Framework 3.5 and 4.0 have no IReadOnlyList; FrameworkExtensions.Backports declares it, but
  // arrays there do not implement it, so those frameworks wrap the array.
  private static IReadOnlyList<ChecksumSizeRange> Of(params ChecksumSizeRange[] ranges)
#if NET45_OR_GREATER || NETSTANDARD || NETCOREAPP
    => ranges;
#else
    => new ReadOnlyArray(ranges);

  private sealed class ReadOnlyArray(ChecksumSizeRange[] items) : IReadOnlyList<ChecksumSizeRange> {
    public ChecksumSizeRange this[int index] => items[index];
    public int Count => items.Length;
    public IEnumerator<ChecksumSizeRange> GetEnumerator() => ((IEnumerable<ChecksumSizeRange>)items).GetEnumerator();
    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => items.GetEnumerator();
  }
#endif
}

// Static extension members provide a uniform Type.SupportedChecksumSizes surface without
// multiplying implementation wrappers. Each receiver has its own containing class because
// C# lowers static extension properties to parameterless getter methods.
/// <summary>
/// Provides supported checksum-output size metadata for <see cref="Adler"/>.
/// </summary>
public static class AdlerChecksumSizeExtensions {
  extension(Adler) {
    /// <summary>
    /// Gets the supported checksum-output sizes, in bits.
    /// </summary>
    public static IReadOnlyList<ChecksumSizeRange> SupportedChecksumSizes => ChecksumSizeSets.EvenPowerOfTwoOrByteAligned;
  }
}
/// <summary>
/// Provides supported checksum-output size metadata for <see cref="Fletcher"/>.
/// </summary>
public static class FletcherChecksumSizeExtensions {
  extension(Fletcher) {
    /// <summary>
    /// Gets the supported checksum-output sizes, in bits.
    /// </summary>
    public static IReadOnlyList<ChecksumSizeRange> SupportedChecksumSizes => ChecksumSizeSets.EvenPowerOfTwoOrByteAligned;
  }
}
/// <summary>
/// Provides supported checksum-output size metadata for <see cref="BsdChecksum"/>.
/// </summary>
public static class BsdChecksumSizeExtensions {
  extension(BsdChecksum) {
    /// <summary>
    /// Gets the supported checksum-output sizes, in bits.
    /// </summary>
    public static IReadOnlyList<ChecksumSizeRange> SupportedChecksumSizes => ChecksumSizeSets.Bits16;
  }
}
/// <summary>
/// Provides supported checksum-output size metadata for <see cref="SysVChecksum"/>.
/// </summary>
public static class SysVChecksumSizeExtensions {
  extension(SysVChecksum) {
    /// <summary>
    /// Gets the supported checksum-output sizes, in bits.
    /// </summary>
    public static IReadOnlyList<ChecksumSizeRange> SupportedChecksumSizes => ChecksumSizeSets.Bits16;
  }
}
/// <summary>
/// Provides supported checksum-output size metadata for <see cref="SumChecksum"/>.
/// </summary>
public static class SumChecksumSizeExtensions {
  extension(SumChecksum) {
    /// <summary>
    /// Gets the supported checksum-output sizes, in bits.
    /// </summary>
    public static IReadOnlyList<ChecksumSizeRange> SupportedChecksumSizes => ChecksumSizeSets.PowerOfTwoOrByteAligned;
  }
}
/// <summary>
/// Provides supported checksum-output size metadata for <see cref="Lrc"/>.
/// </summary>
public static class LrcChecksumSizeExtensions {
  extension(Lrc) {
    /// <summary>
    /// Gets the supported checksum-output sizes, in bits.
    /// </summary>
    public static IReadOnlyList<ChecksumSizeRange> SupportedChecksumSizes => ChecksumSizeSets.Bits8;
  }
}
/// <summary>
/// Provides supported checksum-output size metadata for <see cref="XorChecksum"/>.
/// </summary>
public static class XorChecksumSizeExtensions {
  extension(XorChecksum) {
    /// <summary>
    /// Gets the supported checksum-output sizes, in bits.
    /// </summary>
    public static IReadOnlyList<ChecksumSizeRange> SupportedChecksumSizes => ChecksumSizeSets.Bits8;
  }
}
/// <summary>
/// Provides supported checksum-output size metadata for <see cref="InternetChecksum"/>.
/// </summary>
public static class InternetChecksumSizeExtensions {
  extension(InternetChecksum) {
    /// <summary>
    /// Gets the supported checksum-output sizes, in bits.
    /// </summary>
    public static IReadOnlyList<ChecksumSizeRange> SupportedChecksumSizes => ChecksumSizeSets.Bits16;
  }
}
/// <summary>
/// Provides supported checksum-output size metadata for <see cref="ComplementChecksum"/>.
/// </summary>
public static class ComplementChecksumSizeExtensions {
  extension(ComplementChecksum) {
    /// <summary>
    /// Gets the supported checksum-output sizes, in bits.
    /// </summary>
    public static IReadOnlyList<ChecksumSizeRange> SupportedChecksumSizes => ChecksumSizeSets.PowerOfTwoOrByteAligned;
  }
}
/// <summary>
/// Provides supported checksum-output size metadata for <see cref="Parity"/>.
/// </summary>
public static class ParityChecksumSizeExtensions {
  extension(Parity) {
    /// <summary>
    /// Gets the supported checksum-output sizes, in bits.
    /// </summary>
    public static IReadOnlyList<ChecksumSizeRange> SupportedChecksumSizes => ChecksumSizeSets.PowerOfTwoOrByteAligned;
  }
}
/// <summary>
/// Provides supported checksum-output size metadata for <see cref="Nmea0183"/>.
/// </summary>
public static class Nmea0183ChecksumSizeExtensions {
  extension(Nmea0183) {
    /// <summary>
    /// Gets the supported checksum-output sizes, in bits.
    /// </summary>
    public static IReadOnlyList<ChecksumSizeRange> SupportedChecksumSizes => ChecksumSizeSets.Bits8;
  }
}
/// <summary>
/// Provides supported checksum-output size metadata for <see cref="Crc"/>.
/// </summary>
public static class CrcChecksumSizeExtensions {
  extension(Crc) {
    /// <summary>
    /// Gets the supported checksum-output sizes, in bits.
    /// </summary>
    public static IReadOnlyList<ChecksumSizeRange> SupportedChecksumSizes => ChecksumSizeSets.Bits8To64;
  }
}
/// <summary>
/// Provides supported checksum-output size metadata for <see cref="Crc128"/>.
/// </summary>
public static class Crc128ChecksumSizeExtensions {
  extension(Crc128) {
    /// <summary>
    /// Gets the supported checksum-output sizes, in bits.
    /// </summary>
    public static IReadOnlyList<ChecksumSizeRange> SupportedChecksumSizes => ChecksumSizeSets.Bits128;
  }
}
