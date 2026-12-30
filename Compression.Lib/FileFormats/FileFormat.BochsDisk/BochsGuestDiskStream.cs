namespace FileFormat.BochsDisk;

/// <summary>
/// Read-only, seekable view of the guest disk in a Bochs "Growing" redolog. Extents are
/// resolved through the catalog on each read, so the disk is never held in memory. A sector
/// reads as zeros when its extent is not allocated or the extent's bitmap does not mark it.
/// </summary>
internal sealed class BochsGuestDiskStream : Stream {
  private readonly Stream _source;
  private readonly BochsImage _image;
  private readonly byte[] _bitmap;
  private long _bitmapExtent = -1;
  private long _position;

  /// <summary>
  /// Builds a lazy guest-disk stream over <paramref name="source"/>, which stays open on dispose.
  /// </summary>
  public BochsGuestDiskStream(Stream source, BochsImage image) {
    ArgumentNullException.ThrowIfNull(source);
    ArgumentNullException.ThrowIfNull(image);
    if (!source.CanSeek) throw new ArgumentException("Underlying stream must be seekable.", nameof(source));
    this._source = source;
    this._image = image;
    this._bitmap = new byte[(image.ExtentBytes / BochsImage.SectorSize + 7) / 8];
  }

  public override bool CanRead => true;
  public override bool CanSeek => true;
  public override bool CanWrite => false;
  public override long Length => this._image.DiskLength;

  public override long Position {
    get => this._position;
    set {
      ArgumentOutOfRangeException.ThrowIfNegative(value);
      this._position = value;
    }
  }

  public override int Read(byte[] buffer, int offset, int count) {
    ArgumentNullException.ThrowIfNull(buffer);
    if (this._position >= this.Length) return 0;

    var remaining = (int)Math.Min(count, this.Length - this._position);
    var produced = 0;
    while (produced < remaining) {
      var (extent, within) = Math.DivRem(this._position, this._image.ExtentBytes);
      var chunk = (int)Math.Min(remaining - produced, this._image.ExtentBytes - within);
      if (this._image.PlaceOf(extent) is { } place) {
        this.LoadBitmap(extent, place.Bitmap);
        chunk = this.ReadRun(buffer.AsSpan(offset + produced, chunk), place.Data, within);
      } else
        buffer.AsSpan(offset + produced, chunk).Clear();

      produced += chunk;
      this._position += chunk;
    }
    return produced;
  }

  private void LoadBitmap(long extent, long start) {
    if (this._bitmapExtent == extent)
      return;
    this._source.Position = start;
    var got = this._source.ReadAtLeast(this._bitmap, this._bitmap.Length, throwOnEndOfStream: false);
    this._bitmap.AsSpan(got).Clear();
    this._bitmapExtent = extent;
  }

  // Serves the sectors from here on that are all marked or all unmarked, and returns their length.
  private int ReadRun(Span<byte> target, long data, long within) {
    var sector = within / BochsImage.SectorSize;
    var isMarked = this.IsMarked(sector);
    var end = (sector + 1) * BochsImage.SectorSize;
    while (end < within + target.Length && this.IsMarked(end / BochsImage.SectorSize) == isMarked)
      end += BochsImage.SectorSize;

    target = target[..(int)Math.Min(target.Length, end - within)];
    var got = 0;
    if (isMarked && data + within < this._source.Length) {
      this._source.Position = data + within;
      got = this._source.ReadAtLeast(target, target.Length, throwOnEndOfStream: false);
    }
    // What a cut image lacks reads as zeros, too.
    target[got..].Clear();
    return target.Length;
  }

  private bool IsMarked(long sector) => (this._bitmap[sector / 8] >> (int)(sector % 8) & 1) != 0;

  /// <summary>Writes the whole guest disk to an empty file and leaves extents that are not allocated, or lost with the end of the image, as holes.</summary>
  public void CopyTo(FileStream target) {
    var buffer = new byte[(int)Math.Min(this._image.ExtentBytes, 1024 * 1024)];
    for (var start = 0L; start < this.Length; start += this._image.ExtentBytes) {
      if (this._image.PlaceOf(start / this._image.ExtentBytes) is not { } place || place.Bitmap >= this._source.Length)
        continue;
      this._position = target.Position = start;
      for (var left = Math.Min(this._image.ExtentBytes, this.Length - start); left > 0;) {
        var n = this.Read(buffer, 0, (int)Math.Min(buffer.Length, left));
        target.Write(buffer, 0, n);
        left -= n;
      }
    }
    target.SetLength(this.Length);
  }

  public override long Seek(long offset, SeekOrigin origin) {
    this._position = origin switch {
      SeekOrigin.Begin => offset,
      SeekOrigin.Current => this._position + offset,
      SeekOrigin.End => this.Length + offset,
      _ => throw new ArgumentOutOfRangeException(nameof(origin)),
    };
    return this._position;
  }

  public override void Flush() { }
  public override void SetLength(long value) => throw new NotSupportedException();
  public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
