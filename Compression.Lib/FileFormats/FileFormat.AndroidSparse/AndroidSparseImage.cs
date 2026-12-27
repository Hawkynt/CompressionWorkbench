using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace FileFormat.AndroidSparse;

/// <summary>
/// An Android sparse image as a map of its chunks. Only chunk headers and fill words are read on opening; the
/// expanded image is read through <see cref="OpenImage"/>.
/// </summary>
/// <remarks>
/// The checks are those of libsparse's <c>sparse_read.cpp</c>. Where libsparse gives up on a damaged chunk, the
/// chunks before it stay readable and <see cref="IsComplete"/> is false.
/// </remarks>
internal sealed class AndroidSparseImage {

  /// <summary>A run of the expanded image: data at <paramref name="Source"/> in the file, or <paramref name="Fill"/> repeated when that is negative.</summary>
  internal readonly record struct Extent(long Start, long Length, long Source, uint Fill) {
    public bool IsZero => this.Source < 0 && this.Fill == 0;
  }

  private readonly Stream _file;
  private readonly List<Extent> _extents = [];

  /// <summary>The file header.</summary>
  public AndroidSparseHeader Header { get; }

  /// <summary>Length of the expanded image, as far as it can be read.</summary>
  public long Length { get; private set; }

  /// <summary>Whether every chunk was sound and together they make the size the header states.</summary>
  public bool IsComplete { get; }

  /// <summary>Reads the chunk map of <paramref name="file"/>, which has to stay open while the image is used.</summary>
  /// <exception cref="InvalidDataException">The header is not one of a sparse image we know.</exception>
  public AndroidSparseImage(Stream file) {
    ArgumentNullException.ThrowIfNull(file);
    this._file = file;
    Span<byte> buffer = stackalloc byte[AndroidSparseConstants.FileHeaderSize];
    file.Position = 0;
    this.Header = AndroidSparseHeader.Parse(buffer[..file.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false)]);
    this.IsComplete = this.ReadChunks() && this.Length == this.Header.ExpandedLength;
  }

  private bool ReadChunks() {
    Span<byte> buffer = stackalloc byte[AndroidSparseConstants.ChunkHeaderSize];
    var blocksLeft = this.Header.TotalBlocks;
    long position = this.Header.FileHeaderSize;
    for (var chunk = 0u; chunk < this.Header.TotalChunks; ++chunk) {
      if (!TryRead(position, buffer))
        return false;
      var type = BinaryPrimitives.ReadUInt16LittleEndian(buffer);
      var blocks = BinaryPrimitives.ReadUInt32LittleEndian(buffer[4..]);
      var payload = BinaryPrimitives.ReadUInt32LittleEndian(buffer[8..]) - (long)this.Header.ChunkHeaderSize;
      position += this.Header.ChunkHeaderSize;
      if (payload < 0)
        return false;

      if (type is AndroidSparseConstants.ChunkTypeRaw or AndroidSparseConstants.ChunkTypeFill or AndroidSparseConstants.ChunkTypeDontCare) {
        if (blocks > blocksLeft)
          return false;
        blocksLeft -= blocks;
      }
      var length = blocks * (long)this.Header.BlockSize;
      switch (type) {
        case AndroidSparseConstants.ChunkTypeRaw:
          if (payload != length)
            return false;
          var available = Math.Clamp(this._file.Length - position, 0, length);
          this.Append(available, position, 0);
          if (available < length)
            return false;
          break;
        case AndroidSparseConstants.ChunkTypeFill:
          if (payload != sizeof(uint) || !TryRead(position, buffer[..sizeof(uint)]))
            return false;
          this.Append(length, -1, BinaryPrimitives.ReadUInt32LittleEndian(buffer));
          break;
        case AndroidSparseConstants.ChunkTypeDontCare:
          if (payload != 0)
            return false;
          this.Append(length, -1, 0);
          break;
        // A CRC32 chunk, or one of an unknown type, has no blocks.
      }
      position += payload;
    }
    return true;

    bool TryRead(long at, Span<byte> target) {
      if (at > this._file.Length - target.Length)
        return false;
      this._file.Position = at;
      this._file.ReadExactly(target);
      return true;
    }
  }

  private void Append(long length, long source, uint fill) {
    if (length == 0)
      return;
    this._extents.Add(new(this.Length, length, source, fill));
    this.Length += length;
  }

  /// <summary>A seekable view of the expanded image.</summary>
  public Stream OpenImage() => new AndroidSparseStream(this);

  /// <summary>Writes the expanded image to an empty seekable stream, leaving out runs of zeros so that a file system that can keeps them as holes.</summary>
  public void CopyTo(Stream target) {
    using var image = this.OpenImage();
    var buffer = new byte[1 << 20];
    foreach (var extent in this._extents) {
      if (extent.IsZero)
        continue;
      image.Position = target.Position = extent.Start;
      for (var left = extent.Length; left > 0;) {
        var count = (int)Math.Min(left, buffer.Length);
        image.ReadExactly(buffer, 0, count);
        target.Write(buffer, 0, count);
        left -= count;
      }
    }
    target.SetLength(this.Length);
  }

  /// <summary>Reads at <paramref name="position"/>, at most to the end of the chunk there; 0 at the end of the image.</summary>
  internal int Read(long position, Span<byte> buffer) {
    if (position >= this.Length || buffer.IsEmpty)
      return 0;
    int low = 0, high = this._extents.Count - 1;
    while (low < high) {
      var middle = (low + high + 1) / 2;
      if (this._extents[middle].Start <= position)
        low = middle;
      else
        high = middle - 1;
    }

    var extent = this._extents[low];
    var offset = position - extent.Start;
    buffer = buffer[..(int)Math.Min(buffer.Length, extent.Length - offset)];
    if (extent.Source >= 0) {
      this._file.Position = extent.Source + offset;
      return this._file.Read(buffer);
    }

    // A chunk starts on a multiple of 4, so the offset says which byte of the little-endian word comes first.
    Span<byte> word = stackalloc byte[sizeof(uint)];
    BinaryPrimitives.WriteUInt32LittleEndian(word, uint.RotateRight(extent.Fill, (int)(offset % sizeof(uint)) * 8));
    var words = MemoryMarshal.Cast<byte, uint>(buffer);
    words.Fill(MemoryMarshal.Read<uint>(word));
    var rest = buffer[(words.Length * sizeof(uint))..];
    word[..rest.Length].CopyTo(rest);
    return buffer.Length;
  }
}
