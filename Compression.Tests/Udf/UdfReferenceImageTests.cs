using System.Buffers.Binary;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Compression.Registry;
using FileSystem.Udf;

namespace Compression.Tests.Udf;

/// <summary>
/// Volumes <c>mkudffs</c> formatted and the Linux kernel filled (<c>ReferenceVectors/README.md</c>):
/// they read as the kernel reads them, <c>wipe-empty</c> touches free blocks only, the editors that
/// know nothing of space bitmaps leave them alone, and damage is named instead of passed over.
/// </summary>
[TestFixture]
[Category("ThirdPartyProof")]
public sealed class UdfReferenceImageTests {

  private static readonly UdfFormatDescriptor Descriptor = new();
  private string _temp = null!;

  [SetUp]
  public void Setup() => this._temp = Directory.CreateTempSubdirectory("cwb-udf-ref-").FullName;

  [TearDown]
  public void Teardown() => Directory.Delete(this._temp, recursive: true);

  private static byte[] Image(string name) {
    using var gzip = new GZipStream(Resource(name + ".img.gz"), CompressionMode.Decompress);
    using var copy = new MemoryStream();
    gzip.CopyTo(copy);
    return copy.ToArray();
  }

  private static Stream Resource(string name) => Assembly.GetExecutingAssembly().GetManifestResourceStream("UdfVectors." + name)
    ?? throw new InvalidOperationException($"Missing embedded vector {name}.");

  /// <summary>Path and content of every entry as the kernel read it; a link's content is its target, a folder's "dir".</summary>
  private static SortedDictionary<string, string> Manifest(string name) {
    var result = new SortedDictionary<string, string>(StringComparer.Ordinal);
    using var reader = new StreamReader(Resource(name + ".manifest"), Encoding.UTF8);
    while (reader.ReadLine() is { } line) {
      var parts = line.Split(' ', 3);
      result[parts[2]] = parts[0] switch { "dir" => "dir", "link" => Hash(Encoding.UTF8.GetBytes(parts[1])), _ => parts[0] };
    }
    return result;
  }

  private static string Hash(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));

  private static MemoryStream Copy(byte[] image) {
    var stream = new MemoryStream();
    stream.Write(image);
    stream.Position = 0;
    return stream;
  }

  /// <summary>Extracts what can be extracted; the message is what was wrong with the rest.</summary>
  private (SortedDictionary<string, string> Files, Exception? Error) Extract(byte[] image) {
    var folder = Path.Combine(this._temp, Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(folder);
    Exception? error = null;
    try {
      Descriptor.Extract(new MemoryStream(image, writable: false), folder, null, null);
    } catch (Exception e) when (e is InvalidDataException or NotSupportedException) {
      error = e;
    }
    var files = new SortedDictionary<string, string>(StringComparer.Ordinal);
    foreach (var path in Directory.EnumerateFileSystemEntries(folder, "*", SearchOption.AllDirectories))
      files[Path.GetRelativePath(folder, path).Replace('\\', '/')] = Directory.Exists(path) ? "dir" : Hash(File.ReadAllBytes(path));
    return (files, error);
  }

  private static uint U32(byte[] image, long at) => BinaryPrimitives.ReadUInt32LittleEndian(image.AsSpan((int)at));
  private static ushort U16(byte[] image, long at) => BinaryPrimitives.ReadUInt16LittleEndian(image.AsSpan((int)at));

  /// <summary>Byte offset of the first descriptor with this tag in the main volume descriptor sequence.</summary>
  private static int VolumeDescriptor(byte[] image, int blockSize, ushort tag) {
    for (var at = (int)U32(image, 256 * blockSize + 20) * blockSize; ; at += blockSize)
      if (U16(image, at) == tag)
        return at;
  }

  private static int PartitionStart(byte[] image, int blockSize) => (int)U32(image, VolumeDescriptor(image, blockSize, 5) + 188) * blockSize;

  /// <summary>Byte offset of the first block of the partition with this tag that meets the condition.</summary>
  private static int Find(byte[] image, int blockSize, Func<int, bool> condition) {
    for (var at = PartitionStart(image, blockSize); at + blockSize <= image.Length; at += blockSize)
      if (condition(at))
        return at;
    throw new InvalidOperationException("no such block");
  }

  private static int LargestFileEntry(byte[] image, int blockSize) => Find(image, blockSize,
    at => U16(image, at) is 261 or 266 && image[at + 27] == 5 && U32(image, at + 56) == 100_001);

  // ── reading ───────────────────────────────────────────────────────────────

  [TestCase("tree512", Description = "512-byte blocks, UDF 2.01: Extended File Entries, continued descriptors, a space bitmap")]
  [TestCase("tree2048", Description = "2048-byte blocks, UDF 1.50: File Entries")]
  [TestCase("table512", Description = "a space table instead of a bitmap")]
  [TestCase("dirty512", Description = "copied while it was mounted")]
  public void Given_AVolumeTheKernelWrote_When_Extracted_Then_EveryEntryIsAsTheKernelReadsIt(string volume) {
    var (files, error) = this.Extract(Image(volume));
    Assert.That(error, Is.Null);
    Assert.That(files, Is.EqualTo(Manifest(volume)));
  }

  // ── wiping ────────────────────────────────────────────────────────────────

  [TestCase("tree512", 512)]
  [TestCase("tree2048", 2048)]
  [TestCase("table512", 512)]
  public void Given_AVolumeTheKernelWrote_When_Wiped_Then_EveryEntryStaysAndDeletedOnesAreGone(string volume, int blockSize) {
    var before = Image(volume);
    using var stream = Copy(before);
    var wiped = Descriptor.WipeUnusedSpace(stream);
    var after = stream.ToArray();

    var (files, error) = this.Extract(after);
    Assert.That(error, Is.Null);
    Assert.That(files, Is.EqualTo(Manifest(volume)));
    Assert.That(wiped, Is.GreaterThan(100_000), "the deleted file gone.bin is still there");
    Assert.That(after.AsSpan(0, PartitionStart(after, blockSize)).SequenceEqual(before.AsSpan(0, PartitionStart(after, blockSize))), Is.True,
      "nothing outside the partition is free");
  }

  [TestCase("tree512", 512)]
  [TestCase("tree2048", 2048)]
  public void Given_ASpaceBitmap_When_Wiped_Then_UsedBlocksLoseNoMoreThanTheirSlackAndFreeOnesAreZero(string volume, int blockSize) {
    // Read here on its own, so that the wiper is not measured with its own bitmap code.
    var before = Image(volume);
    using var stream = Copy(before);
    Descriptor.WipeUnusedSpace(stream);
    var after = stream.ToArray();
    var start = PartitionStart(before, blockSize);
    var bitmap = start + (int)U32(before, VolumeDescriptor(before, blockSize, 5) + 56 + 12) * blockSize;
    Assert.That(U16(before, bitmap), Is.EqualTo(264));

    for (var block = 0; block < U32(before, bitmap + 16); ++block) {
      var was = before.AsSpan(start + block * blockSize, blockSize);
      var now = after.AsSpan(start + block * blockSize, blockSize);
      if ((before[bitmap + 24 + block / 8] >> block % 8 & 1) != 0) {
        Assert.That(now.ContainsAnyExcept((byte)0), Is.False, $"free block {block} still holds data");
        continue;
      }
      var kept = now.CommonPrefixLength(was);
      if (now[kept..].ContainsAnyExcept((byte)0))
        Assert.Fail($"used block {block} was changed at byte {kept}");
      if (was.ContainsAnyExcept((byte)0) && !now.ContainsAnyExcept((byte)0))
        Assert.Fail($"used block {block} was erased");
    }
  }

  private static IEnumerable<TestCaseData> VolumesThatAreNotWiped() {
    yield return new TestCaseData("dirty512", (Action<byte[]>)(_ => { })).SetArgDisplayNames("not unmounted");
    yield return new TestCaseData("tree512", (Action<byte[]>)(image => image[LargestFileEntry(image, 512) + 60] ^= 1)).SetArgDisplayNames("damaged file entry");
    yield return new TestCaseData("tree512", (Action<byte[]>)(image => {
      // Every block free: the bitmap contradicts the files.
      var bitmap = PartitionStart(image, 512) + (int)U32(image, VolumeDescriptor(image, 512, 5) + 56 + 12) * 512;
      image.AsSpan(bitmap + 24, (int)U32(image, bitmap + 20)).Fill(0xFF);
    })).SetArgDisplayNames("bitmap calls everything free");
    yield return new TestCaseData("tree2048", (Action<byte[]>)(image => "\u0001CD001\u0001"u8.CopyTo(image.AsSpan(20 * 2048)))).SetArgDisplayNames("shared with ISO 9660");
  }

  [TestCaseSource(nameof(VolumesThatAreNotWiped))]
  public void Given_AVolumeWhoseFreeSpaceIsNotCertain_When_Wiped_Then_ItIsRefusedAndUntouched(string volume, Action<byte[]> change) {
    var image = Image(volume);
    change(image);
    using var stream = Copy(image);
    Assert.Throws<NotSupportedException>(() => Descriptor.WipeUnusedSpace(stream));
    Assert.That(stream.ToArray().AsSpan().SequenceEqual(image), Is.True);
  }

  // ── editing ───────────────────────────────────────────────────────────────

  [TestCase("tree512")]
  [TestCase("tree2048")]
  public void Given_AVolumeOfAnotherMaker_When_Edited_Then_ItIsRefusedAndUntouched(string volume) {
    var image = Image(volume);
    using var stream = Copy(image);
    Assert.Multiple(() => {
      Assert.Throws<NotSupportedException>(() => Descriptor.Add(stream, [ArchiveInputInfo.InMemory("new.txt", [1, 2, 3])]));
      Assert.Throws<NotSupportedException>(() => Descriptor.Remove(stream, ["short.txt"]));
      Assert.Throws<NotSupportedException>(() => Descriptor.Defragment(stream));
      Assert.Throws<NotSupportedException>(() => Descriptor.MoveExtent(stream, 1 << 20, 2 << 20, 4096));
    });
    Assert.That(stream.ToArray().AsSpan().SequenceEqual(image), Is.True);

    using var shrunk = new MemoryStream();
    ((IArchiveShrinkable)Descriptor).Shrink(stream, shrunk);
    Assert.That(shrunk.ToArray().AsSpan().SequenceEqual(image), Is.True, "shrinking passes it on");
  }

  // ── damage ────────────────────────────────────────────────────────────────

  private void AssertDamage(byte[] image, string volume, string reason, params string[] lost) {
    var (files, error) = this.Extract(image);
    Assert.That(error, Is.InstanceOf<InvalidDataException>());
    Assert.That(error!.Message, Does.Contain(reason));
    var expected = Manifest(volume);
    foreach (var name in lost)
      Assert.That(expected.Remove(name), Is.True, name);
    Assert.That(files, Is.EqualTo(expected), "every other entry is still written");
  }

  [Test]
  public void Given_AFileEntryWithAWrongChecksum_When_Extracted_Then_TheRestIsWrittenAndItIsNamed() {
    var image = Image("tree512");
    image[LargestFileEntry(image, 512) + 60] ^= 1;
    this.AssertDamage(image, "tree512", "wrong checksum", "noise.bin", "hard.bin", "folder/deep/hard.bin");
  }

  [Test]
  public void Given_AFileEntryThatBelongsElsewhere_When_Extracted_Then_ItIsNotTakenForTheFile() {
    var image = Image("tree512");
    var from = Find(image, 512, at => U16(image, at) == 266 && image[at + 27] == 5 && U32(image, at + 56) == 6);
    image.AsSpan(from, 512).CopyTo(image.AsSpan(LargestFileEntry(image, 512)));
    this.AssertDamage(image, "tree512", "was written for block", "noise.bin", "hard.bin", "folder/deep/hard.bin");
  }

  [Test]
  public void Given_ADamagedContinuationOfDescriptors_When_Extracted_Then_TheFileIsNamed() {
    var image = Image("tree2048");
    image[Find(image, 2048, at => U16(image, at) == 258) + 20] ^= 8;
    this.AssertDamage(image, "tree2048", "Allocation Extent Descriptor", "pieces.bin");
  }

  [Test]
  public void Given_AnOverwrittenPartOfAFolder_When_Extracted_Then_TheMissingNamesAreNoticed() {
    var image = Image("tree2048");
    var at = image.AsSpan().IndexOf("a-rather-long-file-name-number-100.txt"u8);
    image.AsSpan(at - 39, 76).Clear();
    this.AssertDamage(image, "tree2048", "unreadable entries", "many/a-rather-long-file-name-number-100.txt");
  }

  [Test]
  public void Given_AChangedLetterInAName_When_Extracted_Then_TheEntryIsNamed() {
    var image = Image("tree512");
    image[image.AsSpan().LastIndexOf("a-rather-long-file-name-number-100.txt"u8)] = (byte)'b';
    var (files, error) = this.Extract(image);
    Assert.That(error, Is.InstanceOf<InvalidDataException>());
    Assert.That(error!.Message, Does.Contain("the entry 'b-rather-long-file-name-number-100.txt' of the folder '/many' has a wrong checksum"));
    Assert.That(files, Has.Count.EqualTo(Manifest("tree512").Count));
  }

  [Test]
  public void Given_ACutImage_When_Extracted_Then_ItSaysWhereItEnds() {
    var image = Image("tree2048");
    var (_, error) = this.Extract(image[..^(4 << 20)]);
    Assert.That(error, Is.InstanceOf<InvalidDataException>());
    Assert.That(error!.Message, Does.Contain("the image ends after"));
  }

  [Test]
  public void Given_ADamagedMainDescriptorSequence_When_Extracted_Then_TheReserveIsReadAndTheDamageNamed() {
    var image = Image("tree512");
    image[VolumeDescriptor(image, 512, 5) + 190] ^= 1;
    this.AssertDamage(image, "tree512", "the volume descriptor at block");
  }

  [Test]
  public void Given_AFolderInsideItself_When_Extracted_Then_ReadingEnds() {
    var image = Image("tree2048");
    // The entries of /folder lie in its File Entry; let "deep" name that File Entry again.
    var folder = Find(image, 2048, at => U16(image, at) == 261 && image[at + 27] == 4 && image.AsSpan(at, 2048).IndexOf("\bdeep"u8) > 0);
    var deep = folder + image.AsSpan(folder, 2048).IndexOf("\bdeep"u8) - 38;
    BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(deep + 24), U32(image, folder + 12));
    UdfDescriptors.FinalizeTag(image, deep, ((38 + 5 + 3) & ~3) - 16);
    UdfDescriptors.FinalizeTag(image, folder, U16(image, folder + 10));
    var (_, error) = this.Extract(image);
    Assert.That(error, Is.InstanceOf<InvalidDataException>());
    Assert.That(error!.Message, Does.Contain("contains itself"));
  }
}
