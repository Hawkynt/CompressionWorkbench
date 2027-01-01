namespace FileSystem.MinixFs;

/// <summary>Collects what is written to an image, so that an edit reaches it whole or not at all.</summary>
internal sealed class MinixEditBuffer(Stream image) : Stream {
  private const int PageSize = 4096;

  private readonly Dictionary<long, byte[]> _pages = [];
  private long _length = image.Length;

  public override bool CanRead => true;
  public override bool CanSeek => true;
  public override bool CanWrite => true;
  public override long Length => this._length;
  public override long Position { get; set; }

  private byte[] ReadPage(long number) {
    var page = new byte[PageSize];
    if (number * PageSize >= image.Length) return page;
    image.Position = number * PageSize;
    image.ReadAtLeast(page, PageSize, throwOnEndOfStream: false);
    return page;
  }

  public override int Read(byte[] buffer, int offset, int count) => this.Read(buffer.AsSpan(offset, count));

  public override int Read(Span<byte> buffer) {
    var count = (int)Math.Clamp(this._length - this.Position, 0, buffer.Length);
    for (var done = 0; done < count;) {
      var (number, at) = Math.DivRem(this.Position, PageSize);
      var take = (int)Math.Min(PageSize - at, count - done);
      if (this._pages.TryGetValue(number, out var page)) {
        page.AsSpan((int)at, take).CopyTo(buffer[done..]);
      } else {
        var target = buffer.Slice(done, take);
        image.Position = this.Position;
        target[image.ReadAtLeast(target, take, throwOnEndOfStream: false)..].Clear();
      }
      done += take;
      this.Position += take;
    }
    return count;
  }

  public override void Write(byte[] buffer, int offset, int count) => this.Write(buffer.AsSpan(offset, count));

  public override void Write(ReadOnlySpan<byte> buffer) {
    while (!buffer.IsEmpty) {
      var (number, at) = Math.DivRem(this.Position, PageSize);
      if (!this._pages.TryGetValue(number, out var page)) this._pages.Add(number, page = this.ReadPage(number));
      var take = (int)Math.Min(PageSize - at, buffer.Length);
      buffer[..take].CopyTo(page.AsSpan((int)at));
      buffer = buffer[take..];
      this.Position += take;
    }
    this._length = Math.Max(this._length, this.Position);
  }

  /// <summary>Writes what has changed to the image.</summary>
  public void Commit() {
    if (image.Length != this._length) image.SetLength(this._length);
    foreach (var (number, page) in this._pages.OrderBy(p => p.Key)) {
      var at = number * PageSize;
      var length = (int)Math.Min(PageSize, this._length - at);
      if (length <= 0 || this.ReadPage(number).AsSpan(0, length).SequenceEqual(page.AsSpan(0, length))) continue;
      image.Position = at;
      image.Write(page, 0, length);
    }
    image.Flush();
  }

  public override void SetLength(long value) => this._length = value;
  public override void Flush() { }

  public override long Seek(long offset, SeekOrigin origin)
    => this.Position = offset + origin switch { SeekOrigin.Begin => 0, SeekOrigin.Current => this.Position, _ => this._length };
}
