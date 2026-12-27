using Compression.Registry;

namespace Compression.Tests.Support;

/// <summary>
/// Writable copies of a probe image for tests that mutate it. A small image is copied into
/// memory; a large one (some volumes are a gigabyte at least) into a scratch file that is
/// deleted when the stream is closed, because several fixtures run at once and a CI runner
/// has 16 GB for all of them.
/// </summary>
internal static class ScratchImage {

  private const long MaxInMemoryBytes = 64L << 20;
  private const int ChunkBytes = 1 << 20;

  /// <summary>An empty scratch file for an operation that writes an image of unknown size.</summary>
  public static Stream Create() => RebuildVerb.CreateScratchStream();

  /// <summary>Copies the file at <paramref name="path"/>.</summary>
  public static Stream Load(string path) {
    using var source = File.OpenRead(path);
    return Copy(source);
  }

  /// <summary>Copies the whole of <paramref name="source"/>; the copy is positioned at 0.</summary>
  public static Stream Copy(Stream source) {
    var length = source.Length;
    Stream copy = length <= MaxInMemoryBytes ? new MemoryStream() : RebuildVerb.CreateScratchStream();
    copy.SetLength(length);
    source.Position = 0;
    var chunk = new byte[(int)Math.Min(ChunkBytes, length)];
    for (var position = 0L; position < length;) {
      var read = source.ReadAtLeast(chunk, chunk.Length, throwOnEndOfStream: false);
      if (read == 0) throw new EndOfStreamException();
      // Empty stretches stay holes, so a mostly empty volume costs little disk.
      if (chunk.AsSpan(0, read).ContainsAnyExcept((byte)0)) {
        copy.Position = position;
        copy.Write(chunk, 0, read);
      }
      position += read;
    }
    copy.Position = 0;
    return copy;
  }
}
