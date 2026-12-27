namespace FileFormat.Pack200;

/// <summary>
/// A forward-only cursor over the byte stream of a Pack200 segment that decodes
/// bands of integers using their BHSD codings (JSR-200 section 5.4).
/// </summary>
public sealed class Pack200BandReader {
  private readonly byte[] _data;
  private int _pos;

  /// <summary>Creates a reader positioned at the start of <paramref name="data"/>.</summary>
  public Pack200BandReader(byte[] data) {
    this._data = data ?? throw new ArgumentNullException(nameof(data));
  }

  /// <summary>Current byte offset of the cursor.</summary>
  public int Position => this._pos;

  /// <summary>Total number of bytes available.</summary>
  public int Length => this._data.Length;

  /// <summary>Reads a single raw byte, advancing the cursor.</summary>
  public int ReadByte() {
    if (this._pos >= this._data.Length)
      throw new InvalidDataException("Pack200: unexpected end of band data.");
    return this._data[this._pos++];
  }

  /// <summary>
  /// Decodes one value using <paramref name="coding"/>. The delta flag is intentionally
  /// ignored here; callers use <see cref="ReadBand"/> to apply running deltas across a band.
  /// </summary>
  public long ReadValue(Pack200Coding coding) {
    var l = coding.L;
    long value = 0;
    long scale = 1;
    for (var i = 0; i < coding.B; ++i) {
      var b = this.ReadByte();
      value += b * scale;
      if (b < l)
        break;
      scale *= coding.H;
    }
    return ApplySign(value, coding.S);
  }

  /// <summary>
  /// Reads <paramref name="count"/> values as a single band whose primary encoding is
  /// <paramref name="coding"/>, honouring a band coding specifier in front of the values.
  /// </summary>
  public long[] ReadBand(Pack200Coding coding, int count)
    => Array.ConvertAll(this.ReadInts(coding, count), static v => (long)v);

  /// <summary>Reads a band as the 32-bit values the format defines.</summary>
  internal int[] ReadInts(Pack200Coding coding, long count) {
    ArgumentOutOfRangeException.ThrowIfNegative(count);
    if (count == 0)
      return [];

    // Every value takes at least one byte, which bounds what a damaged count can allocate.
    if (count > this._data.Length - this._pos)
      throw new InvalidDataException("Pack200: a band is longer than the archive.");

    var result = new int[count];
    this.ReadSpecifier(coding).Read(this, result);
    return result;
  }

  /// <summary>Takes the next <paramref name="count"/> bytes without copying them.</summary>
  internal ReadOnlyMemory<byte> ReadBytes(long count) {
    if (count < 0 || count > this._data.Length - this._pos)
      throw new InvalidDataException("Pack200: a byte band is longer than the archive.");
    var result = this._data.AsMemory(this._pos, (int)count);
    this._pos += (int)count;
    return result;
  }

  /// <summary>The bytes band coding specifiers continue in (the band_headers band).</summary>
  internal ReadOnlyMemory<byte> BandHeaders { get; set; }

  /// <summary>Moves the cursor, used to go to the declared end of a segment.</summary>
  internal void Seek(int position) => this._pos = position;

  // ── Meta-coding (JSR-200 section 6.7) ─────────────────────────────────────

  private int NextHeaderByte() {
    if (this.BandHeaders.IsEmpty)
      throw new InvalidDataException("Pack200: band_headers is too short.");
    var result = this.BandHeaders.Span[0];
    this.BandHeaders = this.BandHeaders[1..];
    return result;
  }

  /// <summary>
  /// Finds the coding of the band that starts here. A first value outside the usual range of the
  /// primary encoding is the first byte of a specifier; any other value belongs to the band.
  /// </summary>
  private Specifier ReadSpecifier(Pack200Coding primary) {
    if (primary.B <= 1 || primary.H >= 256)
      return new Simple(primary);

    var start = this._pos;
    var first = this.ReadValue(primary);
    var escape = primary.S != 0 ? -1 - first : first - primary.L;
    if (escape is >= 0 and <= 255)
      return this.ParseSpecifier((int)escape, primary);

    this._pos = start;
    return new Simple(primary);
  }

  private Specifier ParseSpecifier(int first, Pack200Coding primary, int depth = 0) {
    if (depth > MaxSpecifierDepth)
      throw new InvalidDataException("Pack200: a band coding specifier is nested too deeply.");

    switch (first) {
      case 0:
        return new Simple(primary);
      case <= 115:
        return new Simple(Pack200Coding.Canonical[first - 1]);
      case 116: {
        var shape = this.NextHeaderByte();
        var h = this.NextHeaderByte() + 1;
        var coding = new Pack200Coding((shape >> 3) + 1, h, (shape >> 1) & 3, shape & 1);
        if (coding.B > 5 || coding.S > 2 || (coding.B == 1 && h != 256) || (coding.B == 5 && h == 256))
          throw new InvalidDataException("Pack200: illegal arbitrary coding.");
        return new Simple(coding);
      }
      case <= 140: {
        var bits = first - 117;
        var length = ((bits & 4) != 0 ? this.NextHeaderByte() : 3) + 1 << 4 * (bits & 3);
        var defaults = bits >> 3;
        var a = defaults == 1 ? new Simple(primary) : this.ParseSpecifier(this.NextHeaderByte(), primary, depth + 1);
        var b = defaults == 2 ? new Simple(primary) : this.ParseSpecifier(this.NextHeaderByte(), primary, depth + 1);
        return new Run(length, a, b);
      }
      case <= 188: {
        var bits = first - 141;
        var tokenL = bits >> 2;
        var favored = (bits & 1) != 0 ? new Simple(primary) : this.ParseSpecifier(this.NextHeaderByte(), primary, depth + 1);
        var tokens = tokenL != 0 ? null : this.ParseSpecifier(this.NextHeaderByte(), primary, depth + 1);
        var unfavored = (bits & 2) != 0 ? new Simple(primary) : this.ParseSpecifier(this.NextHeaderByte(), primary, depth + 1);
        return new Population(favored, tokens, tokenL, unfavored);
      }
      default:
        throw new InvalidDataException($"Pack200: unknown band coding specifier {first}.");
    }
  }

  private const int MaxSpecifierDepth = 64;

  private abstract class Specifier {
    /// <summary>Fills <paramref name="target"/> with consecutive values.</summary>
    public abstract void Read(Pack200BandReader reader, Span<int> target);
  }

  /// <summary>One BHSD coding for every value.</summary>
  private sealed class Simple(Pack200Coding coding) : Specifier {
    private readonly long _cardinality = coding.Cardinality;

    public override void Read(Pack200BandReader reader, Span<int> target) {
      var running = 0;
      foreach (ref var value in target)
        value = this.Next(reader, ref running);
    }

    public int Next(Pack200BandReader reader, ref int running) {
      var value = (int)reader.ReadValue(coding);
      if (coding.D == 0)
        return value;

      running += value;
      if (this._cardinality <= int.MaxValue)
        running = (int)(((long)running % this._cardinality + this._cardinality) % this._cardinality);
      return running;
    }
  }

  /// <summary>One coding for the first values, another for the rest (section 6.6).</summary>
  private sealed class Run(int length, Specifier head, Specifier tail) : Specifier {
    public int Length => length;
    public Specifier Head => head;
    public Specifier Tail => tail;

    public override void Read(Pack200BandReader reader, Span<int> target) {
      if (target.Length <= length)
        throw new InvalidDataException("Pack200: a run specifier covers the whole band.");
      head.Read(reader, target[..length]);
      tail.Read(reader, target[length..]);
    }
  }

  /// <summary>A table of frequent values, a token per value, and the values not in the table (section 6.5).</summary>
  private sealed class Population(Specifier favored, Specifier? tokens, int tokenL, Specifier unfavored) : Specifier {
    /// <summary>The L parameter by TDefL.</summary>
    private static readonly int[] _TokenL = [0, 4, 8, 16, 32, 64, 128, 192, 224, 240, 248, 252];

    public override void Read(Pack200BandReader reader, Span<int> target) {
      var table = ReadTable(reader, favored);
      (tokens ?? new Simple(TokenCoding(table.Count, _TokenL[tokenL]))).Read(reader, target);

      var rest = new int[target.Count(0)];
      if (rest.Length > 0)
        unfavored.Read(reader, rest);

      var next = 0;
      foreach (ref var value in target)
        value = value == 0
          ? rest[next++]
          : (uint)value <= (uint)table.Count ? table[value - 1] : throw new InvalidDataException("Pack200: a population token is out of range.");
    }

    private static Pack200Coding TokenCoding(int count, int l) {
      if (count < 256)
        return Pack200Coding.Byte1;
      for (var b = 1; b <= 5; ++b) {
        Pack200Coding result = new(b, 256 - l, 0, 0);
        if (result.Cardinality > count)
          return result;
      }

      throw new InvalidDataException("Pack200: no token coding fits the population table.");
    }

    /// <summary>The table ends with a repetition of its last value or of the value closest to zero.</summary>
    private static List<int> ReadTable(Pack200BandReader reader, Specifier coding) {
      var table = new List<int>();
      var central = 0;
      while (coding is Run run) {
        if (run.Length > reader.Length - reader.Position)
          throw new InvalidDataException("Pack200: a population table is longer than the archive.");
        var part = new int[run.Length];
        run.Head.Read(reader, part);
        foreach (var value in part)
          Add(value);
        coding = run.Tail;
      }

      if (coding is not Simple simple)
        throw new InvalidDataException("Pack200: population codings cannot be nested.");
      for (var running = 0;;) {
        var value = simple.Next(reader, ref running);
        if (table.Count > 0 && (value == table[^1] || value == central))
          return table;
        Add(value);
      }

      void Add(int value) {
        if (table.Count == 0 || Centrality(value) < Centrality(central))
          central = value;
        table.Add(value);
      }

      static uint Centrality(int value) => (uint)((value >> 31) ^ (value << 1));
    }
  }

  /// <summary>
  /// Folds an unsigned magnitude into a signed value using the S-bit sign convention
  /// from JSR-200 section 5.4.3. S=0 leaves the value unsigned.
  /// </summary>
  private static long ApplySign(long value, int s) {
    if (s == 0)
      return value;
    var mask = (1L << s) - 1;
    // The low S bits carry the sign: all-ones => negative, otherwise non-negative.
    return (value & mask) == mask
      ? -(value >> s) - 1
      : value - (value >> s);
  }
}
