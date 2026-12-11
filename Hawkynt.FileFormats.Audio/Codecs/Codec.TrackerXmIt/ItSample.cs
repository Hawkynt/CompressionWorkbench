#pragma warning disable CS1591
using System.Buffers.Binary;

namespace Codec.TrackerXmIt;

/// <summary>
/// A parsed IT sample (IMPS header) with its PCM expanded to signed 16-bit. Handles 8/16-bit,
/// signed/unsigned, and IT214/IT215 compression via <see cref="ItSampleDecompressor"/>. Stereo
/// samples (flag 0x04, honoured from tracker version 2.14 on) store their left channel, then their
/// right channel, plain or as two block sequences; <see cref="SourcePcm"/> keeps both channels and
/// <see cref="Pcm"/> is their mono downmix for the engine.
/// </summary>
public sealed class ItSample {

  /// <summary>
  /// Provides the name value.
  /// </summary>
  public string Name = "";
  /// <summary>
  /// Provides the global volume value.
  /// </summary>
  public int GlobalVolume = 64;
  /// <summary>
  /// Provides the default volume value.
  /// </summary>
  public int DefaultVolume = 64;
  /// <summary>
  /// Provides the default pan value.
  /// </summary>
  public int DefaultPan = 32;   // 0..64, bit7 = use
  /// <summary>
  /// Provides the use pan value.
  /// </summary>
  public bool UsePan;
  /// <summary>
  /// Provides the c 5 speed value.
  /// </summary>
  public int C5Speed = 8363;
  /// <summary>
  /// Provides the loop value.
  /// </summary>
  public bool Loop;
  /// <summary>
  /// Provides the ping pong value.
  /// </summary>
  public bool PingPong;
  /// <summary>
  /// Provides the sustain loop value.
  /// </summary>
  public bool SustainLoop;
  /// <summary>
  /// Provides the sustain ping pong value.
  /// </summary>
  public bool SustainPingPong;
  /// <summary>
  /// Provides the loop start value.
  /// </summary>
  public int LoopStart;
  /// <summary>
  /// Provides the loop end value.
  /// </summary>
  public int LoopEnd;
  /// <summary>
  /// Provides the sustain start value.
  /// </summary>
  public int SustainStart;
  /// <summary>
  /// Provides the sustain end value.
  /// </summary>
  public int SustainEnd;
  /// <summary>
  /// Provides the pcm value.
  /// </summary>
  public short[] Pcm = [];
  /// <summary>Channels of the stored sample: 2 for a stereo sample, else 1.</summary>
  public int Channels = 1;
  /// <summary>The stored sample as signed 16-bit PCM, interleaved by frame when <see cref="Channels"/> is 2.</summary>
  public short[] SourcePcm = [];
  /// <summary>
  /// Provides the vibrato speed and vibrato depth and vibrato rate and vibrato type value.
  /// </summary>
  public int VibratoSpeed, VibratoDepth, VibratoRate, VibratoType;

  /// <summary>
  /// Parses the value from the supplied data.
  /// </summary>
  /// <param name="blob">The whole module.</param>
  /// <param name="off">Offset of the IMPS header.</param>
  /// <param name="createdWith">The module's tracker version (Cwt/v). Impulse Tracker before 2.14
  /// left the stereo flag set on imported mono samples, so the flag counts only from 0x0214 on.</param>
  public static ItSample Parse(byte[] blob, int off, int createdWith = 0x0214) {
    var s = new ItSample();
    if (off <= 0 || off + 80 > blob.Length) return s;
    if (!(blob[off] == 'I' && blob[off + 1] == 'M' && blob[off + 2] == 'P' && blob[off + 3] == 'S'))
      return s;

    s.Name = ItModule.ReadAscii(blob, off + 20, 26);
    s.GlobalVolume = blob[off + 17];
    var flags = blob[off + 18];
    s.DefaultVolume = blob[off + 19];
    var cvt = blob[off + 46];
    var dfp = blob[off + 47];
    s.UsePan = (dfp & 0x80) != 0;
    s.DefaultPan = dfp & 0x7F;

    var length = (int)BinaryPrimitives.ReadUInt32LittleEndian(blob.AsSpan(off + 48, 4));
    s.LoopStart = (int)BinaryPrimitives.ReadUInt32LittleEndian(blob.AsSpan(off + 52, 4));
    s.LoopEnd = (int)BinaryPrimitives.ReadUInt32LittleEndian(blob.AsSpan(off + 56, 4));
    s.C5Speed = (int)BinaryPrimitives.ReadUInt32LittleEndian(blob.AsSpan(off + 60, 4));
    if (s.C5Speed <= 0) s.C5Speed = 8363;
    s.SustainStart = (int)BinaryPrimitives.ReadUInt32LittleEndian(blob.AsSpan(off + 64, 4));
    s.SustainEnd = (int)BinaryPrimitives.ReadUInt32LittleEndian(blob.AsSpan(off + 68, 4));
    var dataPtr = (int)BinaryPrimitives.ReadUInt32LittleEndian(blob.AsSpan(off + 72, 4));

    s.VibratoSpeed = blob[off + 76];
    s.VibratoDepth = blob[off + 77];
    s.VibratoRate = blob[off + 78];
    s.VibratoType = blob[off + 79];

    var hasData = (flags & 0x01) != 0;
    var is16 = (flags & 0x02) != 0;
    var stereo = (flags & 0x04) != 0 && createdWith >= 0x0214;
    var compressed = (flags & 0x08) != 0;
    s.Loop = (flags & 0x10) != 0;
    s.SustainLoop = (flags & 0x20) != 0;
    s.PingPong = (flags & 0x40) != 0;
    s.SustainPingPong = (flags & 0x80) != 0;
    var signed = (cvt & 0x01) != 0;
    var it215 = (cvt & 0x04) != 0;

    if (!hasData || length <= 0 || dataPtr <= 0 || dataPtr >= blob.Length)
      return s;

    var channels = stereo ? 2 : 1;
    if (compressed) {
      try {
        var stream = blob.AsSpan(dataPtr, blob.Length - dataPtr);
        s.SourcePcm = is16
          ? ItSampleDecompressor.Decompress16(stream, length, channels, it215)
          : Array.ConvertAll(ItSampleDecompressor.Decompress8(stream, length, channels, it215), v => (short)(v << 8));
      } catch {
        s.SourcePcm = [];
      }
    } else
      s.SourcePcm = DecodePcm(blob, dataPtr, length, is16, signed, channels);

    if (s.SourcePcm.Length > 0) s.Channels = channels;
    s.Pcm = Downmix(s.SourcePcm, s.Channels);
    return s;
  }

  /// <summary>Plain PCM; a stereo sample holds all left samples, then all right samples.</summary>
  private static short[] DecodePcm(byte[] blob, int dataPtr, int length, bool is16, bool signed, int channels) {
    var bytesPerSample = is16 ? 2 : 1;
    var available = (blob.Length - dataPtr) / bytesPerSample;
    // The right channel starts after all left samples; a cut-short sample keeps only the frames
    // whose right sample is present.
    var frames = (int)Math.Max(0, Math.Min(length, (long)available - (long)(channels - 1) * length));
    var pcm = new short[frames * channels];

    for (var c = 0; c < channels; ++c)
      for (var i = 0; i < frames; ++i) {
        short v;
        if (is16) {
          var o = dataPtr + ((long)c * length + i) * 2;
          var raw = (ushort)(blob[o] | (blob[o + 1] << 8));
          v = signed ? unchecked((short)raw) : unchecked((short)(raw - 32768));
        } else {
          var o = dataPtr + (long)c * length + i;
          var raw = blob[o];
          v = signed ? (short)(unchecked((sbyte)raw) << 8) : (short)((raw - 128) << 8);
        }
        pcm[i * channels + c] = v;
      }
    return pcm;
  }

  private static short[] Downmix(short[] interleaved, int channels) {
    if (channels == 1) return interleaved;
    var mono = new short[interleaved.Length / channels];
    for (var i = 0; i < mono.Length; ++i) {
      var acc = 0;
      for (var c = 0; c < channels; ++c) acc += interleaved[i * channels + c];
      mono[i] = (short)(acc / channels);
    }
    return mono;
  }
}
