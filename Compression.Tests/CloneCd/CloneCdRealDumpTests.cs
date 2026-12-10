using System.Globalization;
using System.Text.RegularExpressions;
using Compression.Registry;
using FileFormat.CloneCd;

namespace Compression.Tests.CloneCd;

/// <summary>
/// A real two-session Enhanced CD (CD-Extra) dump: archive.org item <c>ihsehuis</c>, <c>HuisDIC.rar</c>
/// (187,331,610 bytes, SHA-256 <c>7d27eb7834f65b2b32ebae8aa5056294c6f0e4331aa7964c36c4f8ee1d517868</c>), a
/// DiscImageCreator dump of six audio tracks in session 1 and a Mode 1 track in session 2. The disc is copyrighted,
/// so it is never committed: <c>CWB_CLONECD_ENHANCED_DIR</c> names a folder holding <c>Huis.ccd</c> and
/// <c>Huis.sub</c> (from <c>Huis_logs.zip</c>) and the seven <c>Huis (Track N).bin</c> files. The track files
/// joined in order are the <c>.img</c>. Skipped when unset unless <c>CWB_REQUIRE_CLONECD=1</c>.
/// </summary>
[TestFixture]
[Category("ExternalInterop")]
public class CloneCdRealDumpTests {
  private const int Raw = 2352, Sub = 96;
  private static readonly int[] Pauses = [0, 150, 150, 149, 150, 150];

  private string _tmp = null!;

  [SetUp]
  public void SetUp() => this._tmp = Directory.CreateTempSubdirectory("cwb-ccdr-").FullName;

  [TearDown]
  public void TearDown() {
    try { Directory.Delete(this._tmp, recursive: true); } catch { /* best effort */ }
  }

  private static string Dir() {
    var dir = Environment.GetEnvironmentVariable("CWB_CLONECD_ENHANCED_DIR");
    if (!string.IsNullOrEmpty(dir) && File.Exists(Path.Combine(dir, "Huis.ccd"))) return dir;
    const string hint = "CWB_CLONECD_ENHANCED_DIR is not set (the Huis Enhanced CD dump).";
    if (Environment.GetEnvironmentVariable("CWB_REQUIRE_CLONECD") == "1") Assert.Fail(hint);
    Assert.Ignore(hint);
    return "";
  }

  private static string Bin(string dir, int track) => Path.Combine(dir, $"Huis (Track {track}).bin");

  /// <summary>The image set as CloneCD lays it out: the control file, the joined track files and the subchannel.</summary>
  private string ImageSet(string dir) {
    var ccd = Path.Combine(this._tmp, "Huis.ccd");
    File.Copy(Path.Combine(dir, "Huis.ccd"), ccd);
    File.Copy(Path.Combine(dir, "Huis.sub"), Path.Combine(this._tmp, "Huis.sub"));
    using var img = File.Create(Path.Combine(this._tmp, "Huis.img"));
    for (var t = 1; t <= 7; ++t) {
      using var bin = File.OpenRead(Bin(dir, t));
      bin.CopyTo(img);
    }
    return ccd;
  }

  [Test]
  public void GivenTheEnhancedCd_WhenRead_ThenEveryTrackIsItsDumpedTrackWithoutThePause() {
    var dir = Dir();
    var ccd = this.ImageSet(dir);
    var d = new CloneCdFormatDescriptor();
    using var fs = File.OpenRead(ccd);
    var names = d.List(fs, null).Select(e => e.Name).Where(n => n.Contains("track-", StringComparison.Ordinal)).ToList();
    Assert.That(names, Is.EqualTo(new[] {
      "track-01.wav", "track-02.wav", "track-03.wav", "track-04.wav", "track-05.wav", "track-06.wav", "session-02/track-07.iso",
    }));
    byte[] Entry(string name) {
      using var s = d.OpenEntry(fs, name, null);
      using var ms = new MemoryStream();
      s.CopyTo(ms);
      return ms.ToArray();
    }

    for (var t = 1; t <= 6; ++t) {
      var bin = File.ReadAllBytes(Bin(dir, t));
      Assert.That(CloneCdLayout.PcmFromWave(Entry($"track-{t:D2}.wav")), Is.EqualTo(bin.AsSpan(Pauses[t - 1] * Raw).ToArray()), $"track {t}");
    }
    var data = File.ReadAllBytes(Bin(dir, 7));
    var user = new byte[data.Length / Raw * 2048];
    for (var s = 0; s < data.Length / Raw; ++s) data.AsSpan(s * Raw + 16, 2048).CopyTo(user.AsSpan(s * 2048));
    Assert.That(Entry("session-02/track-07.iso"), Is.EqualTo(user));
  }

  /// <summary>
  /// Every P and Q section of the dump against the rules in docs/CLONECD-ON-DISK.md, computed from the TOC. In
  /// session 2 each <c>.sub</c> record holds the subcode of the sector before it (the dump log shows the disc itself
  /// as aligned), so that session is compared one sector back.
  /// </summary>
  [Test]
  public void GivenTheEnhancedCd_WhenItsSubchannelIsCompared_ThenEverySectionFollowsTheLayoutRules() {
    var dir = Dir();
    var text = File.ReadAllText(Path.Combine(dir, "Huis.ccd"));
    var sub = File.ReadAllBytes(Path.Combine(dir, "Huis.sub"));
    var points = Regex.Matches(text, @"Session=(\d+)\r?\nPoint=0x([0-9a-f]+)\r?\nADR=0x01\r?\nControl=0x([0-9a-f]+)(?:.*\r?\n)*?PLBA=(-?\d+)")
      .Select(m => (Session: int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), Point: Convert.ToInt32(m.Groups[2].Value, 16),
        Control: Convert.ToInt32(m.Groups[3].Value, 16), Lba: int.Parse(m.Groups[4].Value, CultureInfo.InvariantCulture))).ToList();
    var leadOuts = points.Where(p => p.Point == 0xA2).ToDictionary(p => p.Session, p => p.Lba);
    var tracks = points.Where(p => p.Point is >= 1 and <= 99).OrderBy(p => p.Lba)
      .Select(p => (p.Point, p.Session, p.Control, Index1: p.Lba,
        Index0: Regex.Match(text, $@"\[TRACK {p.Point}\]\r?\nMODE=\d\r?\nINDEX 0=(\d+)") is { Success: true } m ? int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) : p.Lba))
      .ToList();
    // A session's first track has an unstored 150-sector pre-gap.
    tracks = [.. tracks.Select(t => t.Index0 == t.Index1 && tracks.First(x => x.Session == t.Session) == t ? t with { Index0 = t.Index1 - 150 } : t)];

    // A flag of 150 sections (as long as a longer pause) ends on the first user-data section and on the lead-out.
    var flags = tracks.Select(t => (From: t.Index1 - Math.Max(150, t.Index1 - t.Index0) + 1, To: t.Index1)).ToList();
    flags.AddRange(leadOuts.Values.Select(l => (From: l - 149, To: l)));

    byte[] Expected(int lba) {
      var t = tracks.Last(x => x.Index0 <= lba);
      var pause = lba < t.Index1;
      var relative = pause ? t.Index1 - 1 - lba : lba - t.Index1;
      var e = new byte[24];
      if (flags.Any(f => lba >= f.From && lba <= f.To)) e.AsSpan(0, 12).Fill(0xFF);
      e[12] = (byte)(t.Control << 4 | 1);
      e[13] = Bcd(t.Point);
      e[14] = (byte)(pause ? 0 : 1);
      Msf(e.AsSpan(15), relative);
      Msf(e.AsSpan(19), lba + 150);
      var crc = (ushort)~CloneCdWriter.Crc16(e.AsSpan(12, 10));
      e[22] = (byte)(crc >> 8);
      e[23] = (byte)crc;
      return e;
    }

    var at = 0;
    var compared = 0;
    foreach (var session in leadOuts.Keys.Order()) {
      var first = tracks.First(t => t.Session == session);
      var lag = session == 1 ? 0 : 1;
      for (var lba = first.Index1; lba < leadOuts[session]; ++lba, ++at) {
        Assert.That(sub.AsSpan(at * Sub, 24).ToArray(), Is.EqualTo(Expected(lba - lag)), $"record {at} (LBA {lba})");
        ++compared;
      }
    }
    Assert.That(compared * Sub, Is.EqualTo(sub.Length), "the .sub holds exactly the sectors the layout stores");
  }

  private static byte Bcd(int v) => (byte)((v / 10) << 4 | v % 10);

  private static void Msf(Span<byte> msf, int frames) {
    msf[0] = Bcd(frames / 4500);
    msf[1] = Bcd(frames / 75 % 60);
    msf[2] = Bcd(frames % 75);
  }
}
