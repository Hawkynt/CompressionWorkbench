using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using Compression.Registry;
using FileSystem.Iso;

namespace Compression.Tests.Iso;

/// <summary>
/// The times an ISO 9660 image carries. One image has one time: the volume descriptors, every
/// directory record of both trees and every Rock Ridge TF entry without a time of its own hold
/// the same moment, either the one the caller set (<see cref="IsoWriter.CreationTime"/>, option
/// <c>Timestamp</c>) or the moment the build started.
/// </summary>
[TestFixture]
public sealed class IsoTimestampTests {
  private const int SectorSize = 2048;

  /// <summary>Every field differs from its neighbours, and one second later is another year.</summary>
  private static readonly DateTime Fixed = new(1999, 12, 31, 23, 59, 58, 250, DateTimeKind.Utc);

  private static readonly string DeepFile = string.Join('/', Enumerable.Range(1, 10).Select(i => $"d{i}")) + "/deep.txt";

  private static byte[] Create(string? timestamp, params ArchiveInputInfo[] more) {
    var options = new FormatCreateOptions();
    if (timestamp != null) options.FormatSpecific["Timestamp"] = timestamp;
    using var ms = new MemoryStream();
    new IsoFormatDescriptor().Create(ms, [
      ArchiveInputInfo.InMemory("a.txt", "a"u8.ToArray()),
      ArchiveInputInfo.InMemory("sub/b.txt", "b"u8.ToArray()),
      ArchiveInputInfo.InMemory(DeepFile, "deep"u8.ToArray()), // relocated: rr_moved, RE/CL/PL
      .. more,
    ], options);
    return ms.ToArray();
  }

  [Test, Category("Spec")]
  public void GivenATimestamp_WhenCreated_ThenEveryTimeInTheImageIsIt() {
    var image = Create("1999-12-31T23:59:58.25Z");

    var volumes = VolumeTimes(image);
    var records = RecordTimes(image);

    Assert.Multiple(() => {
      Assert.That(volumes, Is.EqualTo(Enumerable.Repeat("1999123123595825+0", 4)), "creation and modification in PVD and SVD");
      Assert.That(records.Count(r => r.RockRidge), Is.GreaterThan(20), "TF entries seen");
      Assert.That(records.Count(r => !r.RockRidge), Is.GreaterThan(40), "directory records seen, both trees");
      Assert.That(records.Select(r => r.Time).Distinct(), Is.EqualTo(new[] { new DateTime(1999, 12, 31, 23, 59, 58, DateTimeKind.Utc) }));
    });
  }

  [Test, Category("Spec")]
  public void GivenNoTimestamp_WhenCreated_ThenTheImageCarriesOneTimeFromDuringTheBuild() {
    var before = DateTime.UtcNow;
    var image = Create(null);
    var after = DateTime.UtcNow;

    var volume = VolumeTimes(image).Distinct().ToList();
    Assert.That(volume, Has.Count.EqualTo(1));
    var built = DateTime.ParseExact(volume[0][..14], "yyyyMMddHHmmss", CultureInfo.InvariantCulture,
      DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
    Assert.Multiple(() => {
      Assert.That(built, Is.InRange(before.AddSeconds(-1), after));
      Assert.That(RecordTimes(image).Select(r => r.Time).Distinct(), Is.EqualTo(new[] { built }));
    });
  }

  [Test, Category("Spec")]
  public void GivenAFileWithItsOwnTime_WhenCreatedWithATimestamp_ThenTheFileKeepsItsTime() {
    var own = new DateTime(2011, 2, 3, 4, 5, 6, DateTimeKind.Utc);
    var w = new IsoWriter { EnableRockRidge = true, CreationTime = Fixed };
    w.AddFile("own.txt", "x"u8.ToArray());
    w.SetMetadata("own.txt", null, own);
    w.AddFile("none.txt", "y"u8.ToArray());

    using var r = new IsoReader(new MemoryStream(w.Build()));

    Assert.Multiple(() => {
      Assert.That(r.Entries.Single(e => e.Name == "own.txt").LastModified, Is.EqualTo(own));
      Assert.That(r.Entries.Single(e => e.Name == "none.txt").LastModified, Is.EqualTo(Fixed.AddMilliseconds(-250)));
    });
  }

  [TestCase("1999-12-31T23:59:58.25", TestName = "without a zone it is UTC")]
  [TestCase("2000-01-01T01:59:58.25+02:00", TestName = "with a zone it is converted to UTC")]
  [TestCase("1999-12-31 23:59:58.250Z", TestName = "with a blank instead of the T")]
  public void GivenATimestampInAnotherForm_WhenCreated_ThenTheImageIsTheSame(string timestamp)
    => Assert.That(Create(timestamp), Is.EqualTo(Create("1999-12-31T23:59:58.25Z")));

  [TestCase("2001-02-03", "2001020300000000+0")]
  [TestCase("2001-02-03T04:05Z", "2001020304050000+0")]
  public void GivenAShortTimestamp_WhenCreated_ThenTheMissingPartsAreZero(string timestamp, string expected)
    => Assert.That(VolumeTimes(Create(timestamp)), Has.All.EqualTo(expected));

  /// <summary>A build that is meant to be repeatable must not silently use the clock instead.</summary>
  [TestCase("yesterday-ish")]
  [TestCase("12:30", Description = "would take today's date")]
  [TestCase("Feb 3", Description = "would take this year")]
  [TestCase("03/04/2001", Description = "March or April")]
  [TestCase("1899-12-31T23:59:59Z", Description = "the record's year byte counts from 1900")]
  [TestCase("2156-01-01T00:00:00Z", Description = "1900 + 255 is the last year")]
  public void GivenATimestampTheFormatCannotHold_WhenCreated_ThenItIsRefused(string timestamp)
    => Assert.That(() => Create(timestamp), Throws.InstanceOf<ArgumentException>().With.Message.Contains("Timestamp"));

  [Test, Category("OsIntegration")]
  public void GivenATimestamp_WhenXorrisoReadsTheImage_ThenItReportsIt() {
    var dir = Directory.CreateTempSubdirectory("cwb_isotime_").FullName;
    try {
      var path = Path.Combine(dir, "t.iso");
      File.WriteAllBytes(path, Create("1999-12-31T23:59:58.25Z"));

      var pvd = IsoOracle.Run("xorriso", $"-indev {IsoOracle.Path(path)} -pvd_info");
      var files = IsoOracle.Run("env", $"TZ=UTC xorriso -indev {IsoOracle.Path(path)} -find / -exec lsdl --");

      Assert.Multiple(() => {
        Assert.That(pvd.Exit, Is.Zero, pvd.Err);
        Assert.That(pvd.Out, Does.Match(@"Creation Time\s*:\s*1999123123595825"));
        Assert.That(pvd.Out, Does.Match(@"Modif\. Time\s*:\s*1999123123595825"));
        Assert.That(files.Exit, Is.Zero, files.Err);
        var lines = files.Out.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.That(lines, Has.Length.GreaterThan(12));
        Assert.That(lines, Has.All.Match(@"Dec 31\s+1999 "));
      });
    } finally {
      try { Directory.Delete(dir, true); } catch { /* best effort */ }
    }
  }

  /// <summary>Creation and modification time of the PVD and the Joliet SVD (ECMA-119 8.4.26.1): 16 digits and the zone.</summary>
  private static List<string> VolumeTimes(byte[] image) {
    var result = new List<string>();
    for (var sector = 16; image[sector * SectorSize] != 0xFF; sector++)
      if (image[sector * SectorSize] is 1 or 2)
        foreach (var field in (int[])[813, 830]) {
          var off = sector * SectorSize + field;
          result.Add($"{Encoding.ASCII.GetString(image, off, 16)}+{image[off + 16]}");
        }
    return result;
  }

  /// <summary>The time of every directory record (ECMA-119 9.1.5) and TF entry, from the root records on.</summary>
  private static List<(bool RockRidge, DateTime Time)> RecordTimes(byte[] image) {
    var result = new List<(bool, DateTime)>();
    var seen = new HashSet<uint>();
    var queue = new Queue<int>();
    for (var sector = 16; image[sector * SectorSize] != 0xFF; sector++)
      if (image[sector * SectorSize] is 1 or 2)
        queue.Enqueue(sector * SectorSize + 156);

    while (queue.Count > 0) {
      var record = queue.Dequeue();
      Read(record);
      var lba = BinaryPrimitives.ReadUInt32LittleEndian(image.AsSpan(record + 2));
      if ((image[record + 25] & 2) == 0 || !seen.Add(lba)) continue;
      var start = (int)lba * SectorSize;
      var end = start + (int)BinaryPrimitives.ReadUInt32LittleEndian(image.AsSpan(record + 10));
      for (var pos = start; pos < end;) {
        if (image[pos] == 0) {
          pos = (pos / SectorSize + 1) * SectorSize;
          continue;
        }
        queue.Enqueue(pos);
        pos += image[pos];
      }
    }
    return result;

    void Read(int record) {
      result.Add((false, At(record + 18)));
      var id = image[record + 32];
      for (var su = record + 33 + id + (id % 2 == 0 ? 1 : 0); su + 4 <= record + image[record] && image[su + 2] >= 4; su += image[su + 2])
        if (image[su] == 'T' && image[su + 1] == 'F')
          result.Add((true, At(su + 5)));
    }

    DateTime At(int off) => new(1900 + image[off], image[off + 1], image[off + 2], image[off + 3], image[off + 4], image[off + 5], DateTimeKind.Utc);
  }
}
