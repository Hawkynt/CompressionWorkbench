namespace Compression.Tests.Support;

/// <summary>
/// One stalled libguestfs guest costs one time limit, not one per test: the test that met it fails,
/// every later one skips and says why.
/// </summary>
[TestFixture]
public sealed class LibguestfsApplianceTests {
  private static readonly TimeSpan Limit = TimeSpan.FromSeconds(7);

  [Test]
  public void GivenAGuestThatFinishes_WhenRun_ThenItsOutputComesBackAndItRanUnderTheLimit() {
    var limits = new List<TimeSpan>();
    var appliance = new LibguestfsAppliance(Limit, (_, limit) => { limits.Add(limit); return ("out", "err", 3, false); });

    Assert.Multiple(() => {
      Assert.That(appliance.RunGuest("guestfish"), Is.EqualTo(("out", "err", 3)));
      Assert.That(appliance.RunGuest("guestfish"), Is.EqualTo(("out", "err", 3)), "a failing command is no stall");
      Assert.That(limits, Is.EqualTo(new[] { Limit, Limit }));
    });
  }

  [Test]
  public void GivenAGuestThatStalls_WhenOthersFollow_ThenTheFirstFailsAndTheRestSkipWithoutStarting() {
    var started = 0;
    var appliance = new LibguestfsAppliance(Limit, (_, _) => { ++started; return ("", "timed out", -1, true); });

    var stall = Assert.Throws<TimeoutException>(() => appliance.RunGuest("guestfish -a first.iso"));
    var skip = Assert.Throws<IgnoreException>(() => appliance.RunGuest("guestfish -a second.iso"));

    Assert.Multiple(() => {
      Assert.That(stall!.Message, Does.Contain("first.iso").And.Contain("7 s"));
      Assert.That(skip!.Message, Does.Contain("first.iso"), "the skip names the guest that stalled");
      Assert.That(started, Is.EqualTo(1));
    });
  }
}
