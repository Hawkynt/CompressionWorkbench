namespace FileFormat.Courgette;

/// <summary>
/// A read cursor over a byte range, with Courgette's varint encodings: unsigned LEB128-style
/// 32-bit values, and signed values folded so that small magnitudes stay short
/// (<c>0000xxxx</c> as <c>000xxxx0</c>, <c>1111xxxx</c> as <c>000yyyy1</c> with yyyy the
/// complement). Converted from Chromium's <c>courgette/streams.cc</c> (BSD-3-Clause).
/// </summary>
internal sealed class SourceStream {
  private byte[] buffer = [];
  private int start;
  private int end;
  private int current;

  public SourceStream() { }

  public SourceStream(byte[] buffer, int offset, int length) => this.Init(buffer, offset, length);

  public void Init(byte[] data, int offset, int length) {
    this.buffer = data;
    this.start = offset;
    this.current = offset;
    this.end = offset + length;
  }

  public void Init(SinkStream sink) {
    var bytes = sink.ToArray();
    this.Init(bytes, 0, bytes.Length);
  }

  public byte[] Buffer => this.buffer;
  public int Position => this.current;
  public int Remaining => this.end - this.current;
  public bool Empty => this.current == this.end;

  public ReadOnlySpan<byte> RemainingSpan => this.buffer.AsSpan(this.current, this.end - this.current);

  public bool Read(Span<byte> destination) {
    if (destination.Length > this.Remaining)
      return false;
    this.buffer.AsSpan(this.current, destination.Length).CopyTo(destination);
    this.current += destination.Length;
    return true;
  }

  public bool ReadByte(out byte value) {
    value = 0;
    if (this.current >= this.end)
      return false;
    value = this.buffer[this.current++];
    return true;
  }

  public bool ReadVarint32(out uint value) {
    value = 0;
    var p = this.current;
    for (var shift = 0; shift <= 28; shift += 7) {
      if (p >= this.end)
        return false;
      uint digit = this.buffer[p++];
      value |= (digit & 127) << shift;
      if (digit < 128) {
        this.current = p;
        return true;
      }
    }

    return false; // longer than a varint32
  }

  public bool ReadVarint32Signed(out int value) {
    value = 0;
    if (!this.ReadVarint32(out var raw))
      return false;
    value = (raw & 1) != 0 ? ~(int)(raw >> 1) : (int)(raw >> 1);
    return true;
  }

  public bool ShareSubstream(int offset, int length, SourceStream substream) {
    if (offset < 0 || length < 0 || offset > this.Remaining || length > this.Remaining - offset)
      return false;
    substream.Init(this.buffer, this.current + offset, length);
    return true;
  }

  public bool ReadSubstream(int length, SourceStream substream) {
    if (!this.ShareSubstream(0, length, substream))
      return false;
    this.current += length;
    return true;
  }

  public bool Skip(int count) {
    if (count < 0 || count > this.Remaining)
      return false;
    this.current += count;
    return true;
  }
}

/// <summary>A growable output buffer with Courgette's varint writers.</summary>
internal sealed class SinkStream {
  private readonly MemoryStream data = new();

  public int Length => (int)this.data.Length;

  public void Write(ReadOnlySpan<byte> bytes) => this.data.Write(bytes);

  public void WriteByte(byte value) => this.data.WriteByte(value);

  public void WriteVarint32(uint value) {
    while (value >= 128) {
      this.data.WriteByte((byte)(value | 128));
      value >>= 7;
    }
    this.data.WriteByte((byte)value);
  }

  public void WriteVarint32Signed(int value) =>
    this.WriteVarint32(value < 0 ? unchecked((uint)(~value) * 2 + 1) : unchecked((uint)value * 2));

  public void Append(SinkStream other) {
    this.data.Write(other.data.GetBuffer(), 0, (int)other.data.Length);
    other.Retire();
  }

  public void Retire() => this.data.SetLength(0);

  public byte[] ToArray() => this.data.ToArray();

  public ReadOnlySpan<byte> Span => this.data.GetBuffer().AsSpan(0, (int)this.data.Length);
}

/// <summary>
/// Up to ten parallel streams. Serialised as a header — the format version 20090218, the
/// stream count and each stream's length, all varints — followed by the streams' bytes.
/// Nested sets travel inside stream 0 as a count and lengths (see <see cref="ReadSet"/>).
/// </summary>
internal sealed class SourceStreamSet {
  public const int MaxStreams = 10;
  public const uint SerializationVersion = 20090218;

  private readonly SourceStream[] streams = Enumerable.Range(0, MaxStreams).Select(_ => new SourceStream()).ToArray();
  private int count = MaxStreams;

  public SourceStream Stream(int index) => this.streams[index];

  public bool Init(byte[] data, int offset, int length) {
    var header = new SourceStream(data, offset, length);
    if (!header.ReadVarint32(out var version) || version != SerializationVersion)
      return false;
    if (!header.ReadVarint32(out var streamCount) || streamCount > MaxStreams)
      return false;

    var lengths = new uint[streamCount];
    ulong total = 0;
    for (var i = 0; i < streamCount; ++i) {
      if (!header.ReadVarint32(out lengths[i]))
        return false;
      total += lengths[i];
    }

    if ((ulong)header.Remaining != total)
      return false;

    this.count = (int)streamCount;
    var position = header.Position;
    for (var i = 0; i < this.count; ++i) {
      this.streams[i].Init(data, position, (int)lengths[i]);
      position += (int)lengths[i];
    }

    return true;
  }

  public bool Init(SourceStream source) => this.Init(source.Buffer, source.Position, source.Remaining);

  /// <summary>Reads a nested set: stream 0 carries its stream count and lengths, every stream its slice.</summary>
  public bool ReadSet(SourceStreamSet set) {
    var control = this.streams[0];
    if (!control.ReadVarint32(out var streamCount) || streamCount > MaxStreams)
      return false;
    var lengths = new uint[MaxStreams];
    for (var i = 0; i < streamCount; ++i)
      if (!control.ReadVarint32(out lengths[i]))
        return false;
    for (var i = 0; i < streamCount; ++i)
      if (lengths[i] > int.MaxValue || !this.streams[i].ReadSubstream((int)lengths[i], set.streams[i]))
        return false;
    return true;
  }

  public bool Empty {
    get {
      for (var i = 0; i < this.count; ++i)
        if (this.streams[i].Remaining != 0)
          return false;
      return true;
    }
  }
}

/// <summary>The writing side of <see cref="SourceStreamSet"/>.</summary>
internal sealed class SinkStreamSet {
  private readonly SinkStream[] streams = Enumerable.Range(0, SourceStreamSet.MaxStreams).Select(_ => new SinkStream()).ToArray();
  private int count = SourceStreamSet.MaxStreams;

  public SinkStream Stream(int index) => this.streams[index];

  public void Init(int streamIndexLimit) => this.count = streamIndexLimit;

  public void CopyTo(SinkStream combined) {
    var header = new SinkStream();
    header.WriteVarint32(SourceStreamSet.SerializationVersion);
    header.WriteVarint32((uint)this.count);
    for (var i = 0; i < this.count; ++i)
      header.WriteVarint32((uint)this.streams[i].Length);
    combined.Append(header);
    for (var i = 0; i < this.count; ++i)
      combined.Append(this.streams[i]);
  }

  /// <summary>Appends <paramref name="set"/> as a nested set (count covers up to the last non-empty stream).</summary>
  public void WriteSet(SinkStreamSet set) {
    var lengths = new uint[SourceStreamSet.MaxStreams];
    var streamCount = 0;
    for (var i = 0; i < SourceStreamSet.MaxStreams; ++i) {
      lengths[i] = (uint)set.streams[i].Length;
      if (lengths[i] > 0)
        streamCount = i + 1;
    }

    var control = this.streams[0];
    control.WriteVarint32((uint)streamCount);
    for (var i = 0; i < streamCount; ++i)
      control.WriteVarint32(lengths[i]);
    for (var i = 0; i < streamCount; ++i)
      this.streams[i].Append(set.streams[i]);
  }
}
