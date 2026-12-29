namespace FileFormat.ParallelsHdd;

/// <summary>
/// Read-only, seekable view of the guest disk reconstructed from a Parallels
/// expanding image (<c>.hds</c>). Clusters are resolved lazily through the BAT on
/// each read — no full flat copy of the disk is materialised in memory, so the
/// view is not bounded by the 2 GiB <see cref="Array"/> limit and can back an
/// arbitrarily large guest disk. Unallocated clusters (BAT entry 0) read back as
/// zero.
/// </summary>
internal sealed class ParallelsGuestDiskStream : Stream {
  private readonly Stream _source;
  private readonly ParallelsImage _image;
  private long _position;

  /// <summary>
  /// Builds a lazy guest-disk stream over <paramref name="source"/>, which stays open on dispose.
  /// </summary>
  public ParallelsGuestDiskStream(Stream source, ParallelsImage image) {
    ArgumentNullException.ThrowIfNull(source);
    ArgumentNullException.ThrowIfNull(image);
    if (!source.CanSeek) throw new ArgumentException("Underlying stream must be seekable.", nameof(source));
    this._source = source;
    this._image = image;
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
      var (cluster, within) = Math.DivRem(this._position, this._image.ClusterLength);
      var chunk = (int)Math.Min(remaining - produced, this._image.ClusterLength - within);
      var target = buffer.AsSpan(offset + produced, chunk);

      // An unallocated cluster reads as zeros, and so does what a cut image lacks.
      var start = this._image.OffsetOf(cluster);
      var got = 0;
      if (start != 0 && start + within < this._source.Length) {
        this._source.Position = start + within;
        got = this._source.ReadAtLeast(target, chunk, throwOnEndOfStream: false);
      }
      target[got..].Clear();

      produced += chunk;
      this._position += chunk;
    }
    return produced;
  }

  /// <summary>Writes the whole guest disk to an empty file and leaves unallocated clusters as holes.</summary>
  public void CopyTo(FileStream target) {
    var buffer = new byte[(int)Math.Min(this._image.ClusterLength, 1024 * 1024)];
    var (clusters, rest) = Math.DivRem(this.Length, this._image.ClusterLength);
    if (rest != 0)
      ++clusters;
    for (var cluster = 0L; cluster < clusters; ++cluster) {
      if (this._image.OffsetOf(cluster) == 0)
        continue;
      this._position = cluster * this._image.ClusterLength;
      target.Position = this._position;
      for (var left = Math.Min(this._image.ClusterLength, this.Length - this._position); left > 0;) {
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
