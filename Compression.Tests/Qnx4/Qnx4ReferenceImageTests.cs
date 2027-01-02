using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Compression.Lib;
using Compression.Registry;
using FileSystem.Qnx4;

namespace Compression.Tests.Qnx4;

/// <summary>
/// Volumes that QNX made, and one of an earlier version of this library, whole, changed and damaged; see
/// <c>ReferenceVectors/README.md</c>.
/// </summary>
[TestFixture]
public sealed class Qnx4ReferenceImageTests {
  private static readonly string[] Volumes = ["qnx65", "qnx65-names"];
  private static readonly string[] AllVolumes = [.. Volumes, "earlier"];

  private static readonly Qnx4FormatDescriptor Format = new();

  // ── whole volumes ──────────────────────────────────────────────────────

  [TestCaseSource(nameof(AllVolumes))]
  public void EveryEntry_IsReadAsQnxReadsIt(string name)
    => Assert.Multiple(() => {
      AssertTree(Image(name), Tree(name));
      Assert.That(Compression.Lib.FormatDetector.DetectByMagic(Image(name)).ToString(), Is.EqualTo("Qnx4"));
    });

  // ── changes ────────────────────────────────────────────────────────────

  [TestCaseSource(nameof(AllVolumes))]
  public void AddingFiles_KeepsEverythingElse(string name) {
    using var image = Stream(Image(name));
    var content = new byte[150_000];
    new Random(1).NextBytes(content);
    var tree = Tree(name);

    Format.Add(image, [
      ArchiveInputInfo.InMemory("added/to/big.bin", content), ArchiveInputInfo.InMemory("short.txt", "other"u8.ToArray()),
      ArchiveInputInfo.InMemory("a name that is longer than an inode holds", [1]),
    ]);

    tree["added"] = tree["added/to"] = "dir 0";
    tree["added/to/big.bin"] = Hash(content);
    tree["short.txt"] = Hash("other"u8.ToArray());
    tree["a name that is longer than an inode holds"] = Hash([1]);
    AssertTree(image.ToArray(), tree);
  }

  [Test]
  public void RemovingNames_KeepsFilesThatHaveAnother() {
    using var image = Stream(Image("qnx65"));
    var tree = Tree("qnx65");
    string[] names = ["noise.bin", "link", "p1", "empty", "many/file-nr-1", "seventeen-letters"];

    Format.Remove(image, names);

    foreach (var name in names) Assert.That(tree.Remove(name), name);
    AssertTree(image.ToArray(), tree);
  }

  /// <summary>QNX takes a record of nothing but zeros for the end of a folder, and does not find the files behind it.</summary>
  [Test]
  public void RemovedNames_DoNotHideTheOnesBehindThem([Values] bool wiped) {
    using var image = Stream(Image("qnx65"));

    Format.Remove(image, [.. Enumerable.Range(0, 119).Where(i => i is not (7 or (>= 20 and < 30))).Select(i => $"many/file-nr-{i}")]);
    if (wiped) Format.WipeUnusedSpace(image);

    var after = image.ToArray();
    var last = after.AsSpan().IndexOf("file-nr-119\0"u8);
    Assert.That(last, Is.GreaterThan(0));
    for (var at = last / 512 * 512; at < last; at += 64)
      Assert.That(after.AsSpan(at, 64).ContainsAnyExcept((byte)0), $"the record at {at} is empty");
    Assert.That(after.AsSpan().IndexOf("file-nr-118"u8), Is.EqualTo(-1), "the name is still there");
  }

  [Test]
  public void AnEmptyRecordBeforeTheEndOfAFolder_IsDamage() {
    var image = Image("qnx65");
    image.AsSpan(image.AsSpan().IndexOf("file-nr-20\0"u8), 64).Clear();

    AssertRefused(image, i => Format.WipeUnusedSpace(i));
  }

  [Test]
  public void DefragmentingAVolume_MovesBlocks_AndNothingElse(
      [ValueSource(nameof(AllVolumes))] string name, [Values(DefragMode.ConsolidateAtStart, DefragMode.ConsolidateAtEnd)] DefragMode mode) {
    using var image = Stream(Image(name));

    Format.Defragment(image, new DefragOptions { Mode = mode });

    AssertTree(image.ToArray(), Tree(name));
    if (name == "qnx65") Assert.That((ExtentsOf(Image(name), "p1"), ExtentsOf(image.ToArray(), "p1")), Is.EqualTo((70, 1)));
  }

  [TestCaseSource(nameof(AllVolumes))]
  public void WipingUnusedSpace_ClearsOnlyThat(string name) {
    using var image = Stream(Image(name));
    var free = Format.EnumerateExtents(image).LastOrDefault(e => e.Kind == DefragBlockKind.Free);
    var remnant = "FORENSIC REMNANT"u8.ToArray();
    if (free != null) {
      image.Position = free.Offset + free.Length - remnant.Length;
      image.Write(remnant);
    }

    Format.WipeUnusedSpace(image);

    var after = image.ToArray();
    AssertTree(after, Tree(name));
    Assert.That(after.AsSpan().IndexOf(remnant), Is.EqualTo(-1), "the remnant is still there");
    Assert.That(after.AsSpan().IndexOf("file-nr-29"u8), Is.EqualTo(-1), "the name of a deleted file is still there");
    Assert.That(Format.WipeUnusedSpace(image), Is.Zero, "a second time there is nothing left to clear");
  }

  [Test]
  public void AnyChangeToAnEarlierVolume_LaysItOutAsQnxWantsIt([Values("add", "wipe", "defragment")] string change) {
    using var image = Stream(Image("earlier"));

    switch (change) {
      case "add": Format.Add(image, [ArchiveInputInfo.InMemory("new", [1])]); break;
      case "wipe": Format.WipeUnusedSpace(image); break;
      default: Format.Defragment(image); break;
    }

    var after = image.ToArray();
    Assert.That(after.AsSpan(3 * 512, 8).SequenceEqual(".\0I\x03QNX\0"u8), "the root folder has to follow the bitmap, and to begin with '.'");
    Assert.That(BinaryPrimitives.ReadUInt32LittleEndian(after.AsSpan(512 + 0x10)) % 512, Is.Zero, "length of the root folder");
  }

  [Test]
  public void AFullVolume_GrowsAsFarAsItsBitmapReaches_ThenRefuses() {
    using var image = Stream(Image("qnx65-names"));
    var tree = Tree("qnx65-names");

    Format.Add(image, [ArchiveInputInfo.InMemory("big", new byte[1_200_000])]);

    tree["big"] = Hash(new byte[1_200_000]);
    Assert.That(image.Length, Is.GreaterThan(1_474_560).And.LessThanOrEqualTo(4096 * 512));
    AssertTree(image.ToArray(), tree);
    AssertRefused(image.ToArray(), i => Format.Add(i, [ArchiveInputInfo.InMemory("bigger", new byte[2_000_000])]));
  }

  [Test]
  public void AVolumeOfThisLibrary_GrowsBeyondItsBitmap() {
    using var image = new MemoryStream();
    var content = new byte[2_500_000];
    new Random(2).NextBytes(content);
    Format.Create(image, [ArchiveInputInfo.InMemory("folder/first", [1, 2, 3])], new());

    Format.Add(image, [ArchiveInputInfo.InMemory("big", content)]);

    AssertTree(image.ToArray(), new() { ["folder"] = "dir 0", ["folder/first"] = Hash([1, 2, 3]), ["big"] = Hash(content) });
  }

  // ── damaged volumes ────────────────────────────────────────────────────

  [Test]
  public void ADamagedExtentBlock_CostsOnlyItsFile_AndForbidsChanges() {
    var image = Image("qnx65");
    image[image.AsSpan().IndexOf("IamXblk"u8)] ^= 1;
    using var reader = new Qnx4Reader(new MemoryStream(image));
    var tree = Tree("qnx65");

    var bad = new List<string>();
    foreach (var entry in reader.Entries.Where(e => !e.IsDirectory))
      try {
        Assert.That(Describe(entry, reader.Extract(entry), tree), Is.EqualTo(tree[entry.Name]), entry.Name);
      } catch (InvalidDataException) {
        bad.Add(entry.Name);
      }

    Assert.That(bad, Has.Count.LessThanOrEqualTo(1));
    Assert.Multiple(() => {
      AssertRefused(image, i => Format.WipeUnusedSpace(i));
      AssertRefused(image, i => Format.Defragment(i));
      AssertRefused(image, i => Format.Add(i, [ArchiveInputInfo.InMemory("new", [1])]));
      AssertRefused(image, i => Format.Remove(i, ["short.txt"]));
    });
  }

  [Test]
  public void TwoFilesWithTheSameBlock_AreDamaged() {
    var image = Image("qnx65");
    var (first, second) = (image.AsSpan().IndexOf("file-nr-10\0"u8), image.AsSpan().IndexOf("file-nr-11\0"u8));
    image.AsSpan(first + 0x14, 4).CopyTo(image.AsSpan(second + 0x14));
    using var reader = new Qnx4Reader(new MemoryStream(image));

    Assert.Multiple(() => {
      foreach (var name in new[] { "many/file-nr-10", "many/file-nr-11" })
        Assert.Throws<InvalidDataException>(() => reader.Extract(reader.Entries.Single(e => e.Name == name)), name);
      AssertRefused(image, i => Format.Remove(i, ["many/file-nr-10"]));
    });
  }

  [Test]
  public void TheNamesOfTheFileSystem_CannotBeTaken([Values(".bitmap", ".inodes", ".longfilenames", ".boot", ".altboot")] string name)
    => Assert.Multiple(() => {
      AssertRefused(Image("qnx65"), i => Format.Add(i, [ArchiveInputInfo.InMemory(name, [1])]));
      AssertRefused(Image("qnx65"), i => Format.Remove(i, [name]));
    });

  // ── helpers ────────────────────────────────────────────────────────────

  private static MemoryStream Stream(byte[] content) {
    var stream = new MemoryStream();
    stream.Write(content);
    return stream;
  }

  private static void AssertRefused(byte[] before, Action<Stream> change) {
    using var image = Stream(before);

    var error = Assert.Throws<NotSupportedException>(() => change(image));

    Assert.That(error?.Message, Does.Contain("left unchanged"));
    Assert.That(image.ToArray().AsSpan().SequenceEqual(before), "the image has changed");
  }

  private static int ExtentsOf(byte[] image, string name) => BinaryPrimitives.ReadUInt16LittleEndian(image.AsSpan(image.AsSpan().IndexOf(Encoding.ASCII.GetBytes(name + "\0\0")) + 0x30));

  private static string Hash(byte[] content) => $"{Convert.ToHexStringLower(SHA256.HashData(content))} {content.Length}";

  /// <summary>Links read as files that hold their target.</summary>
  private static string Describe(Qnx4Entry entry, byte[] content, Dictionary<string, string> wanted)
    => wanted.GetValueOrDefault(entry.Name, "").StartsWith("link ", StringComparison.Ordinal) ? "link " + Encoding.UTF8.GetString(content) : Hash(content);

  private static void AssertTree(byte[] image, Dictionary<string, string> wanted) {
    using var reader = new Qnx4Reader(new MemoryStream(image));
    var found = reader.Entries.ToDictionary(e => e.Name, e => e.IsDirectory ? "dir 0" : Describe(e, reader.Extract(e), wanted));
    Assert.That(found.OrderBy(e => e.Key, StringComparer.Ordinal), Is.EqualTo(wanted.OrderBy(e => e.Key, StringComparer.Ordinal)));
  }

  private static Dictionary<string, string> Tree(string manifest) {
    using var text = new StreamReader(Resource($"{manifest}.manifest"));
    return text.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries)
      .Select(line => line.TrimEnd('\r').Split(' ', 3))
      .ToDictionary(p => p[2], p => $"{p[0]} {p[1]}");
  }

  private static byte[] Image(string name) {
    using var unpacked = new GZipStream(Resource($"{name}.img.gz"), CompressionMode.Decompress);
    using var image = new MemoryStream();
    unpacked.CopyTo(image);
    return image.ToArray();
  }

  private static Stream Resource(string name)
    => typeof(Qnx4ReferenceImageTests).Assembly.GetManifestResourceStream($"Qnx4Vectors.{name}") ?? throw new InvalidOperationException($"The resource {name} is missing.");
}
