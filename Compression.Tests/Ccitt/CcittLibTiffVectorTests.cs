using Compression.Core.Image.Ccitt;

namespace Compression.Tests.Ccitt;

/// <summary>
/// The CCITT coders against libtiff's: a 97 by 23 pattern (a filled box, an ellipse outline, a
/// diagonal and scattered single pixels, so every Group 4 mode and both colours' make-up and
/// terminating codes occur) and the strips libtiff 4.7 wrote for it.
/// </summary>
/// <remarks>
/// Captured with Pillow 12.3 over libtiff (<c>Image.save(..., "TIFF", compression="group4")</c> and
/// <c>"group3"</c>, the pattern inverted so a set sample is ink, FillOrder 1, no T4Options so the Group
/// 3 strip is one-dimensional with an end-of-line word in front of every row). The strip bytes are
/// copied from the TIFFs unchanged.
/// </remarks>
[TestFixture]
public sealed class CcittLibTiffVectorTests {

  private const int Width = 97;
  private const int Height = 23;

  private static readonly byte[] Pattern = Convert.FromHexString(
      "800000000000000000000003800000000000000007FFE4003C001FFFFFFFFF8000F8001F03C0001FFFFFFFFF80070002"
    + "00FC00001FFFFFFFFF80180000079800001FFFFFFFFF80600100F80600001FFFFFFFFF8080000F000100001FFFFFFFFF"
    + "810080F0000080001FFFFFFFFF82001F00000040001FFFFFFFFF8441E000000020001FFFFFFFFF841E00000000200000"
    + "0000000027E000000000200000000000003C000000000020000000000013C400000000002000000000007C0200000000"
    + "0040000000000F800100000000008000000000F800008000000001000000000F000000600000000600000000F0000000"
    + "18000000180000001F0000000007000000E0000001E00000000000F8001F0010001F00000000000007FFE0000000E000"
    + "0000000000000000080000");

  private static readonly byte[] LibTiffGroup4 = Convert.FromHexString(
      "26A8144A583974487301AC7530833CF823685509230810822DD70822423330CE7D0426D8655348CD1F6CA9E90973657E"
    + "918471B2BBC48EF882052451C4A2DC8A22ECC2E106CA2B5260D9452A541B285D4886CE26A6A619C0C29418665014FB06"
    + "4F40450A60C92038C11B759440008008");

  private static readonly byte[] LibTiffGroup3 = Convert.FromHexString(
      "001355B028004C81DD10E0006035B53D0F9F800C06B1168A84800180D63EA1BE4000C06B4F214CE79C006035BD0C7AAA"
    + "000C06B729AF6214C006035B1106AD7800C06B5A858C697000C06B5AC628B8004AD39142E0012B65AB8004513B845AB8"
    + "00448E68AD7800983D114A9800A831885D50004435789E7001A98D607900028316945A000FB043D0D0B00060C901C180"
    + "09ADBAD100");

  [Test]
  [Category("ThirdPartyVector")]
  public void Group4_DecodesLibTiffsStrip() {
    var decoded = CcittG4Decoder.Decode(LibTiffGroup4, Width, Height, out var rows);

    Assert.Multiple(() => {
      Assert.That(rows, Is.EqualTo(Height));
      Assert.That(decoded, Is.EqualTo(Pattern));
    });
  }

  [Test]
  [Category("ThirdPartyVector")]
  public void Group4_EncodesTheSameBytesAsLibTiff()
    => Assert.That(CcittG4Encoder.Encode(Pattern, Width, Height), Is.EqualTo(LibTiffGroup4));

  [Test]
  [Category("ThirdPartyVector")]
  public void Group3_DecodesLibTiffsStrip() {
    var decoded = CcittG3Decoder.Decode(LibTiffGroup3, Width, Height, out var rows);

    Assert.Multiple(() => {
      Assert.That(rows, Is.EqualTo(Height));
      Assert.That(decoded, Is.EqualTo(Pattern));
    });
  }

  [Test]
  [Category("ThirdPartyVector")]
  public void Group3_MeasuresTheWidthOfLibTiffsStrip()
    => Assert.That(CcittG3Decoder.MeasureWidth(LibTiffGroup3), Is.EqualTo(Width));

  [Test]
  [Category("RoundTrip")]
  public void Group4_RoundTripsRandomRows() {
    var random = new Random(1951);
    const int width = 333, height = 41;
    var pixels = new byte[(width + 7) / 8 * height];
    random.NextBytes(pixels);
    ClearPadding(pixels, width, height);

    var decoded = CcittG4Decoder.Decode(CcittG4Encoder.Encode(pixels, width, height), width, height, out var rows);

    Assert.Multiple(() => {
      Assert.That(rows, Is.EqualTo(height));
      Assert.That(decoded, Is.EqualTo(pixels));
    });
  }

  [Test]
  [Category("RoundTrip")]
  public void Group3_RoundTripsRandomRowsWithMarkers() {
    var random = new Random(1980);
    const int width = 2600, height = 9;
    var pixels = new byte[(width + 7) / 8 * height];
    random.NextBytes(pixels);
    // A long white stretch per row exercises the shared make-up codes past 1791.
    for (var row = 0; row < height; ++row)
      Array.Clear(pixels, row * ((width + 7) / 8) + 10, 240);
    ClearPadding(pixels, width, height);

    var coded = CcittG3Encoder.Encode(pixels, width, height, leadingEndOfLine: true, returnToControl: true);
    var decoded = CcittG3Decoder.Decode(coded, width, height, out var rows);

    Assert.Multiple(() => {
      Assert.That(rows, Is.EqualTo(height));
      Assert.That(decoded, Is.EqualTo(pixels));
    });
  }

  [Test]
  [Category("RoundTrip")]
  public void FillOrder_ReversesEveryByte()
    => Assert.That(CcittFillOrder.Reverse([0x01, 0x80, 0xF0, 0x2C]), Is.EqualTo(new byte[] { 0x80, 0x01, 0x0F, 0x34 }));

  private static void ClearPadding(byte[] pixels, int width, int height) {
    var bytesPerRow = (width + 7) / 8;
    var spare = bytesPerRow * 8 - width;
    if (spare == 0)
      return;

    for (var row = 0; row < height; ++row)
      pixels[row * bytesPerRow + bytesPerRow - 1] &= (byte)(0xFF << spare);
  }
}
