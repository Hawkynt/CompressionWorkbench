using System.IO.Compression;
using System.Text;
using Compression.Registry;
using FileSystem.Tux3;

namespace Compression.Tests.Tux3;

/// <summary>
/// In-place edits read back by the reader: on volumes the writer made and on the volume the
/// linux-tux3 kernel filled, each edit a new delta in the log and nothing else overwritten but the
/// superblock. The kernel's own judgement is in <see cref="Tux3KernelOracleTests" />.
/// </summary>
[TestFixture]
public sealed class Tux3EditorTests {

  private static byte[] Random(int size, int seed) {
    var bytes = new byte[size];
    new Random(seed).NextBytes(bytes);
    return bytes;
  }

  internal static MemoryStream KernelVolume() {
    using var res = typeof(Tux3EditorTests).Assembly.GetManifestResourceStream("Tux3Vectors.kernel.img.gz")
      ?? throw new InvalidOperationException("kernel.img.gz not embedded");
    using var gz = new GZipStream(res, CompressionMode.Decompress);
    var ms = new MemoryStream();
    gz.CopyTo(ms);
    return ms;
  }

  private static MemoryStream WriterVolume() => new(Tux3WriterTests.EveryKind().Writer.Build());

  private static Dictionary<string, Tux3Entry> Entries(Stream image) {
    image.Position = 0;
    using var reader = new Tux3Reader(image);
    return reader.Entries.ToDictionary(static e => e.Name, StringComparer.Ordinal);
  }

  private static byte[] Read(Stream image, string name) {
    image.Position = 0;
    using var reader = new Tux3Reader(image);
    return reader.Extract(reader.Entries.Single(e => e.Name == name));
  }

  /// <summary>The edits every volume gets: an add of each size, a replace, a remove of a file and a directory, renames.</summary>
  internal static (Dictionary<string, byte[]> Added, string[] Removed, (string From, string To)[] Renamed) StandardEdit(Stream image, string replace,
      string removeFile, string removeDir, string renameFile, string renameDir) {
    var descriptor = new Tux3FormatDescriptor();
    var added = new Dictionary<string, byte[]>(StringComparer.Ordinal) {
      ["edited/empty"] = [],
      ["edited/small.txt"] = Encoding.ASCII.GetBytes("added in place\n"),
      ["edited/two-blocks.bin"] = Random(8_000, 1),
      ["edited/deeper/large.bin"] = Random(300_000, 2),
      ["edited/" + new string('n', 255)] = Random(10, 3),
      [replace] = Random(50_000, 4),
    };
    descriptor.Add(image, [.. added.Select(static p => ArchiveInputInfo.InMemory(p.Key, p.Value))]);
    descriptor.Remove(image, [removeFile, removeDir]);
    var renamed = new[] { (renameFile, "edited/renamed-file"), (renameDir, "edited/renamed-dir") };
    using var copy = new MemoryStream();
    descriptor.Rename(image, copy, [.. renamed.Select(static r => new ArchiveRename(r.Item1, r.Item2))]);
    image.SetLength(0);
    copy.Position = 0;
    copy.CopyTo(image);
    return (added, [removeFile, removeDir], renamed);
  }

  [Test, Category("HappyPath")]
  public void GivenAWriterVolume_WhenEditedInPlace_ThenEveryEditReadsBackAndTheRestIsUnchanged() {
    using var image = WriterVolume();
    var before = Entries(image);
    var beforeBytes = before.Where(static p => p.Value.Node!.IsFile).ToDictionary(static p => p.Key, p => Read(image, p.Key));
    var (added, removed, renamed) = StandardEdit(image, "sizes/f4096", "sizes/f1", "empty", "sizes/f100", "special");
    var after = Entries(image);
    Assert.Multiple(() => {
      foreach (var (name, data) in added) Assert.That(Read(image, name), Is.EqualTo(data), name);
      Assert.That(after.Keys.Where(k => k == "sizes/f1" || k.StartsWith("empty", StringComparison.Ordinal)), Is.Empty, "removed");
      Assert.That(after.ContainsKey("sizes/f100") || after.ContainsKey("special/fifo"), Is.False, "renamed away");
      Assert.That(Read(image, "edited/renamed-file"), Is.EqualTo(beforeBytes["sizes/f100"]));
      Assert.That(after["edited/renamed-dir/char"].Node!.Device, Is.EqualTo(1UL << 20 | 3));
      foreach (var (name, data) in beforeBytes)
        if (name is not ("sizes/f4096" or "sizes/f1" or "sizes/f100")) Assert.That(Read(image, name), Is.EqualTo(data), name + " untouched");
      Assert.That(removed.Concat(renamed.Select(static r => r.From)).Any(after.ContainsKey), Is.False);
    });
  }

  [Test, Category("HappyPath")]
  public void GivenTheKernelsVolume_WhenEditedInPlace_ThenEveryEditReadsBack() {
    using var image = KernelVolume();
    var before = Entries(image);
    var (added, _, _) = StandardEdit(image, "f_4097", "f_1", "dir/sub", "hard_100", "emptydir");
    var after = Entries(image);
    Assert.Multiple(() => {
      foreach (var (name, data) in added) Assert.That(Read(image, name), Is.EqualTo(data), name);
      Assert.That(after.ContainsKey("dir/sub/deeper/text.c"), Is.False);
      Assert.That(after["f_100"].Node!.Links, Is.EqualTo(2u), "the renamed hard link still counts");
      Assert.That(after["edited/renamed-file"].Node!.Inum, Is.EqualTo(after["f_100"].Node!.Inum));
      Assert.That(after.Count, Is.EqualTo(before.Count + added.Count - 1 /* replace */ + 2 /* edited, edited/deeper */ - 1 /* f_1 */ - 3 /* dir/sub tree */));
    });
  }

  [Test, Category("HappyPath")]
  public void GivenAVolume_WhenEditedTwice_ThenTheLogGrowsByOneDeltaEachTime() {
    using var image = WriterVolume();
    uint LogCount() {
      var super = new byte[0x80];
      image.Position = 4096;
      image.ReadExactly(super);
      return System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(super.AsSpan(0x60));
    }
    var start = LogCount();
    var descriptor = new Tux3FormatDescriptor();
    descriptor.Add(image, [ArchiveInputInfo.InMemory("one", [1])]);
    descriptor.Add(image, [ArchiveInputInfo.InMemory("two", [2])]);
    Assert.Multiple(() => {
      Assert.That(LogCount(), Is.EqualTo(start + 2));
      Assert.That(Read(image, "one"), Is.EqualTo(new byte[] { 1 }));
      Assert.That(Read(image, "two"), Is.EqualTo(new byte[] { 2 }));
    });
  }

  [Test, Category("HappyPath")]
  public void GivenManyAdditions_WhenEdited_ThenFullInodeLeavesSplit() {
    using var image = new MemoryStream(new Tux3Writer().Build());
    var descriptor = new Tux3FormatDescriptor();
    descriptor.Add(image, [.. Enumerable.Range(0, 600).Select(static i => ArchiveInputInfo.InMemory($"bulk/f{i:D3}", Encoding.ASCII.GetBytes($"{i}\n")))]);
    var entries = Entries(image);
    Assert.Multiple(() => {
      Assert.That(entries.Keys.Count(static k => k.StartsWith("bulk/", StringComparison.Ordinal)), Is.EqualTo(600));
      Assert.That(Read(image, "bulk/f599"), Is.EqualTo("599\n"u8.ToArray()));
    });
  }

  [Test, Category("ErrorHandling")]
  public void GivenInvalidEdits_WhenApplied_ThenTheyAreRefusedAndTheVolumeIsUnchanged() {
    using var image = WriterVolume();
    var original = image.ToArray();
    var descriptor = new Tux3FormatDescriptor();
    Assert.Multiple(() => {
      Assert.DoesNotThrow(() => descriptor.Remove(image, ["no/such/file", "sizes/no-such-file"]), "a name nothing has is passed over");
      Assert.Throws<InvalidDataException>(() => descriptor.Add(image, [ArchiveInputInfo.InMemory("sizes", [1])]), "a file over a directory");
      using var copy = new MemoryStream();
      Assert.Throws<IOException>(() => descriptor.Rename(image, copy, [new ArchiveRename("sizes/f1", "sizes/f100")]), "a taken name");
      Assert.That(image.ToArray(), Is.EqualTo(original));
    });
  }

  [Test, Category("Spec")]
  public void GivenTheDescriptor_ThenItAdvertisesInPlaceEditing() {
    var descriptor = new Tux3FormatDescriptor();
    Assert.Multiple(() => {
      Assert.That(descriptor.Capabilities.HasFlag(FormatCapabilities.CanModify), Is.True);
      Assert.That(descriptor, Is.InstanceOf<IArchiveModifiable>());
      Assert.That(descriptor, Is.InstanceOf<IArchiveRenamable>());
    });
  }
}
