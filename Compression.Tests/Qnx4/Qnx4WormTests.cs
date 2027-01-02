using System.Buffers.Binary;
using System.Text;
using Compression.Registry;
using FileSystem.Qnx4;

namespace Compression.Tests.Qnx4;

/// <summary>
/// Volumes that <see cref="Qnx4Writer"/> makes: what goes in comes out, and the layout is the one of <c>dinit</c>.
/// </summary>
[TestFixture]
public class Qnx4WormTests {

  private const int BlockSize = 512;
  private const int InodeSize = 64;

  private static Qnx4Reader RoundTrip(Action<Qnx4Writer> populate) {
    var w = new Qnx4Writer();
    populate(w);
    using var ms = new MemoryStream();
    w.WriteTo(ms);
    ms.Position = 0;
    return new Qnx4Reader(ms);
  }

  [Test, Category("HappyPath")]
  public void Writer_SingleFile_RoundTrip() {
    var payload = "Hello QNX4 WORM!\n"u8.ToArray();
    var r = RoundTrip(w => w.AddFile("greet.txt", payload));

    Assert.That(r.Entries, Has.Count.EqualTo(1));
    var e = r.Entries[0];
    Assert.That(e.Name, Is.EqualTo("greet.txt"));
    Assert.That(e.IsDirectory, Is.False);
    Assert.That(e.Size, Is.EqualTo(payload.Length));
    Assert.That(r.Extract(e), Is.EqualTo(payload));
  }

  [Test, Category("HappyPath")]
  public void Writer_MultipleFiles_RoundTrip() {
    var p1 = Encoding.UTF8.GetBytes("alpha");
    var p2 = Encoding.UTF8.GetBytes(new string('X', 200));
    var p3 = new byte[800]; // forces a 2-block extent (800 > 512)
    for (var i = 0; i < p3.Length; i++) p3[i] = (byte)(i & 0xFF);

    var r = RoundTrip(w => {
      w.AddFile("a", p1);
      w.AddFile("b", p2);
      w.AddFile("c", p3);
    });

    Assert.That(r.Entries.Select(e => e.Name), Is.EquivalentTo(new[] { "a", "b", "c" }));
    var aEnt = r.Entries.First(x => x.Name == "a");
    var bEnt = r.Entries.First(x => x.Name == "b");
    var cEnt = r.Entries.First(x => x.Name == "c");
    Assert.That(r.Extract(aEnt), Is.EqualTo(p1));
    Assert.That(r.Extract(bEnt), Is.EqualTo(p2));
    Assert.That(r.Extract(cEnt), Is.EqualTo(p3));
    Assert.That(cEnt.ExtentBlockCount, Is.GreaterThanOrEqualTo(2u),
      "An 800-byte file must occupy 2 blocks (extent rounding).");
  }

  [Test, Category("Boundary")]
  public void Writer_EmptyFile_HasNoBlocks() {
    var r = RoundTrip(w => w.AddFile("zero.bin", []));

    Assert.That(r.Entries, Has.Count.EqualTo(1));
    Assert.That((r.Entries[0].Size, r.Entries[0].ExtentBlockCount), Is.EqualTo((0L, 0u)), "QNX gives an empty file no extent.");
    Assert.That(r.Extract(r.Entries[0]), Is.Empty);
  }

  [Test, Category("Boundary")]
  public void Writer_ExactBlockSize_DoesNotOverAllocate() {
    var payload = new byte[BlockSize];
    for (var i = 0; i < payload.Length; i++) payload[i] = 0xA5;

    var r = RoundTrip(w => w.AddFile("exact.bin", payload));

    var e = r.Entries[0];
    Assert.That(e.Size, Is.EqualTo(BlockSize));
    Assert.That(e.ExtentBlockCount, Is.EqualTo(1u),
      "Exactly-one-block payload must not round up to 2.");
    Assert.That(r.Extract(e), Is.EqualTo(payload));
  }

  [Test, Category("Boundary")]
  public void Writer_Path_MakesItsFolders() {
    var payload = Encoding.UTF8.GetBytes("nested");
    var r = RoundTrip(w => w.AddFile("docs/sub/file.txt", payload));

    Assert.That(r.Entries.Select(e => (e.Name, e.IsDirectory)), Is.EqualTo(new[] { ("docs", true), ("docs/sub", true), ("docs/sub/file.txt", false) }));
    Assert.That(r.Extract(r.Entries[2]), Is.EqualTo(payload));
  }

  [TestCase(16)]
  [TestCase(17)]
  [TestCase(48)]
  [TestCase(49)]
  [TestCase(505)]
  [Category("Boundary")]
  public void Writer_LongName_IsKeptWhole(int length) {
    var name = string.Concat(Enumerable.Range(0, length).Select(i => (char)('a' + i % 26)));
    var r = RoundTrip(w => w.AddFile(name, "x"u8.ToArray()));

    Assert.That(r.Entries.Select(e => e.Name), Is.EqualTo(new[] { name }));
    Assert.That(r.Extract(r.Entries[0]), Is.EqualTo("x"u8.ToArray()));
  }

  [Test, Category("Boundary")]
  public void Writer_ManyFiles_AreAllThere() {
    var r = RoundTrip(w => {
      for (var i = 0; i < 300; ++i) w.AddFile($"f{i:000}", [(byte)i]);
    });

    Assert.That(r.Entries.Select(e => e.Name), Is.EquivalentTo(Enumerable.Range(0, 300).Select(i => $"f{i:000}")));
  }

  [Test, Category("Boundary")]
  public void Writer_NameThereTwice_BelongsToTheLastFile() {
    var r = RoundTrip(w => {
      w.AddFile("a", "first"u8.ToArray());
      w.AddFile("a", "other"u8.ToArray());
    });

    Assert.That(r.Entries, Has.Count.EqualTo(1));
    Assert.That(r.Extract(r.Entries[0]), Is.EqualTo("other"u8.ToArray()));
  }

  // QNX mounts a volume only if its bitmap has just the blocks it needs, which are one more from 4,096 blocks on.
  [TestCase(4050 * 512)]
  [TestCase(4052 * 512)]
  [TestCase(4054 * 512)]
  [TestCase(4056 * 512)]
  [TestCase(4058 * 512)]
  [Category("Boundary")]
  public void Writer_BitmapHasJustTheBlocksItNeeds(int length) {
    using var ms = new MemoryStream();
    var w = new Qnx4Writer();
    w.AddFile("big", new byte[length]);
    w.WriteTo(ms);
    var image = ms.ToArray();

    var root = (int)(BinaryPrimitives.ReadUInt32LittleEndian(image.AsSpan(BlockSize + 0x14)) - 1) * BlockSize;
    var bitmap = image.AsSpan(root + 2 * InodeSize, InodeSize);
    Assert.That(ReadInodeName(bitmap[..16]), Is.EqualTo(".bitmap"));
    var (size, first, count) = (BinaryPrimitives.ReadUInt32LittleEndian(bitmap[0x10..]), BinaryPrimitives.ReadUInt32LittleEndian(bitmap[0x14..]), BinaryPrimitives.ReadUInt32LittleEndian(bitmap[0x18..]));
    Assert.Multiple(() => {
      Assert.That(size * 8L * BlockSize, Is.EqualTo(image.Length));
      Assert.That(first, Is.EqualTo(3u));
      Assert.That(count, Is.EqualTo((uint)((image.Length / BlockSize + 4095) / 4096)));
      Assert.That(root, Is.EqualTo((int)(first - 1 + count) * BlockSize), "the root folder has to follow the bitmap.");
    });
  }

  [Test, Category("HappyPath")]
  public void Writer_BootBlockIsZero() {
    using var ms = new MemoryStream();
    var w = new Qnx4Writer();
    w.AddFile("a.txt", "hi"u8.ToArray());
    w.WriteTo(ms);
    var image = ms.ToArray();

    Assert.That(image.Length, Is.GreaterThanOrEqualTo(BlockSize));
    for (var i = 0; i < BlockSize; i++)
      Assert.That(image[i], Is.EqualTo(0), $"Boot block byte {i} should be zero.");
  }

  [Test, Category("HappyPath")]
  public void Writer_SystemInodesEmitted_ButNotListed() {
    using var ms = new MemoryStream();
    var w = new Qnx4Writer();
    w.AddFile("user.txt", "x"u8.ToArray());
    w.WriteTo(ms);
    var image = ms.ToArray();

    // Superblock in block 1, one block of bitmap, then the root folder: its records in the order of dinit.
    string[] expected = [".", "..", ".bitmap", ".inodes", ".boot", ".altboot", "lost+found"];
    for (var i = 0; i < expected.Length; ++i)
      Assert.That(ReadInodeName(image.AsSpan(3 * BlockSize + i * InodeSize, 16)), Is.EqualTo(expected[i]));
    Assert.That(image[3 * BlockSize + 7 * InodeSize + 0x3F], Is.Not.Zero, "QNX takes a record of zeros for the end of the folder.");
    Assert.That(image[2 * BlockSize] & 1, Is.EqualTo(1), ".bitmap byte 0 bit 0 (boot block allocated) must be set.");
    ms.Position = 0;
    Assert.That(new Qnx4Reader(ms).Entries.Select(e => e.Name), Is.EqualTo(new[] { "user.txt" }));
  }

  [Test, Category("HappyPath")]
  public void Descriptor_Create_PipesToWriter() {
    var d = new Qnx4FormatDescriptor();
    Assert.That(d, Is.InstanceOf<IArchiveCreatable>());

    var payload = "via descriptor"u8.ToArray();
    using var ms = new MemoryStream();
    d.Create(
      ms,
      [ArchiveInputInfo.InMemory("note.txt", payload)],
      new FormatCreateOptions());

    ms.Position = 0;
    var entries = d.List(ms, null);
    Assert.That(entries, Has.Count.EqualTo(1));
    Assert.That(entries[0].Name, Is.EqualTo("note.txt"));

    ms.Position = 0;
    Assert.That(d.ExtractEntryToMemory(ms, "note.txt", null), Is.EqualTo(payload));
  }

  [Test, Category("HappyPath")]
  public void Writer_ImageDetectableByDescriptor() {
    // Confirms our writer output looks like a QNX4 image to the descriptor's
    // detection rules: its root entry is the signature.
    using var ms = new MemoryStream();
    var w = new Qnx4Writer();
    w.AddFile("ping.txt", "pong"u8.ToArray());
    w.WriteTo(ms);
    var image = ms.ToArray();

    Assert.That(image[0x200 + 0x3F], Is.EqualTo(0x21), "the root has to be marked as used and cleanly unmounted.");

    var d = new Qnx4FormatDescriptor();
    Assert.That(d.MagicSignatures.Single().Offset, Is.EqualTo(0x200), "the signature is the root entry itself.");
    Assert.That(Compression.Lib.FormatDetector.DetectByMagic(image).ToString(), Is.EqualTo("Qnx4"),
      "detection has to pick our image up.");
  }

  // ── WSL-gated external validation ────────────────────────────────────────
  //
  // The Linux kernel ships a qnx4 driver (CONFIG_QNX4FS_FS). When present,
  // we can mount our image read-only and use ls/cat to confirm the image is
  // truly mountable, not just self-consistent.

  [Test, Category("ExternalInterop")]
  public void Qnx4_OurImage_MountableByLinuxKernel() {
    RequireWsl();
    // The qnx4 module historically ships with mainline Linux but is
    // deprecated since 5.8 and removed in many minimal distros. Skip if
    // unavailable so the test is informational, not flaky.
    if (!HasQnx4Module())
      Assert.Ignore(
        "WSL kernel doesn't expose the qnx4 module (CONFIG_QNX4FS_FS=n). " +
        "Validate manually on a kernel built with qnx4 support: " +
        "`sudo mount -o loop,ro -t qnx4 <img> <mnt>`.");

    var payload = "hello-from-qnx4"u8.ToArray();
    var imgPath = Path.Combine(Path.GetTempPath(), $"cwb_qnx4_{Guid.NewGuid():N}.img");
    try {
      using (var fs = File.Create(imgPath)) {
        var w = new Qnx4Writer();
        w.AddFile("greet.txt", payload);
        w.WriteTo(fs);
      }

      var wslImg = WinToWsl(imgPath);
      var mntDir = $"/tmp/cwb_qnx4_mnt_{Guid.NewGuid():N}";
      var script =
        $"set -e; sudo -n mkdir -p {mntDir}; " +
        $"sudo -n mount -o loop,ro -t qnx4 {wslImg} {mntDir}; " +
        $"ls -la {mntDir}; " +
        $"cat {mntDir}/greet.txt; " +
        $"sudo -n umount {mntDir} || true; " +
        $"sudo -n rmdir {mntDir} || true";
      var result = RunWsl(script);

      // sudo-without-password is usually required for mount — when it isn't
      // available, treat this as a soft-skip with an actionable hint.
      if (result.StdErr.Contains("password", StringComparison.OrdinalIgnoreCase) ||
          result.ExitCode == 1 && result.StdOut.Length == 0) {
        Assert.Ignore(
          "WSL mount needs passwordless sudo (NOPASSWD) for the current user. " +
          "Configure via `sudo visudo` and add `<user> ALL=(ALL) NOPASSWD: ALL` " +
          "to mount QNX4 images automatically.");
      }

      Assert.That(result.ExitCode, Is.EqualTo(0),
        $"Linux qnx4 mount rejected our image:\nstdout:\n{result.StdOut}\nstderr:\n{result.StdErr}");
      Assert.That(result.StdOut, Does.Contain("greet.txt"),
        "Mounted directory should list greet.txt.");
      Assert.That(result.StdOut, Does.Contain("hello-from-qnx4"),
        "cat should print the file payload.");
    } finally {
      try { File.Delete(imgPath); } catch { /* best effort */ }
    }
  }

  // ── helpers ──────────────────────────────────────────────────────────────

  private static string ReadInodeName(ReadOnlySpan<byte> raw) {
    var end = 0;
    while (end < raw.Length && raw[end] != 0) end++;
    return Encoding.UTF8.GetString(raw[..end]);
  }

  private static bool HasQnx4Module() {
    // qnx4 is reachable when either:
    //   - the module is already loaded (lsmod | grep)
    //   - modprobe can find it (built-but-unloaded)
    //   - /proc/filesystems advertises it (built-in)
    var probe = RunWsl(
      "lsmod 2>/dev/null | grep -qw qnx4 || " +
      "modinfo qnx4 >/dev/null 2>&1 || " +
      "grep -qw qnx4 /proc/filesystems 2>/dev/null");
    return probe.ExitCode == 0;
  }

  // Thin shims so we can keep the test self-contained without leaking
  // ExternalFsInteropTests' internals — they wrap the same patterns.

  private static void RequireWsl() {
    if (!IsWslAvailable())
      Assert.Ignore(
        "WSL not installed. Run `wsl --install` in Admin PowerShell and reboot. " +
        "On a kernel with qnx4 module support the image will mount via " +
        "`sudo mount -o loop,ro -t qnx4 <img> <mnt>`.");
  }

  private static bool IsWslAvailable() {
    if (!OperatingSystem.IsWindows()) return false;
    try {
      var psi = new System.Diagnostics.ProcessStartInfo("wsl", "--status") {
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        UseShellExecute = false,
        CreateNoWindow = true,
      };
      using var p = System.Diagnostics.Process.Start(psi);
      if (p is null) return false;
      p.WaitForExit(5_000);
      return p.ExitCode == 0;
    } catch { return false; }
  }

  private static string WinToWsl(string winPath) {
    var full = Path.GetFullPath(winPath);
    if (full.Length < 2 || full[1] != ':') return full.Replace('\\', '/');
    var drive = char.ToLowerInvariant(full[0]);
    var tail = full[2..].Replace('\\', '/');
    return $"'/mnt/{drive}{tail}'";
  }

  private static (string StdOut, string StdErr, int ExitCode) RunWsl(string linuxCommand) {
    var dq = linuxCommand.Replace("\"", "\\\"");
    var psi = new System.Diagnostics.ProcessStartInfo("wsl", $"-e bash -c \"{dq}\"") {
      RedirectStandardOutput = true,
      RedirectStandardError = true,
      UseShellExecute = false,
      CreateNoWindow = true,
    };
    using var p = System.Diagnostics.Process.Start(psi);
    if (p is null) return ("", "wsl failed to launch", -1);
    var (stdout, stderr) = p.ReadOutput();
    p.WaitForExit(30_000);
    return (stdout, stderr, p.ExitCode);
  }

  // BinaryPrimitives kept here so we can verify low-level layout in future
  // assertions without pulling Compression.Core into the test project.
  private static uint ReadLeU32(ReadOnlySpan<byte> s) => BinaryPrimitives.ReadUInt32LittleEndian(s);
}
