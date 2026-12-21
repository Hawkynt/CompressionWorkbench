using System.Reflection;
using FileFormat.StuffItX;

namespace Compression.Tests.StuffItX;

/// <summary>
/// The Cyanide encoder against StuffIt's own Cyanide streams: given the data StuffIt Deluxe 7
/// coded, it must produce StuffIt's coded bytes exactly. StuffIt Expander refused our earlier
/// Cyanide output, so byte identity with real streams is the bar.
/// </summary>
[TestFixture]
public class StuffItXCyanideEncoderTests {

  private static byte[] Vector(string name) {
    using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("StuffItXVectors." + name)
      ?? throw new FileNotFoundException("Embedded StuffIt X vector missing: " + name);
    using var ms = new MemoryStream();
    s.CopyTo(ms);
    return ms.ToArray();
  }

  private static IEnumerable<TestCaseData> CyanideStreams() {
    foreach (var name in new[] { "testfile.stuffit7_dlx.mac9.sitx", "testfile.stuffit7_dlx.macx1.sitx" }) {
      using var r = new StuffItXReader(new MemoryStream(Vector(name)));
      foreach (var id in r.StreamIds.Where(id => r.StreamMethod(id) == "Cyanide"))
        yield return new TestCaseData(name, id).SetName($"Cyanide_{name}_{id}");
    }
  }

  [TestCaseSource(nameof(CyanideStreams))]
  [Category("ThemVsUs")]
  public void GivenAStreamStuffItCoded_WhenItsDataIsEncodedAgain_ThenTheBytesAreStuffIts(string name, long id) {
    using var r = new StuffItXReader(new MemoryStream(Vector(name)));
    var (payload, length) = r.StreamPayload(id);
    var data = r.DecodeStream(id).AsSpan(0, (int)length).ToArray();

    var ours = StuffItXCyanideEncoder.Encode(data);

    var first = Enumerable.Range(0, Math.Min(ours.Length, payload.Length)).FirstOrDefault(i => ours[i] != payload[i], -1);
    Assert.That(ours, Is.EqualTo(payload),
      $"{data.Length} bytes: ours {ours.Length}, StuffIt's {payload.Length}, first difference at {first}" +
      $" (ours {Hex(ours, first)}, StuffIt's {Hex(payload, first)})");
  }

  private static string Hex(byte[] b, int at) => at < 0 ? "-" : Convert.ToHexString(b.AsSpan(Math.Max(0, at - 4), Math.Min(16, b.Length - Math.Max(0, at - 4))));
}
