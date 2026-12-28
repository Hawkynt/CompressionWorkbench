namespace FileFormat.AndroidSparse;

/// <summary>Read-only seekable view of the image a sparse image expands to. It does not own the file.</summary>
internal sealed class AndroidSparseStream(AndroidSparseImage image) : Stream {
  private long _position;

  public override bool CanRead => true;
  public override bool CanSeek => true;
  public override bool CanWrite => false;
  public override long Length => image.Length;

  public override long Position {
    get => this._position;
    set {
      ArgumentOutOfRangeException.ThrowIfNegative(value);
      this._position = value;
    }
  }

  public override int Read(Span<byte> buffer) {
    var count = image.Read(this._position, buffer);
    this._position += count;
    return count;
  }

  public override int Read(byte[] buffer, int offset, int count) {
    ValidateBufferArguments(buffer, offset, count);
    return this.Read(buffer.AsSpan(offset, count));
  }

  public override long Seek(long offset, SeekOrigin origin) {
    var target = offset + origin switch {
      SeekOrigin.Begin => 0,
      SeekOrigin.Current => this._position,
      SeekOrigin.End => image.Length,
      _ => throw new ArgumentOutOfRangeException(nameof(origin)),
    };
    if (target < 0)
      throw new IOException("Seek before the beginning of the image.");
    return this._position = target;
  }

  public override void Flush() { }
  public override void SetLength(long value) => throw new NotSupportedException();
  public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
