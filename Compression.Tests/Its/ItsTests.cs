#pragma warning disable CS1591
using System.Buffers.Binary;
using System.Text;
using FileFormat.Its;

namespace Compression.Tests.Its;

[TestFixture]
public class ItsTests {

  // Builds an 80-byte IMPS header. flags bit1 = 16-bit, bit3 = compressed; cvt bit0 = signed.
  internal static byte[] ImpsHeader(string name, int lengthSamples, int c5speed,
      int samplePointer, bool is16, bool compressed, bool signed) {
    var h = new byte[ItsSampleDecoder.HeaderSize];
    "IMPS"u8.ToArray().CopyTo(h, 0);
    Encoding.ASCII.GetBytes("DOS.SMP").CopyTo(h, 4);
    byte flags = 0x01;                  // bit0 = has sample
    if (is16) flags |= 0x02;
    if (compressed) flags |= 0x08;
    h[18] = flags;
    h[19] = 64;                          // default volume
    Encoding.ASCII.GetBytes(name).CopyTo(h, 20);
    h[46] = (byte)(signed ? 0x01 : 0x00); // cvt
    BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(48), (uint)lengthSamples);
    BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(60), (uint)c5speed);
    BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(72), (uint)samplePointer);
    return h;
  }

  private static byte[] MakeIts(out byte[] expectedPcm) {
    var signed = new byte[] { 0, 10, unchecked((byte)-10), 127 };
    expectedPcm = new byte[] { 128, 138, 118, 255 };

    var ptr = ItsSampleDecoder.HeaderSize;
    var hdr = ImpsHeader("Snare", signed.Length, c5speed: 22050,
      samplePointer: ptr, is16: false, compressed: false, signed: true);

    var buf = new byte[ptr + signed.Length];
    hdr.CopyTo(buf, 0);
    signed.CopyTo(buf, ptr);
    return buf;
  }

  [Test]
  public void List_SurfacesFullMetadataAndOneSample() {
    var blob = MakeIts(out _);
    using var ms = new MemoryStream(blob);
    var entries = new ItsFormatDescriptor().List(ms, null);

    Assert.That(entries.First(e => e.Name == "FULL.its").Kind, Is.EqualTo("Container"));
    Assert.That(entries.Any(e => e.Name == "metadata.ini" && e.Kind == "Tag"), Is.True);
    Assert.That(entries.Any(e => e.Name == "samples/01_Snare.wav" && e.Kind == "Sample"), Is.True);
  }

  [Test]
  public void Sample_DecodesAtC5SpeedWithRebiasedSamples() {
    var blob = MakeIts(out var expected);
    using var ms = new MemoryStream(blob);
    using var output = new MemoryStream();
    new ItsFormatDescriptor().ExtractEntry(ms, "samples/01_Snare.wav", output, null);
    var wav = output.ToArray();

    Assert.That(wav.AsSpan(0, 4).ToArray(), Is.EqualTo("RIFF"u8.ToArray()));
    Assert.That(BinaryPrimitives.ReadUInt32LittleEndian(wav.AsSpan(24)), Is.EqualTo(22050u));
    Assert.That(BinaryPrimitives.ReadUInt16LittleEndian(wav.AsSpan(34)), Is.EqualTo(8));
    Assert.That(wav.AsSpan(44).ToArray(), Is.EqualTo(expected));
  }

  // INTENDED surface change: IT214/IT215 sample decompression is now implemented, so a
  // VALID compressed block surfaces a decoded WAV instead of falling back to FULL-only.
  // The compressed payload below is a single 8-bit IT214 block of four width-9 data values
  // (8-bit signed deltas 5, -3, 10, -1 → d1 = 5, 2, 12, 11), built LSB-first.
  [Test]
  public void Compressed_DecodesToWav() {
    var compressed = BuildIt214Block8(new sbyte[] { 5, -3, 10, -1 });
    var ptr = ItsSampleDecoder.HeaderSize;
    var hdr = ImpsHeader("Comp", lengthSamples: 4, c5speed: 8000, samplePointer: ptr,
      is16: false, compressed: true, signed: true);
    var buf = new byte[ptr + compressed.Length];
    hdr.CopyTo(buf, 0);
    compressed.CopyTo(buf, ptr);

    using var ms = new MemoryStream(buf);
    var entries = new ItsFormatDescriptor().List(ms, null);
    Assert.That(entries.Any(e => e.Name == "FULL.its"), Is.True);
    Assert.That(entries.Any(e => e.Name == "samples/01_Comp.wav" && e.Kind == "Sample"), Is.True);

    using var output = new MemoryStream();
    new ItsFormatDescriptor().ExtractEntry(new MemoryStream(buf), "samples/01_Comp.wav", output, null);
    var wav = output.ToArray();
    // 8-bit unsigned WAV: signed d1 (5, 2, 12, 11) rebiased by +128.
    Assert.That(BinaryPrimitives.ReadUInt16LittleEndian(wav.AsSpan(34)), Is.EqualTo(8));
    Assert.That(wav.AsSpan(44, 4).ToArray(), Is.EqualTo(new byte[] { 133, 130, 140, 139 }));
  }

  [Test]
  public void CompressedGarbage_FallsBackToFullOnly() {
    // A length prefix that overruns the buffer with no real data: decode yields a WAV of
    // zero-deltas, which is still a valid (silent) sample — but a truncated stream where the
    // declared sample count cannot be satisfied degrades to FULL-only.
    var ptr = ItsSampleDecoder.HeaderSize;
    var hdr = ImpsHeader("Bad", lengthSamples: 0, c5speed: 8000, samplePointer: ptr,
      is16: false, compressed: true, signed: true);
    var buf = new byte[ptr + 2];
    hdr.CopyTo(buf, 0);

    using var ms = new MemoryStream(buf);
    var entries = new ItsFormatDescriptor().List(ms, null);
    Assert.That(entries.Any(e => e.Name == "FULL.its"), Is.True);
    Assert.That(entries.Any(e => e.Kind == "Sample"), Is.False);
  }

  /// <summary>Builds a single 8-bit IT214 compressed block from signed 8-bit deltas (width 9, no escapes).</summary>
  private static byte[] BuildIt214Block8(sbyte[] deltas) {
    var bytes = new List<byte>();
    var cur = 0;
    var bits = 0;
    void Write(int value, int width) {
      for (var i = 0; i < width; ++i) {
        if ((value & (1 << i)) != 0) cur |= 1 << bits;
        if (++bits == 8) { bytes.Add((byte)cur); cur = 0; bits = 0; }
      }
    }
    foreach (var d in deltas)
      Write((byte)d, 9); // width 9 carries the 8-bit pattern, bit 8 clear (data, not escape)
    if (bits > 0) bytes.Add((byte)cur);
    var result = new byte[2 + bytes.Count];
    result[0] = (byte)(bytes.Count & 0xFF);
    result[1] = (byte)((bytes.Count >> 8) & 0xFF);
    bytes.CopyTo(result, 2);
    return result;
  }

  [Test]
  public void Truncated_FallsBackToFullOnly() {
    using var ms = new MemoryStream("IMP"u8.ToArray());
    var entries = new ItsFormatDescriptor().List(ms, null);
    Assert.That(entries.Any(e => e.Name == "FULL.its"), Is.True);
    Assert.That(entries.Any(e => e.Kind == "Sample"), Is.False);
  }

  private static byte[] StereoIts(byte[] data, int frames, bool compressed) {
    var ptr = ItsSampleDecoder.HeaderSize;
    var hdr = ImpsHeader("Wide", frames, c5speed: 8000, samplePointer: ptr, is16: false, compressed: compressed, signed: true);
    hdr[18] |= 0x04; // stereo
    var buf = new byte[ptr + data.Length];
    hdr.CopyTo(buf, 0);
    data.CopyTo(buf, ptr);
    return buf;
  }

  private static byte[] ExtractWav(byte[] its) {
    using var output = new MemoryStream();
    new ItsFormatDescriptor().ExtractEntry(new MemoryStream(its), "samples/01_Wide.wav", output, null);
    return output.ToArray();
  }

  [Test, Category("HappyPath")]
  public void GivenAPlainStereoSample_WhenExtracted_ThenTheWavInterleavesItsLeftAndRightHalves() {
    // Left 1, 2, 3 then right -1, -2, -3 (signed 8-bit) → stereo WAV frames rebiased by +128.
    var wav = ExtractWav(StereoIts([1, 2, 3, 0xFF, 0xFE, 0xFD], 3, compressed: false));

    Assert.That(BinaryPrimitives.ReadUInt16LittleEndian(wav.AsSpan(22)), Is.EqualTo(2), "channels");
    Assert.That(wav.AsSpan(44).ToArray(), Is.EqualTo(new byte[] { 129, 127, 130, 126, 131, 125 }));
  }

  [Test, Category("HappyPath")]
  public void GivenACompressedStereoSample_WhenExtracted_ThenTheRightChannelIsTheSecondBlockSequence() {
    var data = BuildIt214Block8([5, -3]).Concat(BuildIt214Block8([-1, -1])).ToArray();

    var wav = ExtractWav(StereoIts(data, 2, compressed: true));

    Assert.That(BinaryPrimitives.ReadUInt16LittleEndian(wav.AsSpan(22)), Is.EqualTo(2), "channels");
    // left d1 5, 2 ; right -1, -2 ; +128.
    Assert.That(wav.AsSpan(44).ToArray(), Is.EqualTo(new byte[] { 133, 127, 130, 126 }));
  }

  [Test, Category("Boundary")]
  public void GivenAPlainStereoSampleCutInItsRightHalf_WhenExtracted_ThenOnlyFramesWithBothChannelsRemain() {
    var wav = ExtractWav(StereoIts([1, 2, 3, 0xFF], 3, compressed: false));

    Assert.That(wav.AsSpan(44).ToArray(), Is.EqualTo(new byte[] { 129, 127 }));
  }
}
