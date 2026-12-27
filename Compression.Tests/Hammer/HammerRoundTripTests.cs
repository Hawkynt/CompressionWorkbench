using System.Text;
using Compression.Registry;
using FileSystem.Hammer;

namespace Compression.Tests.Hammer;

/// <summary>
/// Round-trips real file content through the HAMMER writer and reader:
/// <see cref="HammerWriter.AddFile"/> materialises regular files (inode + directory
/// entry + data records into the global B-Tree), and <see cref="HammerReader"/>
/// walks that B-Tree back to byte-exact names and contents.
/// </summary>
[TestFixture]
[Category("Slow")]
public class HammerRoundTripTests {

  // HAMMER's UNDO-FIFO floor forces a ~1 GB volume, so the image lives in a scratch file
  // (with holes) and is never read whole. The file goes when the stream is closed.
  private static FileStream WriteImage(params (string Name, byte[] Content)[] files) {
    var w = new HammerWriter { Label = "rt" };
    foreach (var (name, content) in files)
      w.AddFile(name, content);

    var image = RebuildVerb.CreateScratchStream();
    w.WriteTo(image);
    image.Position = 0;
    return image;
  }

  [Test, Category("HappyPath")]
  public void WriteThenRead_SingleSmallFile_RoundTripsExactBytes() {
    var content = "hello hammer\n"u8.ToArray();
    using var image = WriteImage(("hello.txt", content));

    var reader = HammerReader.Open(image);
    Assert.That(reader.Valid, Is.True);

    var files = reader.ReadFiles().ToDictionary(f => f.Path, f => f.Content);
    Assert.That(files.Keys, Does.Contain("hello.txt"));
    Assert.That(files["hello.txt"], Is.EqualTo(content));
  }

  [Test, Category("HappyPath")]
  public void WriteThenRead_MultipleFilesVariedSizes_AllRoundTrip() {
    var expected = new Dictionary<string, byte[]> {
      ["empty.bin"] = [],
      ["tiny"] = "x"u8.ToArray(),
      ["greeting.txt"] = "The quick brown fox jumps over the lazy dog.\n"u8.ToArray(),
      ["block.dat"] = Enumerable.Range(0, 200).Select(i => (byte)(i * 7)).ToArray(),
      ["bigger.dat"] = Enumerable.Range(0, 5000).Select(i => (byte)(i ^ (i >> 3))).ToArray(),
      // Spans multiple data records, exercising full 16 KB large-data blocks
      // (zone 10) plus a small-data tail (zone 11).
      ["multiblock.bin"] = Enumerable.Range(0, 40000).Select(i => (byte)(i * 37 + 11)).ToArray(),
    };

    using var image = WriteImage(expected.Select(kv => (kv.Key, kv.Value)).ToArray());
    var reader = HammerReader.Open(image);
    var files = reader.ReadFiles().ToDictionary(f => f.Path, f => f.Content);

    foreach (var (name, content) in expected) {
      Assert.That(files.Keys, Does.Contain(name), $"missing {name}");
      Assert.That(files[name], Is.EqualTo(content), $"content mismatch for {name}");
    }
  }

  [Test, Category("HappyPath")]
  public void WriteThenRead_BinaryPayload_PreservesEveryByteValue() {
    var content = new byte[256];
    for (var i = 0; i < 256; ++i)
      content[i] = (byte)i;
    using var image = WriteImage(("allbytes.bin", content));

    var reader = HammerReader.Open(image);
    var files = reader.ReadFiles().ToDictionary(f => f.Path, f => f.Content);
    Assert.That(files["allbytes.bin"], Is.EqualTo(content));
  }

  [Test, Category("HappyPath")]
  public void WrittenImage_StillHasValidVolumeHeaderAndRootInode() {
    using var image = WriteImage(("a.txt", "content a\n"u8.ToArray()));
    var header = new byte[64 * 1024];
    image.ReadExactly(header);
    var hdr = HammerVolumeOndisk.TryParse(header);
    Assert.That(hdr.Valid, Is.True);
    Assert.That(hdr.VolLabel, Is.EqualTo("rt"));
    // root inode + at least one file inode counted.
    Assert.That(hdr.Vol0StatInodes, Is.GreaterThanOrEqualTo(2));
  }

  private static string Hex(byte[] b) => Convert.ToHexString(b);
}
