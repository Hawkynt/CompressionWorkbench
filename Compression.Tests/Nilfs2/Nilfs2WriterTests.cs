#pragma warning disable CS1591
using System.Buffers.Binary;
using System.Text;
using Compression.Registry;
using FileSystem.Nilfs2;

namespace Compression.Tests.Nilfs2;

/// <summary>
/// Volumes of the NILFS2 writer, read back from their log by <see cref="Nilfs2Reader"/>. That Linux
/// mounts them, writes to them and cleans them is checked with <c>ReferenceVectors/generate-in-vm.sh</c>
/// and by the kernel mount tests.
/// </summary>
[TestFixture]
public class Nilfs2WriterTests {

  [Test, Category("HappyPath")]
  public void Build_HasValidSuperblock() {
    var w = new Nilfs2Writer();
    w.AddFile("a.txt", "alpha"u8.ToArray());
    var img = w.Build();

    // Magic 0x3434 at offset 1024+6 = 1030.
    Assert.That(BinaryPrimitives.ReadUInt16LittleEndian(img.AsSpan(1030, 2)), Is.EqualTo((ushort)0x3434));
    // rev_level == 2.
    Assert.That(BinaryPrimitives.ReadUInt32LittleEndian(img.AsSpan(1024, 4)), Is.EqualTo(2u));
    // s_dev_size matches actual image length.
    Assert.That(BinaryPrimitives.ReadUInt64LittleEndian(img.AsSpan(1024 + 0x20, 8)), Is.EqualTo((ulong)img.Length));
  }

  [Test, Category("HappyPath")]
  public void Build_StoresAFileOnce_AndNothingOutsideTheLog() {
    var content = new byte[5000];
    new Random(1).NextBytes(content);
    var w = new Nilfs2Writer();
    w.AddFile("x", content);
    var image = w.Build().AsSpan();

    var place = image.IndexOf(content.AsSpan(0, 64));
    Assert.That(place, Is.GreaterThan(0));
    Assert.That(image[(place + 1)..].IndexOf(content.AsSpan(0, 64)), Is.EqualTo(-1), "the file is there twice");
    Assert.That(image[2048..4096].ContainsAnyExcept((byte)0), Is.False, "what lies behind the superblock belongs to no log");
  }

  // Files of no, one and many blocks, maps in the inode and trees of up to three levels, in logs over many segments.
  [Test, Category("RoundTrip")]
  public void Build_RoundTrips([Values(1024, 2048, 4096, 8192, 65536)] int blockSize) {
    var files = new[] { 0, 1, blockSize, 6 * blockSize, 6 * blockSize + 1, 400_001, 5_000_000 }.Select((length, i) => {
      var content = new byte[length];
      new Random(i).NextBytes(content);
      return (Name: $"folder {i % 3}/größe {length}", Content: content);
    }).ToList();
    for (var i = 0; i < 400; ++i) files.Add(($"many/a-rather-long-file-name-number-{i}", [(byte)i]));
    var w = new Nilfs2Writer();
    foreach (var (name, content) in files) w.AddFile(name, content);
    w.AddDirectory("empty/inner");

    using var reader = new Nilfs2Reader(new MemoryStream(w.Build(blockSize)));
    reader.Verify();

    Assert.Multiple(() => {
      Assert.That(reader.Damage, Is.Null);
      Assert.That(reader.Entries.Count(e => e is { IsDirectory: false, IsSynthetic: false }), Is.EqualTo(files.Count));
      Assert.That(reader.Entries.Where(e => e.IsDirectory).Select(e => e.Name), Does.Contain("empty/inner"));
      foreach (var (name, content) in files)
        Assert.That(reader.Extract(reader.Entries.Single(e => e.Name == name)).AsSpan().SequenceEqual(content), name);
    });
  }

  [Test, Category("HappyPath")]
  public void Create_SingleFile_RoundTrips() {
    var d = new Nilfs2FormatDescriptor();
    var content = "Hello NILFS2!"u8.ToArray();

    var tmpDir = Path.Combine(Path.GetTempPath(), "nilfs2_w1_" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(tmpDir);
    try {
      var srcPath = Path.Combine(tmpDir, "hello.txt");
      File.WriteAllBytes(srcPath, content);

      using var output = new MemoryStream();
      d.Create(output, [new ArchiveInputInfo(srcPath, "hello.txt", false)], new FormatCreateOptions());

      using var read = new MemoryStream(output.ToArray());
      var names = d.List(read, null).Select(e => e.Name).ToHashSet();
      Assert.That(names, Does.Contain("FULL.nilfs2"));
      Assert.That(names, Does.Contain("metadata.ini"));
      Assert.That(names, Does.Contain("hello.txt"));

      var outDir = Path.Combine(tmpDir, "out");
      Directory.CreateDirectory(outDir);
      read.Position = 0;
      d.Extract(read, outDir, null, ["hello.txt"]);
      Assert.That(File.ReadAllBytes(Path.Combine(outDir, "hello.txt")), Is.EqualTo(content));
    } finally {
      try { Directory.Delete(tmpDir, recursive: true); } catch { /* ignore */ }
    }
  }

  [Test, Category("HappyPath")]
  public void Create_MultipleFiles_AllRoundTrip() {
    var d = new Nilfs2FormatDescriptor();
    var tmpDir = Path.Combine(Path.GetTempPath(), "nilfs2_w2_" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(tmpDir);
    try {
      var files = new Dictionary<string, byte[]> {
        ["alpha.txt"] = Encoding.UTF8.GetBytes("alpha"),
        ["beta.bin"] = [0x00, 0x01, 0x02, 0xFE, 0xFF],
        ["docs/intro.md"] = Encoding.UTF8.GetBytes("# Intro\n"),
      };

      var inputs = new List<ArchiveInputInfo>();
      foreach (var (name, data) in files) {
        var p = Path.Combine(tmpDir, name.Replace('/', '_'));
        File.WriteAllBytes(p, data);
        inputs.Add(new ArchiveInputInfo(p, name, false));
      }

      using var output = new MemoryStream();
      d.Create(output, inputs, new FormatCreateOptions());

      var outDir = Path.Combine(tmpDir, "out");
      Directory.CreateDirectory(outDir);
      output.Position = 0;
      d.Extract(output, outDir, null, null);

      foreach (var (name, expected) in files) {
        var p = Path.Combine(outDir, name.Replace('/', Path.DirectorySeparatorChar));
        Assert.That(File.Exists(p), Is.True, $"{name} missing");
        Assert.That(File.ReadAllBytes(p), Is.EqualTo(expected), $"{name} content mismatch");
      }
    } finally {
      try { Directory.Delete(tmpDir, recursive: true); } catch { /* ignore */ }
    }
  }

  [Test, Category("HappyPath")]
  public void Create_EmptyFileList_StillValidSuperblock() {
    var d = new Nilfs2FormatDescriptor();
    using var output = new MemoryStream();
    d.Create(output, [], new FormatCreateOptions());
    var img = output.ToArray();

    Assert.That(img.Length, Is.GreaterThanOrEqualTo(64 * 1024));
    Assert.That(BinaryPrimitives.ReadUInt16LittleEndian(img.AsSpan(1030, 2)), Is.EqualTo((ushort)0x3434));

    // Reader should still produce the surface triage entries.
    using var read = new MemoryStream(img);
    var names = d.List(read, null).Select(e => e.Name).ToHashSet();
    Assert.That(names, Does.Contain("FULL.nilfs2"));
    Assert.That(names, Does.Contain("metadata.ini"));
    Assert.That(names, Does.Contain("superblock.bin"));
  }

  [Test, Category("ErrorHandling")]
  public void Build_RejectsBadBlockSize() {
    var w = new Nilfs2Writer();
    Assert.Throws<ArgumentException>(() => w.Build(blockSize: 1234));
    Assert.Throws<ArgumentException>(() => w.Build(blockSize: 512));
    Assert.Throws<ArgumentException>(() => w.Build(blockSize: 131072));
  }

  [Test, Category("HappyPath")]
  public void Build_HonorsVolumeLabel() {
    var w = new Nilfs2Writer();
    w.AddFile("x", new byte[] { 1 });
    var img = w.Build(volumeLabel: "TEST_VOL");
    // s_volume_name lives at superblock+0xA8 (verified byte-for-byte against
    // mkfs.nilfs2 output); the earlier +0x80 was a non-spec offset.
    var label = Encoding.ASCII.GetString(img.AsSpan(1024 + 0xA8, 8));
    Assert.That(label, Is.EqualTo("TEST_VOL"));
  }
}
