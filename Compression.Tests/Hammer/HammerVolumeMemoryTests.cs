using System.Buffers.Binary;
using System.Security.Cryptography;
using FileSystem.Hammer;

namespace Compression.Tests.Hammer;

/// <summary>
/// A HAMMER volume is a gigabyte at least, 512 MB of it preformatted UNDO records. Writing one
/// must not hold that area in memory, and must still lay down every record of it.
/// </summary>
[TestFixture]
[Category("Slow")]
public class HammerVolumeMemoryTests {

  private const int BigBlock = 8 * 1024 * 1024;
  private const int UndoArrayOffset = 904;
  private const int MaxUndoBigBlocks = 128;

  // The UNDO area of the minimum volume as the writer laid it down when the DragonFly kernel
  // mounted its images: 64 big-blocks of 512-byte DUMMY records, numbered from 0.
  private const string MinimumVolumeUndoSha256 = "8C458F594BBCF6FC00C16AE93DB9D55653B77A7CD5C0A63EC23A9FF54EB04D8E";

  [Test, Category("HappyPath")]
  public void GivenAMinimumVolume_WhenWritten_ThenTheUndoAreaIsNotHeldInMemory() {
    var writer = new HammerWriter();
    writer.AddFile("a.txt", "content"u8.ToArray());
    var path = Path.Combine(Path.GetTempPath(), "hammer_mem_" + Guid.NewGuid().ToString("N") + ".img");
    try {
      using var image = File.Create(path);
      var before = GC.GetAllocatedBytesForCurrentThread();
      writer.WriteTo(image);
      var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

      Assert.Multiple(() => {
        Assert.That(allocated, Is.LessThan(256L << 20));
        Assert.That(UndoSha256(image), Is.EqualTo(MinimumVolumeUndoSha256));
      });
    } finally {
      File.Delete(path);
    }
  }

  private static string UndoSha256(FileStream image) {
    var header = new byte[UndoArrayOffset + MaxUndoBigBlocks * 8];
    image.Position = 0;
    image.ReadExactly(header);
    var bufferStart = BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(24));

    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    var block = new byte[BigBlock];
    for (var i = 0; i < MaxUndoBigBlocks; ++i) {
      var zone2 = BinaryPrimitives.ReadUInt64LittleEndian(header.AsSpan(UndoArrayOffset + i * 8));
      if (zone2 == ulong.MaxValue) break;
      image.Position = bufferStart + (long)(zone2 & 0x000FFFFFFFFFFFFFUL);
      image.ReadExactly(block);
      hash.AppendData(block);
    }
    return Convert.ToHexString(hash.GetHashAndReset());
  }
}
