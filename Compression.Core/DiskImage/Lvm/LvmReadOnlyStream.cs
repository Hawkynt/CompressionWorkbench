namespace Compression.Core.DiskImage.Lvm;

/// <summary>
/// Base of the mapped volumes: a read-only seekable stream whose subclasses only say where the
/// bytes at one position come from.
/// </summary>
internal abstract class LvmReadOnlyStream(long length) : Stream {
  private long _position;

  /// <inheritdoc/>
  public override bool CanRead => true;
  /// <inheritdoc/>
  public override bool CanSeek => true;
  /// <inheritdoc/>
  public override bool CanWrite => false;
  /// <inheritdoc/>
  public override long Length => length;

  /// <inheritdoc/>
  public override long Position {
    get => this._position;
    set {
      ArgumentOutOfRangeException.ThrowIfNegative(value);
      this._position = value;
    }
  }

  /// <summary>
  /// Fills the start of <paramref name="buffer"/> from <paramref name="offset"/> and returns how
  /// many bytes one mapping covered: at least 1. The buffer never reaches past the length.
  /// </summary>
  protected abstract int ReadMapped(long offset, Span<byte> buffer);

  /// <summary>Reads a range of another stream in full; what lies past its end is a damaged volume.</summary>
  protected static void ReadExactly(Stream source, long offset, Span<byte> buffer) {
    source.Position = offset;
    source.ReadExactly(buffer);
  }

  /// <inheritdoc/>
  public override int Read(Span<byte> buffer) {
    var total = (int)Math.Clamp(length - this._position, 0, buffer.Length);
    for (var done = 0; done < total;) {
      var n = this.ReadMapped(this._position, buffer[done..total]);
      done += n;
      this._position += n;
    }
    return total;
  }

  /// <inheritdoc/>
  public override int Read(byte[] buffer, int offset, int count) {
    ArgumentNullException.ThrowIfNull(buffer);
    return this.Read(buffer.AsSpan(offset, count));
  }

  /// <inheritdoc/>
  public override long Seek(long offset, SeekOrigin origin) => this.Position = origin switch {
    SeekOrigin.Begin => offset,
    SeekOrigin.Current => this._position + offset,
    SeekOrigin.End => length + offset,
    _ => throw new ArgumentOutOfRangeException(nameof(origin)),
  };

  /// <inheritdoc/>
  public override void Flush() { }
  /// <inheritdoc/>
  public override void SetLength(long value) => throw new NotSupportedException("LVM2 volumes are read-only.");
  /// <inheritdoc/>
  public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException("LVM2 volumes are read-only.");
}

/// <summary>
/// Pieces of other streams laid end to end; a piece without a stream reads as zeros. Also what a
/// caller gets to hold for a volume with a single piece, so that nothing can be written through it.
/// </summary>
internal sealed class LvmConcatStream(IReadOnlyList<LvmPiece> pieces) : LvmReadOnlyStream(pieces.Count == 0 ? 0 : pieces[^1].End) {

  /// <inheritdoc/>
  protected override int ReadMapped(long offset, Span<byte> buffer) {
    int low = 0, high = pieces.Count - 1;
    while (low < high) {
      var middle = (low + high) / 2;
      if (offset < pieces[middle].End)
        high = middle;
      else
        low = middle + 1;
    }

    var piece = pieces[low];
    var count = (int)Math.Min(buffer.Length, piece.End - offset);
    if (piece.Source is { } source)
      ReadExactly(source, piece.SourceOffset + (offset - piece.Start), buffer[..count]);
    else
      buffer[..count].Clear();
    return count;
  }
}

/// <summary>One piece of a <see cref="LvmConcatStream"/>.</summary>
/// <param name="Start">Where the piece begins in the volume.</param>
/// <param name="Length">Its length in bytes, above 0.</param>
/// <param name="Source">The stream holding it, or null for zeros.</param>
/// <param name="SourceOffset">Where it begins in <paramref name="Source"/>.</param>
internal readonly record struct LvmPiece(long Start, long Length, Stream? Source, long SourceOffset) {
  /// <summary>First position behind the piece.</summary>
  public long End => this.Start + this.Length;
}
