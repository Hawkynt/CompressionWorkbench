using System.Text;
using FileFormat.Bkf;

namespace Compression.Tests.Bkf;

/// <summary>
/// NTBackup restores what we write and what we edit. Microsoft's NTBackup Restore Utility
/// (<c>ntbackup.msi</c>, the Windows Vista build of NTBackup) runs under wine; its restore wizard is
/// driven on a private X display by <c>tools/foreign-os-oracles/ntbackup/ntbackup-restore.sh</c>.
/// <see cref="GivenTheRestoreSet_WhenExported_ThenEachBackupReadsBackThroughUs"/> writes the backups
/// into <c>CWB_BKF_EXPORT</c>; after NTBackup restored each one into
/// <c>&lt;CWB_BKF_RESTORED&gt;/&lt;backup name&gt;</c>, the other tests check what it put back.
/// </summary>
/// <remarks>
/// Under wine 9.0 NTBackup catalogs both backups, shows their tree, and recreates every folder and
/// every file name, but it writes file data through kernel32's BackupWrite, which wine does not
/// implement: the files come out empty. The byte comparison therefore runs only where the restore
/// wrote data (NTBackup on Windows).
/// </remarks>
[TestFixture]
[Category("OsIntegration")]
public sealed class BkfNtbackupRestoreTests {
  private static readonly DateTime When = new(2004, 5, 6, 7, 8, 10);

  private static byte[] Text(string s) => Encoding.ASCII.GetBytes(s);

  /// <summary>A backup our writer made: folders, an empty file, a file over several logical blocks.</summary>
  private static readonly Dictionary<string, byte[]> Fresh = new() {
    ["readme.txt"] = Text("written by CompressionWorkbench\r\n"),
    ["empty.dat"] = [],
    ["docs/long.bin"] = [.. Enumerable.Range(0, 5000).Select(i => (byte)(i * 7 % 256))],
    ["docs/deep/note.txt"] = Text("three levels down\r\n"),
  };

  /// <summary>The same backup after an edit: one file added, one removed.</summary>
  private static Dictionary<string, byte[]> Edited() {
    var d = new Dictionary<string, byte[]>(Fresh) { ["docs/added.txt"] = Text("added by an edit\r\n") };
    d.Remove("docs/deep/note.txt");
    return d;
  }

  private static byte[] Build(Dictionary<string, byte[]> files)
    => BkfWriter.Build(files.Select(kv => new BkfWriter.Item(kv.Key, kv.Value, false, When)));

  private static void Backups(out byte[] fresh, out byte[] edited) {
    fresh = Build(Fresh);
    using var ms = new MemoryStream();
    ms.Write(fresh);
    BkfEditor.AddFile(ms, "docs/added.txt", Edited()["docs/added.txt"], When);
    BkfEditor.Remove(ms, "docs/deep/note.txt");
    edited = ms.ToArray();
  }

  [Test]
  public void GivenTheRestoreSet_WhenExported_ThenEachBackupReadsBackThroughUs() {
    var dir = Environment.GetEnvironmentVariable("CWB_BKF_EXPORT");
    if (string.IsNullOrEmpty(dir)) Assert.Ignore("CWB_BKF_EXPORT is not set.");
    Directory.CreateDirectory(dir);
    Backups(out var fresh, out var edited);
    File.WriteAllBytes(Path.Combine(dir, "fresh.bkf"), fresh);
    File.WriteAllBytes(Path.Combine(dir, "edited.bkf"), edited);

    Assert.That(Read(fresh), Is.EquivalentTo(Fresh));
    Assert.That(Read(edited), Is.EquivalentTo(Edited()));
  }

  private static Dictionary<string, byte[]>? Restored(string backup, out Dictionary<string, byte[]> expected) {
    expected = backup == "fresh" ? Fresh : Edited();
    var root = Environment.GetEnvironmentVariable("CWB_BKF_RESTORED");
    if (string.IsNullOrEmpty(root) || !Directory.Exists(Path.Combine(root, backup))) return null;
    var dir = Path.Combine(root, backup);
    return Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)
      .ToDictionary(f => Path.GetRelativePath(dir, f).Replace('\\', '/'), File.ReadAllBytes);
  }

  [TestCase("fresh")]
  [TestCase("edited")]
  public void GivenNtbackupRestoredOurBackup_WhenTheTreeIsCompared_ThenEveryFileIsBackUnderItsName(string backup) {
    if (Restored(backup, out var expected) is not { } restored) {
      Assert.Ignore("CWB_BKF_RESTORED holds no NTBackup restore of " + backup);
      return;
    }

    Assert.That(restored.Keys, Is.EquivalentTo(expected.Keys));
  }

  [TestCase("fresh")]
  [TestCase("edited")]
  public void GivenNtbackupRestoredOurBackup_WhenTheFilesAreCompared_ThenEveryFileCameBackByteForByte(string backup) {
    if (Restored(backup, out var expected) is not { } restored) {
      Assert.Ignore("CWB_BKF_RESTORED holds no NTBackup restore of " + backup);
      return;
    }

    if (restored.Values.All(v => v.Length == 0))
      Assert.Ignore("NTBackup created every file empty (under wine, which lacks BackupWrite); the data was not restored.");
    foreach (var (name, data) in expected)
      Assert.That(restored[name], Is.EqualTo(data), name);
  }

  private static Dictionary<string, byte[]> Read(byte[] bkf) {
    using var r = new BkfReader(new MemoryStream(bkf));
    return r.Entries.Where(e => !e.IsDirectory).ToDictionary(e => e.Name, r.Extract);
  }
}
