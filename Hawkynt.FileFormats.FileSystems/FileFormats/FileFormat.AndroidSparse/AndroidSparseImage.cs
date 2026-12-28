using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Compression.Core.Checksums;
using Compression.Core.DiskImage;

namespace FileFormat.AndroidSparse;

/// <summary>
/// An Android sparse image as a map of its chunks. Only chunk headers and fill words are read on opening; the
/// expanded image is read through <see cref="OpenImage"/>.
/// </summary>
/// <remarks>
/// The checks are those of libsparse's <c>sparse_read.cpp</c>. Where libsparse gives up on a damaged chunk, the
/// chunks before it stay readable and <see cref="Damage"/> says what is wrong.
/// </remarks>
internal sealed class AndroidSparseImage {

  /// <summary>A run of the expanded image: data at <paramref name="Source"/> in the file, or <paramref name="Fill"/> repeated when that is negative.</summary>
  /// <param name="IsHole">Whether the image leaves the contents open (DONT_CARE); they read as zeros.</param>
  internal readonly record struct Extent(long Start, long Length, long Source, uint Fill, bool IsHole) {
    public bool IsZero => this.Source < 0 && this.Fill == 0;
  }

  private readonly Stream _file;
  private readonly List<Extent> _extents = [];

  /// <summary>The CRC32 chunks: the CRC-32 stated for the first <c>Extents</c> extents.</summary>
  private readonly List<(int Extents, uint Crc)> _checksums = [];

  /// <summary>The file header.</summary>
  public AndroidSparseHeader Header { get; }

  /// <summary>Length of the expanded image, as far as it can be read.</summary>
  public long Length { get; private set; }

  /// <summary>What is wrong, or null when every chunk is sound and together they make the size the header states.</summary>
  public string? Damage { get; }

  /// <summary>Reads the chunk map of <paramref name="file"/>, which has to stay open while the image is used.</summary>
  /// <exception cref="InvalidDataException">The header is not one of a sparse image.</exception>
  /// <exception cref="NotSupportedException">The image is of a major version we do not know.</exception>
  public AndroidSparseImage(Stream file) {
    ArgumentNullException.ThrowIfNull(file);
    this._file = file;
    Span<byte> buffer = stackalloc byte[AndroidSparseConstants.FileHeaderSize];
    file.Position = 0;
    this.Header = AndroidSparseHeader.Parse(buffer[..file.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false)]);
    this.Damage = this.ReadChunks()
      ?? (this.Length == this.Header.ExpandedLength ? null : $"its chunks make {this.Length} bytes, its header states {this.Header.ExpandedLength}");
  }

  /// <summary>Reads chunks up to the first damaged one, and says what is wrong with that.</summary>
  private string? ReadChunks() {
    Span<byte> buffer = stackalloc byte[AndroidSparseConstants.ChunkHeaderSize];
    var blocksLeft = this.Header.TotalBlocks;
    long position = this.Header.FileHeaderSize;
    for (var chunk = 0u; chunk < this.Header.TotalChunks; ++chunk) {
      if (!TryRead(position, buffer))
        return CutShort(chunk);
      var type = BinaryPrimitives.ReadUInt16LittleEndian(buffer);
      var blocks = BinaryPrimitives.ReadUInt32LittleEndian(buffer[4..]);
      var payload = BinaryPrimitives.ReadUInt32LittleEndian(buffer[8..]) - (long)this.Header.ChunkHeaderSize;
      position += this.Header.ChunkHeaderSize;
      if (payload < 0)
        return WrongSize(chunk);

      if (type is AndroidSparseConstants.ChunkTypeRaw or AndroidSparseConstants.ChunkTypeFill or AndroidSparseConstants.ChunkTypeDontCare) {
        if (blocks > blocksLeft)
          return $"chunk {chunk} goes beyond the size the header states";
        blocksLeft -= blocks;
      }
      var length = blocks * (long)this.Header.BlockSize;
      switch (type) {
        case AndroidSparseConstants.ChunkTypeRaw:
          if (payload != length)
            return WrongSize(chunk);
          var available = Math.Clamp(this._file.Length - position, 0, length);
          this.Append(available, position, 0);
          if (available < length)
            return CutShort(chunk);
          break;
        case AndroidSparseConstants.ChunkTypeFill:
          if (payload != sizeof(uint))
            return WrongSize(chunk);
          if (!TryRead(position, buffer[..sizeof(uint)]))
            return CutShort(chunk);
          this.Append(length, -1, BinaryPrimitives.ReadUInt32LittleEndian(buffer));
          break;
        case AndroidSparseConstants.ChunkTypeDontCare:
          if (payload != 0)
            return WrongSize(chunk);
          this.Append(length, -1, 0, isHole: true);
          break;
        case AndroidSparseConstants.ChunkTypeCrc32:
          if (payload != sizeof(uint))
            return WrongSize(chunk);
          if (!TryRead(position, buffer[..sizeof(uint)]))
            return CutShort(chunk);
          this._checksums.Add((this._extents.Count, BinaryPrimitives.ReadUInt32LittleEndian(buffer)));
          break;
        // A chunk of an unknown type has no blocks.
      }
      position += payload;
    }
    return null;

    static string CutShort(uint chunk) => $"the file ends in chunk {chunk}";
    static string WrongSize(uint chunk) => $"chunk {chunk} has an impossible size";

    bool TryRead(long at, Span<byte> target) {
      if (at > this._file.Length - target.Length)
        return false;
      this._file.Position = at;
      this._file.ReadExactly(target);
      return true;
    }
  }

  private void Append(long length, long source, uint fill, bool isHole = false) {
    if (length == 0)
      return;
    this._extents.Add(new(this.Length, length, source, fill, isHole));
    this.Length += length;
  }

  /// <summary>A seekable view of the expanded image.</summary>
  public Stream OpenImage() => new AndroidSparseStream(this);

  /// <summary>The expanded image of a file that is a sparse image, read in place; null when the file is not one.</summary>
  /// <exception cref="InvalidDataException">The sparse image is damaged, or a CRC32 chunk contradicts its contents.</exception>
  /// <exception cref="NotSupportedException">The sparse image is of a major version we do not know.</exception>
  public static FilePayload? TryExpand(FilePayload file) {
    if (!IsSparse(file))
      return null;
    using var stream = OpenSeekable(file);
    var image = new AndroidSparseImage(stream);
    if (image.Damage is { } damage)
      throw new InvalidDataException($"Android sparse: the image is damaged: {damage}.");
    if (image._checksums.Count > 0 && !image.CopyTo(Stream.Null))
      throw new InvalidDataException("Android sparse: the contents do not match the image's CRC-32.");
    return FilePayload.FromStream(image.Length, () => {
      var source = OpenSeekable(file);
      try {
        return new AndroidSparseStream(new(source), source);
      } catch {
        source.Dispose();
        throw;
      }
    });
  }

  private static bool IsSparse(FilePayload file) {
    Span<byte> magic = stackalloc byte[sizeof(uint)];
    if (file.Size < magic.Length)
      return false;
    using var stream = file.Open();
    stream.ReadExactly(magic);
    return BinaryPrimitives.ReadUInt32LittleEndian(magic) == AndroidSparseConstants.Magic;
  }

  private static Stream OpenSeekable(FilePayload file) {
    var stream = file.Open();
    if (stream.CanSeek)
      return stream;
    using (stream)
      return AndroidSparseWriter.Spool(stream);
  }

  /// <summary>Writes the expanded image to an empty seekable stream, leaving out runs of zeros so that a file system that can keeps them as holes.</summary>
  /// <returns>Whether the contents agree with every CRC32 chunk before the end or the damage; the image is written whole in any case.</returns>
  /// <remarks>
  /// libsparse has two rules. Its reader follows <c>sparse_format.h</c>: the CRC is that of the expanded image, holes
  /// as zeros. Its writer leaves holes out and counts one block of each FILL chunk. Either is right.
  /// </remarks>
  public bool CopyTo(Stream target) {
    using var image = this.OpenImage();
    var buffer = new byte[1 << 20];
    var crc = this._checksums.Count > 0 ? new Crc32() : null;
    CrcPart expanded = CrcPart.Empty, written = CrcPart.Empty;
    Span<byte> bytes = stackalloc byte[sizeof(uint)];
    var sound = true;
    var next = 0;
    for (var index = 0; ; ++index) {
      for (; next < this._checksums.Count && this._checksums[next].Extents == index; ++next)
        sound &= this._checksums[next].Crc == expanded.Crc || this._checksums[next].Crc == written.Crc;
      if (index == this._extents.Count)
        break;

      var extent = this._extents[index];
      crc?.Reset();
      if (!extent.IsZero) {
        image.Position = target.Position = extent.Start;
        for (var left = extent.Length; left > 0;) {
          var count = (int)Math.Min(left, buffer.Length);
          image.ReadExactly(buffer, 0, count);
          target.Write(buffer, 0, count);
          if (extent.Source >= 0)
            crc?.Update(buffer.AsSpan(0, count));
          left -= count;
        }
      }
      if (crc is null)
        continue;

      if (extent.Source >= 0) {
        var data = CrcPart.Of(crc.Value, extent.Length);
        expanded += data;
        written += data;
      } else {
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, extent.Fill);
        var word = CrcPart.Of(Crc32.Compute(bytes), bytes.Length);
        expanded += word.Repeat(extent.Length / bytes.Length);
        if (!extent.IsHole)
          written += word.Repeat(this.Header.BlockSize / bytes.Length);
      }
    }
    target.SetLength(this.Length);
    return sound;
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
