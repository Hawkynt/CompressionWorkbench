using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Compression.Core.DiskImage;

namespace FileFormat.AndroidSparse;

/// <summary>Packs a raw image as AOSP's <c>img2simg</c> does, byte for byte.</summary>
/// <remarks>
/// A block that repeats one 32-bit word becomes part of a FILL chunk, zeros included: a DONT_CARE chunk would leave
/// the old contents of a flashed partition in place. Everything else is RAW, and so is a partial last block, padded
/// with zeros. No chunk covers more than 64 MiB.
/// </remarks>
internal static class AndroidSparseWriter {

  /// <summary>Consecutive blocks of one chunk: <paramref name="Fill"/> repeated, or data when it is null.</summary>
  private readonly record struct Run(uint? Fill, uint Blocks);

  /// <summary>
  /// Reads <paramref name="raw"/> twice, first for the chunk list the header counts, then for the data. It is opened
  /// once; a stream that cannot seek goes through a temporary file.
  /// </summary>
  /// <exception cref="ArgumentException">The block size is not a multiple of 4 up to 64 MiB, or the image has more blocks than the format can count.</exception>
  /// <exception cref="EndOfStreamException">The input is shorter than its stated size.</exception>
  public static void Write(Stream output, FilePayload raw, uint blockSize) {
    ArgumentNullException.ThrowIfNull(output);
    if (blockSize is 0 or > AndroidSparseConstants.MaxChunkData || blockSize % sizeof(uint) != 0)
      throw new ArgumentException($"Android sparse: a block size of {blockSize} is not a multiple of 4 up to 64 MiB.", nameof(blockSize));
    var totalBlocks = raw.Size / blockSize + (raw.Size % blockSize == 0 ? 0 : 1);
    if (totalBlocks > uint.MaxValue)
      throw new ArgumentException($"Android sparse: {raw.Size:N0} bytes are more than 2^32 - 1 blocks of {blockSize}.", nameof(raw));

    var buffer = new byte[Math.Max(blockSize, (1 << 20) / blockSize * blockSize)];
    using var opened = raw.Open();
    using var spool = opened.CanSeek ? null : Spool(opened);
    var source = spool ?? opened;
    var start = source.Position;
    var runs = FindRuns(source, raw.Size, blockSize, buffer);
    source.Position = start;

    Span<byte> header = stackalloc byte[AndroidSparseConstants.FileHeaderSize];
    new AndroidSparseHeader(AndroidSparseConstants.Magic, AndroidSparseConstants.MajorVersion, AndroidSparseConstants.MinorVersion,
      AndroidSparseConstants.FileHeaderSize, AndroidSparseConstants.ChunkHeaderSize, blockSize, (uint)totalBlocks, (uint)runs.Count, 0).Write(header);
    output.Write(header);

    Span<byte> chunk = stackalloc byte[AndroidSparseConstants.ChunkHeaderSize + sizeof(uint)];
    chunk.Clear();
    var left = raw.Size;
    foreach (var run in runs) {
      var length = run.Blocks * (long)blockSize;
      BinaryPrimitives.WriteUInt16LittleEndian(chunk, run.Fill is null ? AndroidSparseConstants.ChunkTypeRaw : AndroidSparseConstants.ChunkTypeFill);
      BinaryPrimitives.WriteUInt32LittleEndian(chunk[4..], run.Blocks);
      BinaryPrimitives.WriteUInt32LittleEndian(chunk[8..], (uint)(AndroidSparseConstants.ChunkHeaderSize + (run.Fill is null ? length : sizeof(uint))));
      BinaryPrimitives.WriteUInt32LittleEndian(chunk[12..], run.Fill ?? 0);
      output.Write(run.Fill is null ? chunk[..AndroidSparseConstants.ChunkHeaderSize] : chunk);

      if (run.Fill is not null) {
        source.Position += length;
        left -= length;
        continue;
      }
      while (length > 0) {
        var part = buffer.AsSpan(0, (int)Math.Min(length, buffer.Length));
        var stored = (int)Math.Min(part.Length, left);
        source.ReadExactly(part[..stored]);
        part[stored..].Clear();
        output.Write(part);
        length -= part.Length;
        left -= stored;
      }
    }
  }

  /// <summary>Copies a stream that cannot seek to a temporary file, which goes when it is closed.</summary>
  internal static FileStream Spool(Stream source) {
    var result = new FileStream(Path.Combine(Path.GetTempPath(), $"cwb-simg-{Guid.NewGuid():N}.tmp"),
      FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1 << 16, FileOptions.DeleteOnClose);
    try {
      source.CopyTo(result);
      result.Position = 0;
      return result;
    } catch {
      result.Dispose();
      throw;
    }
  }

  private static List<Run> FindRuns(Stream source, long size, uint blockSize, byte[] buffer) {
    var runs = new List<Run>();
    var maxBlocks = AndroidSparseConstants.MaxChunkData / blockSize;
    for (var left = size; left > 0;) {
      var part = buffer.AsSpan(0, (int)Math.Min(left, buffer.Length));
      source.ReadExactly(part);
      left -= part.Length;
      for (; part.Length > 0; part = part[(int)Math.Min(blockSize, part.Length)..]) {
        uint? fill = null;
        if (part.Length >= blockSize) {
          var words = MemoryMarshal.Cast<byte, uint>(part[..(int)blockSize]);
          if (!words.ContainsAnyExcept(words[0]))
            fill = BinaryPrimitives.ReadUInt32LittleEndian(part);
        }
        if (runs.Count > 0 && runs[^1] is var last && last.Fill == fill && last.Blocks < maxBlocks)
          runs[^1] = last with { Blocks = last.Blocks + 1 };
        else
          runs.Add(new(fill, 1));
      }
    }
    return runs;
  }
}
