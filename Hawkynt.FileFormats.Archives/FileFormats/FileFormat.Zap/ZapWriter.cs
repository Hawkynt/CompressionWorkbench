using System.Buffers.Binary;

namespace FileFormat.Zap;

/// <summary>
/// Writes Amiga ZAP 1.41 disk archives that ZAP 1.41 itself unpacks: every block of eight cylinders
/// run-length encoded and then LZ77-crunched in ZAP's backward bit stream, plus an optional banner.
/// </summary>
/// <remarks>
/// <para>The run-length stage escapes with the block's least frequent byte (runs of 4–258 bytes); the
/// crunch stage is a greedy match search over the reversed block (distances 2–8,449, lengths 2–276,
/// two-byte matches only up to distance 257). See <c>docs/ZAP-ON-DISK.md</c>.</para>
/// <para>ZAP 1.41 refuses a block whose crunched length is 90,112 bytes or more, and does not unpack
/// a block stored raw, so a block that does not shrink cannot be written; such an image is refused.</para>
/// </remarks>
public static class ZapWriter {
  /// <summary>The identification text ZAP 1.41 writes, NUL included.</summary>
  public static ReadOnlySpan<byte> Identification => "ZAP V1.41 (C)1990 GREMLIN of MAYHEM\0"u8;

  private const int MaxDistance = 8449;
  private const int MaxLength = 276;
  private const int MaxLiteralRun = 275;
  private const int ChainDepth = 64;

  /// <summary>Writes <paramref name="image"/> (an 880 KiB floppy) with an optional banner text.</summary>
  /// <exception cref="ArgumentException">The image is not 901,120 bytes.</exception>
  /// <exception cref="NotSupportedException">A block does not shrink below 90,112 bytes.</exception>
  public static byte[] Write(ReadOnlySpan<byte> image, ReadOnlySpan<byte> banner = default) {
    if (image.Length != ZapReader.Blocks * ZapReader.BlockSize)
      throw new ArgumentException($"ZAP holds an 880 KiB floppy ({ZapReader.Blocks * ZapReader.BlockSize} bytes), not {image.Length}.", nameof(image));
    using var ms = new MemoryStream();
    WriteLength(ms, Identification.Length);
    ms.Write(Identification);
    if (banner.IsEmpty) {
      WriteLength(ms, 0);
    } else {
      var text = banner[^1] == 0 ? banner.ToArray() : [.. banner, 0];
      var crunched = Crunch(text);
      WriteLength(ms, crunched.Length);
      ms.Write(crunched);
    }
    for (var b = 0; b < ZapReader.Blocks; ++b) {
      var crunched = Crunch(RunLengthEncode(image.Slice(b * ZapReader.BlockSize, ZapReader.BlockSize)));
      if (crunched.Length >= ZapReader.BlockSize)
        throw new NotSupportedException($"ZAP: block {b} does not shrink, and ZAP 1.41 cannot unpack a stored block.");
      WriteLength(ms, crunched.Length);
      ms.Write(crunched);
    }
    return ms.ToArray();
  }

  private static void WriteLength(Stream s, int value) {
    Span<byte> b = stackalloc byte[4];
    BinaryPrimitives.WriteUInt32BigEndian(b, (uint)value);
    s.Write(b);
  }

  /// <summary>The run-length stage: header (payload length, block length, escape byte), then the payload.</summary>
  internal static byte[] RunLengthEncode(ReadOnlySpan<byte> block) {
    Span<int> counts = stackalloc int[256];
    foreach (var b in block) ++counts[b];
    var code = 0;
    for (var i = 1; i < 256; ++i)
      if (counts[i] < counts[code]) code = i;
    var output = new List<byte>(block.Length / 2 + 16) { 0, 0, 0, 0, 0, 0, 0, 0, (byte)code };
    for (var i = 0; i < block.Length;) {
      var b = block[i];
      var j = i;
      while (j < block.Length && block[j] == b && j - i < 258) ++j;
      if (j - i >= 4) {
        output.Add((byte)code); output.Add((byte)(j - i - 3)); output.Add(b);
        i = j;
        continue;
      }
      if (b == code) { output.Add((byte)code); output.Add(0); } else output.Add(b);
      ++i;
    }
    var result = output.ToArray();
    BinaryPrimitives.WriteUInt32BigEndian(result, (uint)(result.Length - 9));
    BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(4), (uint)block.Length);
    return result;
  }

  /// <summary>The LZ77 stage, in the backward layout <see cref="ZapReader"/> decodes.</summary>
  internal static byte[] Crunch(ReadOnlySpan<byte> data) {
    var r = data.ToArray();
    Array.Reverse(r);
    var bits = new BitSink();
    bits.Put(1, 1); // the decoder skips bits up to the first set one
    var n = r.Length;
    var head = new int[1 << 16];
    Array.Fill(head, -1);
    var previous = new int[n];
    var literals = new List<byte>();

    int Hash(int q) => ((r[q] << 8) ^ (r[q + 1] << 4) ^ r[q + 2]) & 0xFFFF;
    void Add(int q) {
      if (q + 3 > n) return;
      var h = Hash(q);
      previous[q] = head[h];
      head[h] = q;
    }

    void FlushLiterals() {
      if (literals.Count == 0) {
        bits.Put(3, 2); bits.Put(1, 1); bits.Put(1, 1); // no literals
        return;
      }
      for (var start = 0; start < literals.Count; start += MaxLiteralRun) {
        if (start > 0) { bits.Put(3, 2); bits.Put(1, 1); bits.Put(1, 1); } // no match between runs
        var m = Math.Min(MaxLiteralRun, literals.Count - start);
        if (m >= 20) { bits.Put(3, 2); bits.Put(1, 1); bits.Put(0, 1); bits.Put(m - 20, 8); }
        else if (m >= 4) { bits.Put(3, 2); bits.Put(0, 1); bits.Put(m - 4, 4); }
        else bits.Put(m - 1, 2);
        for (var k = 0; k < m; ++k) bits.Put(literals[start + k], 8);
      }
      literals.Clear();
    }

    for (var q = 0; q < n;) {
      var (length, distance) = FindMatch(r, q, head, previous, Hash);
      if (length >= 2) {
        FlushLiterals();
        if (length == 2) {
          bits.Put(0, 2); bits.Put(distance - 2, 8);
        } else {
          if (length <= 4) bits.Put(length - 2, 2);
          else if (length <= 20) { bits.Put(3, 2); bits.Put(0, 1); bits.Put(length - 5, 4); }
          else { bits.Put(3, 2); bits.Put(1, 1); bits.Put(0, 1); bits.Put(length - 21, 8); }
          if (distance <= 257) { bits.Put(0, 1); bits.Put(distance - 2, 8); }
          else { bits.Put(1, 1); bits.Put(distance - 258, 13); }
        }
        for (var k = 0; k < length; ++k) Add(q + k);
        q += length;
      } else {
        literals.Add(r[q]);
        Add(q);
        ++q;
      }
    }
    if (literals.Count > 0)
      FlushLiterals();

    var longs = bits.ToLongs();
    uint sum = 0;
    foreach (var v in longs) sum ^= v;
    var output = new byte[longs.Count * 4 + 8];
    for (var i = 0; i < longs.Count; ++i)
      BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan((longs.Count - 1 - i) * 4), longs[i]);
    BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(longs.Count * 4), sum);
    BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(longs.Count * 4 + 4), (uint)data.Length);
    return output;
  }

  private static (int Length, int Distance) FindMatch(byte[] r, int q, int[] head, int[] previous, Func<int, int> hash) {
    var n = r.Length;
    int bestLength = 0, bestDistance = 0;
    if (q + 3 <= n) {
      var depth = 0;
      for (var c = head[hash(q)]; c >= 0 && depth < ChainDepth; c = previous[c], ++depth) {
        var d = q - c;
        if (d > MaxDistance) break;
        if (d < 2) continue;
        var l = 0;
        while (q + l < n && l < MaxLength && r[c + l] == r[q + l]) ++l;
        if (l > bestLength) { bestLength = l; bestDistance = d; if (l == MaxLength) break; }
      }
    }
    if (bestLength >= 3)
      return (bestLength, bestDistance);
    if (q + 2 <= n)
      for (var d = 2; d <= Math.Min(33, q); ++d)
        if (r[q - d] == r[q] && r[q - d + 1] == r[q + 1])
          return (2, d);
    return (0, 0);
  }

  /// <summary>Bits in reading order, packed least-significant first into 32-bit words.</summary>
  private sealed class BitSink {
    private readonly List<uint> _longs = [];
    private int _used = 32;

    public void Put(int value, int count) {
      for (var s = count - 1; s >= 0; --s) {
        if (this._used == 32) { this._longs.Add(0); this._used = 0; }
        if (((value >> s) & 1) != 0) this._longs[^1] |= 1u << this._used;
        ++this._used;
      }
    }

    public List<uint> ToLongs() => this._longs;
  }
}
