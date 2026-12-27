using Compression.Registry;

namespace Compression.Tests.Maintenance;

/// <summary>
/// <see cref="DefragContentGuard.RunOrRebuild"/> undoes a failed in-place pass from a snapshot.
/// The snapshot of a large volume belongs on disk: a HAMMER volume is a gigabyte at least.
/// </summary>
[TestFixture]
public sealed class DefragContentGuardSnapshotTests {

  private const int Large = 128 << 20;

  [TestCase(1 << 20), TestCase(Large + 12345)]
  [Category("Exception")]
  public void GivenAPassThatDamagesTheImage_ThenTheRebuildSeesTheOriginalBytes(int length) {
    var path = Path.Combine(Path.GetTempPath(), "cwb_guard_" + Guid.NewGuid().ToString("N") + ".img");
    try {
      using var image = File.Create(path);
      image.SetLength(length);
      Put(image, 0, 1);
      Put(image, length / 2, 2);
      Put(image, length - 1, 3);

      var rebuilt = false;
      DefragContentGuard.RunOrRebuild(image,
        readContents: stream => [[Get(stream, 0), Get(stream, length / 2), Get(stream, length - 1)]],
        inPlace: () => {
          Put(image, 0, 9);
          Put(image, length / 2, 0);
          Put(image, 5000, 7);          // lands where the original holds zeros
          image.SetLength(length - 1);
        },
        rebuild: () => {
          rebuilt = true;
          Assert.Multiple(() => {
            Assert.That(image.Length, Is.EqualTo(length));
            Assert.That(Get(image, 0), Is.EqualTo(1));
            Assert.That(Get(image, 5000), Is.Zero);
            Assert.That(Get(image, length / 2), Is.EqualTo(2));
            Assert.That(Get(image, length - 1), Is.EqualTo(3));
          });
        });
      Assert.That(rebuilt, Is.True);
    } finally {
      File.Delete(path);
    }
  }

  [Test, Category("EdgeCase")]
  public void GivenALargeImage_ThenItsSnapshotIsNotHeldInMemory() {
    var path = Path.Combine(Path.GetTempPath(), "cwb_guard_" + Guid.NewGuid().ToString("N") + ".img");
    try {
      using var image = File.Create(path);
      image.SetLength(Large);
      var before = GC.GetAllocatedBytesForCurrentThread();
      DefragContentGuard.RunOrRebuild(image, _ => [], inPlace: () => { }, rebuild: Assert.Fail);
      Assert.That(GC.GetAllocatedBytesForCurrentThread() - before, Is.LessThan(16L << 20));
    } finally {
      File.Delete(path);
    }
  }

  private static void Put(Stream image, long offset, byte value) {
    image.Position = offset;
    image.WriteByte(value);
  }

  private static byte Get(Stream image, long offset) {
    image.Position = offset;
    return (byte)image.ReadByte();
  }
}
