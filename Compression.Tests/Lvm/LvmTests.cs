using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Compression.Core.DiskImage;
using Compression.Core.DiskImage.Lvm;
using Compression.Registry;
using FileFormat.Lvm2;

namespace Compression.Tests.Lvm;

/// <summary>
/// LVM2 groups made by lvm2 and the Linux kernel (<c>ReferenceVectors/README.md</c>): every volume
/// must read as the kernel's device-mapper showed it.
/// </summary>
[TestFixture]
public class LvmTests {
  private static readonly string[] Many = ["many1", "many2", "many3", "many4", "many5"];

  private static string VectorPath(string name)
    => Path.Combine(Documentation.FilesystemReadmeIsCurrentTests.RepositoryRoot(), "Compression.Tests", "Lvm", "ReferenceVectors", name);

  private static MemoryStream Image(string name) {
    using var gz = new GZipStream(File.OpenRead(VectorPath(name + ".img.gz")), CompressionMode.Decompress);
    var result = new MemoryStream();
    gz.CopyTo(result);
    result.Position = 0;
    return result;
  }

  private static IEnumerable<string[]> Expected(string group)
    => File.ReadLines(VectorPath("sha256.txt")).Select(l => l.Split(' ')).Where(f => f[0].StartsWith(group + "/", StringComparison.Ordinal));

  private static void AssertContent(LvmVolumeGroup group, string[] expected) {
    var name = expected[0].Split('/')[1];
    using var volume = group.OpenVolume(name);
    Assert.Multiple(() => {
      Assert.That(volume.Length, Is.EqualTo(long.Parse(expected[1])), name);
      Assert.That(Convert.ToHexStringLower(SHA256.HashData(volume)), Is.EqualTo(expected[2]), name);
    });
  }

  private static LvmVolumeGroup Open(params string[] images)
    => LvmVolumeGroup.Open(Image(images[0]), images.Skip(1).Select(n => (Stream)Image(n)))!;

  [OneTimeSetUp]
  public void Setup() => Compression.Lib.FormatRegistration.EnsureInitialized();

  [TestCase("vgone", 3, "one")]
  [TestCase("vgmany", 25, "many1", "many2", "many3", "many4", "many5")]
  [TestCase("vgthin", 6, "thin")]
  public void EveryVolume_ReadsAsTheKernelShowedIt(string name, int count, params string[] images) {
    using var group = Open(images);
    var expected = Expected(name).ToList();
    Assert.That(group.Name, Is.EqualTo(name));
    Assert.That(expected, Has.Count.EqualTo(count));
    Assert.That(group.Volumes.Where(v => v.Unavailable is null).Select(v => $"{name}/{v.Name}"), Is.EquivalentTo(expected.Select(e => e[0])));
    foreach (var volume in expected)
      AssertContent(group, volume);
  }

  [Test]
  public void AnErrorVolume_IsListedAndRefused() {
    using var group = Open(Many);
    Assert.That(group.Volumes.Single(v => v.Name == "broken").Unavailable, Does.Contain("error"));
    Assert.Throws<LvmUnavailableException>(() => group.OpenVolume("broken"));
  }

  [Test]
  public void ReadsInAnyOrderAndSize_EqualTheWholeVolume([Values("raid5_ls", "raid6_nr", "span", "r5f")] string name) {
    using var group = Open(Many);
    using var volume = group.OpenVolume(name);
    var whole = new byte[volume.Length];
    volume.ReadExactly(whole);
    var random = new Random(5);
    for (var i = 0; i < 300; ++i) {
      var part = new byte[random.Next(1, 40000)];
      var at = random.Next(0, whole.Length);
      volume.Position = at;
      var n = volume.ReadAtLeast(part, part.Length, throwOnEndOfStream: false);
      Assert.That(n, Is.EqualTo(Math.Min(part.Length, whole.Length - at)));
      Assert.That(part.AsSpan(0, n).SequenceEqual(whole.AsSpan(at, n)), $"{n} bytes at {at}");
    }
  }

  /// <summary>Redundant volumes survive any one missing disk with the same content; the others say which disk they miss.</summary>
  [Test]
  public void WithoutOneDisk_RedundantVolumesStillRead([Range(0, 4)] int absent) {
    using var group = Open([.. Many.Where((_, i) => i != absent)]);
    var expected = Expected("vgmany").ToDictionary(e => e[0].Split('/')[1]);
    // With the disk of its current image gone, nothing left says that r1f's other image is old.
    foreach (var volume in group.Volumes.Where(v => v.Unavailable is null && !(v.Name == "r1f" && absent == 1)))
      AssertContent(group, expected[volume.Name]);

    // r1f and r5f already lost one image; the disk may hold one of those that are left.
    var lost = group.Volumes.Where(v => v.Unavailable is not null).ToList();
    Assert.That(lost.Select(v => v.Type), Has.None.AnyOf("raid4", "raid10", "raid5_la", "raid5_ls", "raid5_ra", "raid5_rs", "raid5_n"));
    Assert.That(lost.Select(v => v.Type).Where(t => t.StartsWith("raid6", StringComparison.Ordinal)), Is.Empty);
    Assert.That(lost.Select(v => v.Name), Does.Not.Contain("r1"));
    Assert.That(lost.Where(v => v.Name is not "broken").Select(v => v.Unavailable), Has.All.Contain("is missing"));
  }

  [Test]
  public void TheNewestMetadata_IsReadAcrossTheEndOfItsArea() {
    using var image = Image("one");
    var header = new byte[64];
    image.Position = 4096;
    image.ReadExactly(header);
    var (size, offset, length) = (BitConverter.ToUInt64(header, 32), BitConverter.ToUInt64(header, 40), BitConverter.ToUInt64(header, 48));
    Assert.That(offset + length, Is.GreaterThan(size), "the vector no longer wraps");

    using var group = LvmVolumeGroup.Open(image)!;
    Assert.That(group.MetadataText, Does.StartWith("vgone {").And.Contain("\ncreation_time = "));
  }

  [Test]
  public void ADamagedMetadataText_IsNotUsed() {
    using var image = Image("one");
    image.Position = 4096 + 512;
    image.WriteByte(0xFF);
    Assert.That(LvmVolumeGroup.Open(image), Is.Null);
    Assert.That(new Lvm2FormatDescriptor().List(image, null).Single().Name, Is.EqualTo("FULL.lvm"));
  }

  [Test]
  public void ADamagedLabel_IsNoPhysicalVolume() {
    using var image = Image("one");
    Assert.That(LvmPhysicalVolume.IsPresent(image), Is.True);
    image.Position = 512 + 40;
    image.WriteByte(0);
    Assert.That(LvmPhysicalVolume.IsPresent(image), Is.False);
  }

  [Test]
  public void TheDescriptor_ListsTheFilesInAVolume_AndExtractsThem() {
    using var image = Image("one");
    IArchiveFormatOperations descriptor = new Lvm2FormatDescriptor();
    var names = descriptor.List(image, null).Select(e => e.Name).ToList();
    Assert.That(names, Does.Contain("metadata.txt").And.Contain("root/etc/hostname").And.Contain("gap.raw").And.Contain("my-data.raw"));

    var numbers = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Range(1, 20000).Select(i => $"{i}\n")));
    using (var entry = descriptor.OpenEntry(image, "root/numbers.txt", null)) {
      var read = new MemoryStream();
      entry.CopyTo(read);
      Assert.That(read.ToArray(), Is.EqualTo(numbers));
    }

    var folder = Directory.CreateTempSubdirectory("cwb-lvm-");
    try {
      descriptor.Extract(image, folder.FullName, null, null);
      Assert.That(File.ReadAllText(Path.Combine(folder.FullName, "root", "etc", "hostname")), Is.EqualTo("lvmhost\n"));
      Assert.That(File.ReadAllBytes(Path.Combine(folder.FullName, "root", "numbers.txt")), Is.EqualTo(numbers));
      Assert.That(new FileInfo(Path.Combine(folder.FullName, "gap.raw")).Length, Is.EqualTo(786432));
      Assert.That(Directory.Exists(Path.Combine(folder.FullName, "gap")), Is.False);
    } finally {
      folder.Delete(true);
    }
  }

  [Test]
  public void AGroupOnSeveralFiles_IsCompletedFromTheDirectory() {
    var folder = Directory.CreateTempSubdirectory("cwb-lvm-");
    try {
      foreach (var name in Many) {
        using var source = Image(name);
        using var target = File.Create(Path.Combine(folder.FullName, name + ".img"));
        source.CopyTo(target);
      }
      File.WriteAllText(Path.Combine(folder.FullName, "notes.txt"), "not a disk");

      IArchiveFormatOperations descriptor = new Lvm2FormatDescriptor();
      using var stream = File.OpenRead(Path.Combine(folder.FullName, "many4.img"));
      var expected = Expected("vgmany").Single(e => e[0] == "vgmany/striped");
      using var entry = descriptor.OpenEntry(stream, "striped.raw", null);
      Assert.That(Convert.ToHexStringLower(SHA256.HashData(entry)), Is.EqualTo(expected[2]));

      // "broken" cannot be read: everything else is extracted first, then it is reported.
      var output = Path.Combine(folder.FullName, "out");
      Assert.That(() => descriptor.Extract(stream, output, null, null), Throws.TypeOf<LvmUnavailableException>().With.Message.Contains("broken"));
      Assert.That(Directory.GetFiles(output, "*.raw"), Has.Length.EqualTo(25));
    } finally {
      folder.Delete(true);
    }
  }

  [Test]
  public void DetectionByContent_FindsThePhysicalVolume() {
    using var image = Image("many1");
    Assert.That(Compression.Lib.FormatDetector.DetectByContent(image).ToString(), Is.EqualTo("Lvm2"));
  }

  /// <summary>Given a disk with the group spread over two partitions, its volumes appear once, under the first.</summary>
  [Test]
  public void PartitionsOfOneDisk_AreCompletedFromEachOther() {
    using var disk = PartitionedDisk("many1", "many2");
    var descriptor = FormatRegistry.GetById("PartitionedDisk") as IArchiveFormatOperations;
    var names = descriptor!.List(disk, null).Select(e => e.Name).ToList();
    var first = names[0].Split('/')[0];
    Assert.That(names, Does.Contain($"{first}/span.raw"));
    Assert.That(names.Where(n => !n.StartsWith(first + "/", StringComparison.Ordinal)).ToList(), Has.Count.EqualTo(1).And.All.EndWith(".raw"));

    using var span = descriptor.OpenEntry(disk, $"{first}/span.raw", null);
    Assert.That(Convert.ToHexStringLower(SHA256.HashData(span)), Is.EqualTo(Expected("vgmany").Single(e => e[0] == "vgmany/span")[2]));
  }

  [Test]
  public void AFileInAVolumeOnAPartition_IsListedOpenedAndExtracted() {
    using var disk = PartitionedDisk("one");
    var descriptor = (IArchiveFormatOperations)FormatRegistry.GetById("PartitionedDisk")!;
    var name = descriptor.List(disk, null).Select(e => e.Name).Single(n => n.EndsWith("/root/etc/hostname", StringComparison.Ordinal));
    using (var reader = new StreamReader(descriptor.OpenEntry(disk, name, null)))
      Assert.That(reader.ReadToEnd(), Is.EqualTo("lvmhost\n"));

    var folder = Directory.CreateTempSubdirectory("cwb-lvm-");
    try {
      descriptor.Extract(disk, folder.FullName, null, [name]);
      var files = Directory.GetFiles(folder.FullName, "*", SearchOption.AllDirectories);
      Assert.That(files.Select(f => Path.GetRelativePath(folder.FullName, f).Replace('\\', '/')), Is.EqualTo(new[] { name }));
      Assert.That(File.ReadAllText(files[0]), Is.EqualTo("lvmhost\n"));
    } finally {
      folder.Delete(true);
    }
  }

  private static MemoryStream PartitionedDisk(params string[] images) {
    const long mebibyte = 1 << 20;
    var contents = images.Select(Image).ToList();
    var disk = new MemoryStream();
    disk.SetLength(contents.Sum(c => c.Length) + 2 * mebibyte);
    var editor = PartitionEditor.CreateEmpty(disk, PartitionScheme.Gpt, 512);
    var at = mebibyte;
    foreach (var content in contents) {
      disk.Position = at;
      content.CopyTo(disk);
      editor.AddPartition(at, content.Length, PartitionType.LinuxLvm, null);
      at += content.Length;
      content.Dispose();
    }
    disk.Position = 0;
    return disk;
  }

  // ── forged metadata ───────────────────────────────────────────────────

  private const string OneExtent = "start_extent = 0\nextent_count = 1\n";

  /// <summary>A volume mapped onto the start of its own disk contains that disk again, without end.</summary>
  [Test, CancelAfter(20000)]
  public void AVolumeThatHoldsItsOwnDisk_EndsInARawEntry() {
    using var image = Forge("a { status = [\"VISIBLE\"]\nsegment1 { start_extent = 0\nextent_count = 16\ntype = \"striped\"\nstripe_count = 1\nstripes = [\"pv0\", 0] } }", peStart: 0);
    using var group = LvmVolumeGroup.Open(image)!;
    Assert.That(LvmVolumeLister.List(group, null).Select(e => e.Name), Does.Contain("a.raw").Or.Some.EndsWith("/a.raw"));
  }

  [Test]
  public void AVolumeMadeOfItself_IsRefused_AndTheOthersAreRead() {
    using var image = Forge($"good {{ status = [\"VISIBLE\"]\nsegment1 {{ {OneExtent}type = \"zero\" }} }} a {{ status = [\"VISIBLE\"]\nsegment1 {{ {OneExtent}type = \"striped\"\nstripes = [\"b\", 0] }} }} b {{ segment1 {{ {OneExtent}type = \"striped\"\nstripes = [\"a\", 0] }} }}");
    using var group = LvmVolumeGroup.Open(image)!;
    Assert.That(group.Volumes.Single(v => v.Name == "a").Unavailable, Does.Contain("built on itself"));
    using var good = group.OpenVolume("good");
    Assert.That(good.Length, Is.EqualTo(65536));
  }

  [TestCase("../../evil")]
  [TestCase("..")]
  public void AVolumeNameThatIsAPath_IsRefused(string name) {
    using var image = Forge($"\"{name}\" {{ status = [\"VISIBLE\"]\nsegment1 {{ {OneExtent}type = \"zero\" }} }}");
    Assert.Throws<InvalidDataException>(() => LvmVolumeGroup.Open(image));
  }

  [Test]
  public void ASizeOutOfRange_IsRefused() {
    using var image = Forge("a { status = [\"VISIBLE\"]\nsegment1 { start_extent = 0\nextent_count = 9223372036854775807\ntype = \"zero\" } }");
    Assert.Throws<InvalidDataException>(() => LvmVolumeGroup.Open(image));
  }

  [TestCase("9223372036854775807", "damaged")]
  [TestCase("1000", "cut short")]
  public void AnAreaOutsideTheDisk_IsRefused(string extent, string reason) {
    using var image = Forge($"a {{ status = [\"VISIBLE\"]\nsegment1 {{ {OneExtent}type = \"striped\"\nstripes = [\"pv0\", {extent}] }} }}");
    using var group = LvmVolumeGroup.Open(image)!;
    Assert.That(group.Volumes.Single().Unavailable, Does.Contain(reason));
    Assert.Throws<LvmUnavailableException>(() => group.OpenVolume("a"));
  }

  [TestCase("cache")]
  [TestCase("vdo")]
  [TestCase("raid10_far")]
  [TestCase("raid5_ls+RESHAPE")]
  public void AnUnsupportedType_IsListedAndRefusedByName(string type) {
    using var image = Forge($"a {{ status = [\"VISIBLE\"]\nsegment1 {{ {OneExtent}type = \"{type}\"\nraids = [\"x\", \"y\", \"z\"] }} }}");
    using var group = LvmVolumeGroup.Open(image)!;
    Assert.That(group.Volumes.Single().Unavailable, Is.Not.Null.And.Contain(type.Contains('+') ? "reshaped" : type));
    Assert.That(LvmVolumeLister.List(group, null).Single(e => e.Name == "a.raw").Method, Does.Contain("unavailable"));
  }

  [TestCase("a {")]
  [TestCase("a = [1, 2")]
  [TestCase("a = \"open")]
  [TestCase("}")]
  [TestCase("a b")]
  public void BrokenText_IsRefused(string text) => Assert.Throws<InvalidDataException>(() => LvmConfigSection.Parse(text));

  [Test]
  public void Text_IsParsedWithCommentsEscapesAndArrays() {
    var root = LvmConfigSection.Parse("# head\nvg {\nid=\"a\\\"b\\\\c\" # tail }\nn = -5 f = 1.5\nlist = [\"x\", 3, ]\nempty = []\ninner { deep = 7 }\n}\nlast = 'q'");
    var vg = root.Section("vg")!;
    Assert.Multiple(() => {
      Assert.That(vg.Text("id"), Is.EqualTo("a\"b\\c"));
      Assert.That(vg.List("n"), Is.EqualTo(new object[] { -5L }));
      Assert.That(vg.List("f"), Is.EqualTo(new object[] { 1.5 }));
      Assert.That(vg.List("list"), Is.EqualTo(new object[] { "x", 3L }));
      Assert.That(vg.Has("empty"), Is.True);
      Assert.That(vg.Section("inner")!.Number("deep"), Is.EqualTo(7));
      Assert.That(root.Text("last"), Is.EqualTo("q"));
    });
  }

  /// <summary>A one-megabyte physical volume with an intact label and the given logical volumes; 64 KiB extents.</summary>
  private static MemoryStream Forge(string volumes, long peStart = 256) {
    const int area = 4096, areaSize = 65536;
    var uuid = new string('u', 32);
    var text = Encoding.UTF8.GetBytes(
      $"vg {{\nid = \"v\"\nseqno = 1\nextent_size = 128\nphysical_volumes {{\npv0 {{ id = \"{uuid}\"\npe_start = {peStart}\npe_count = 10 }} }}\nlogical_volumes {{ {volumes} }} }}\n");
    var disk = new byte[1 << 20];
    var label = disk.AsSpan(512, 512);
    "LABELONE"u8.CopyTo(label);
    label[8] = 1;
    label[20] = 32;
    "LVM2 001"u8.CopyTo(label[24..]);
    Encoding.ASCII.GetBytes(uuid).CopyTo(label[32..]);
    BitConverter.TryWriteBytes(label[72..], 1 << 17); // one data area, end of list
    BitConverter.TryWriteBytes(label[104..], area);
    BitConverter.TryWriteBytes(label[112..], areaSize);
    BitConverter.TryWriteBytes(label[16..], LvmPhysicalVolume.Checksum(label[20..]));

    var header = disk.AsSpan(area, 512);
    " LVM2 x[5A%r0N*>"u8.CopyTo(header[4..]);
    header[20] = 1;
    BitConverter.TryWriteBytes(header[24..], (long)area);
    BitConverter.TryWriteBytes(header[32..], (long)areaSize);
    BitConverter.TryWriteBytes(header[40..], 512L);
    BitConverter.TryWriteBytes(header[48..], (long)text.Length);
    BitConverter.TryWriteBytes(header[56..], LvmPhysicalVolume.Checksum(text));
    BitConverter.TryWriteBytes(header, LvmPhysicalVolume.Checksum(header[4..]));
    text.CopyTo(disk, area + 512);
    return new(disk);
  }
}
