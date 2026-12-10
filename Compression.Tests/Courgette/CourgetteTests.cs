using System.Diagnostics;
using FileFormat.Courgette;

namespace Compression.Tests.Courgette;

/// <summary>
/// Courgette patches. The committed vectors are pairs of this repository's own test program
/// built twice (PE32, PE32+, 32-bit x86 ELF and PIE) with the patch the Chromium courgette
/// tool made between them (see Courgette/Vectors/README.md); applying must give the new
/// build byte for byte. The live test asks the real tool for fresh patches.
/// </summary>
[TestFixture]
public class CourgetteTests {
  private static readonly (string Kind, string Old, string New)[] Pairs = [
    ("pe32", "pe32.v1.exe", "pe32.v2.exe"),
    ("pe64", "pe64.v1.exe", "pe64.v2.exe"),
    ("elf32", "elf32.v1", "elf32.v2"),
    ("elf32pie", "elf32pie.v1", "elf32pie.v2"),
  ];

  private static byte[] Load(string name) {
    using var s = typeof(CourgetteTests).Assembly.GetManifestResourceStream("CourgetteVectors." + name)
      ?? throw new FileNotFoundException(name);
    using var ms = new MemoryStream();
    s.CopyTo(ms);
    return ms.ToArray();
  }

  [Test, Category("HappyPath")]
  public void Apply_GivenThePatchTheToolMade_ThenTheNewBuildComesBack([ValueSource(nameof(Pairs))] (string Kind, string Old, string New) pair) =>
    Assert.That(CourgettePatch.Apply(Load(pair.Old), Load(pair.Kind + ".courgette")), Is.EqualTo(Load(pair.New)).AsCollection);

  [Test, Category("HappyPath")]
  public void ApplyBsdiff_GivenTheToolsGbsdif42Patch_ThenTheNewBuildComesBack([ValueSource(nameof(Pairs))] (string Kind, string Old, string New) pair) =>
    Assert.That(CourgettePatch.ApplyBsdiff(Load(pair.Old), Load(pair.Kind + ".bsdiff")), Is.EqualTo(Load(pair.New)).AsCollection);

  [Test, Category("HappyPath")]
  public void ReadElements_GivenAPePatch_ThenTheElementKindAndRangeAreListed() {
    var elements = CourgettePatch.ReadElements(Load("pe32.courgette"));
    Assert.Multiple(() => {
      Assert.That(elements, Has.Count.EqualTo(1));
      Assert.That(elements[0].Kind, Is.EqualTo(1u));
      Assert.That(elements[0].BaseOffset, Is.EqualTo(0u));
      Assert.That(elements[0].BaseLength, Is.EqualTo((uint)Load("pe32.v1.exe").Length));
    });
  }

  [Test, Category("HappyPath")]
  public void Descriptor_GivenAPatch_WhenListed_ThenMetadataDescribesIt() {
    var descriptor = new CourgetteFormatDescriptor();
    using var stream = new MemoryStream(Load("elf32.courgette"));
    var dir = Path.Combine(Path.GetTempPath(), "cwb_courgette_" + Guid.NewGuid().ToString("N")[..8]);
    try {
      descriptor.Extract(stream, dir, null, null);
      var text = File.ReadAllText(Path.Combine(dir, "metadata.ini"));
      Assert.Multiple(() => {
        Assert.That(text, Does.Contain("element = elf32-x86"));
        Assert.That(text, Does.Contain("parse_status = full"));
      });
    } finally {
      try { Directory.Delete(dir, true); } catch (IOException) { }
    }
  }

  [Test, Category("RoundTrip")]
  public void Create_GivenTwoBuilds_WhenApplied_ThenTheNewBuildComesBack([ValueSource(nameof(Pairs))] (string Kind, string Old, string New) pair) {
    var patch = CourgettePatch.Create(Load(pair.Old), Load(pair.New));
    Assert.Multiple(() => {
      Assert.That(CourgettePatch.Apply(Load(pair.Old), patch), Is.EqualTo(Load(pair.New)).AsCollection);
      Assert.That(CourgettePatch.ReadElements(patch), Is.Empty);
    });
  }

  [Test, Category("Boundary")]
  public void Create_GivenEmptyAndUnrelatedFiles_ThenApplyingGivesTheNewFile() {
    var random = new byte[5000];
    new Random(9).NextBytes(random);
    foreach (var (oldFile, newFile) in new (byte[], byte[])[] { ([], []), ([], random), (random, []), ([1, 2, 3], random), (random, random) })
      Assert.That(CourgettePatch.Apply(oldFile, CourgettePatch.Create(oldFile, newFile)), Is.EqualTo(newFile).AsCollection,
        $"{oldFile.Length} -> {newFile.Length}");
  }

  [Test, Category("Exceptional")]
  public void Apply_GivenADifferentOldFile_ThenTheChecksumRefusesIt() =>
    Assert.That(() => CourgettePatch.Apply(Load("pe32.v2.exe"), Load("pe32.courgette")), Throws.InstanceOf<InvalidDataException>());

  [Test, Category("Exceptional")]
  public void Apply_GivenACorruptedPatch_ThenItIsRefused() {
    var patch = Load("pe64.courgette");
    patch[^20] ^= 0x5A;
    Assert.That(() => CourgettePatch.Apply(Load("pe64.v1.exe"), patch), Throws.InstanceOf<InvalidDataException>());
  }

  [Test, Category("Exceptional")]
  public void Apply_GivenATruncatedPatch_ThenItIsRefused() =>
    Assert.That(() => CourgettePatch.Apply(Load("elf32.v1"), Load("elf32.courgette")[..40]), Throws.InstanceOf<InvalidDataException>());

  [Test, Category("Exceptional")]
  public void ReadHeader_GivenTheWrongVersion_ThenItIsRefused() {
    var patch = Load("elf32.courgette");
    patch[4] ^= 0x01;
    Assert.That(() => CourgettePatch.ReadHeader(patch), Throws.InstanceOf<InvalidDataException>());
  }

  [Test, Category("Exceptional")]
  public void ReadHeader_GivenNoMagic_ThenItIsRefused() =>
    Assert.That(() => CourgettePatch.ReadHeader("not a patch"u8.ToArray()), Throws.InstanceOf<InvalidDataException>());

  [Test, Category("Exceptional")]
  public void Descriptor_GivenGarbage_WhenListed_ThenItDoesNotThrow() {
    using var stream = new MemoryStream([0xC3, 0xDE, 0xD5, 0x03, 0x88, 0xB7, 0xCB, 0x09, 1, 2, 3]);
    Assert.That(new CourgetteFormatDescriptor().List(stream, null), Has.Count.EqualTo(1));
  }

  [Test, Category("Exceptional")]
  public void ApplyBsdiff_GivenTheWrongOldFile_ThenItIsRefused() =>
    Assert.That(() => CourgettePatch.ApplyBsdiff(Load("pe32.v2.exe"), Load("pe32.bsdiff")), Throws.InstanceOf<InvalidDataException>());

  /// <summary>
  /// The Chromium courgette tool (<c>CWB_COURGETTE</c>, a Linux binary, run through WSL on
  /// Windows) makes patches between the committed builds in both directions and between
  /// unrelated kinds; every one must apply here to the tool's own output.
  /// </summary>
  [Test, Category("ExternalInterop")]
  public void RealCourgette_GivenFreshPatches_ThenApplyingMatchesTheTool() {
    var tool = Environment.GetEnvironmentVariable("CWB_COURGETTE");
    if (string.IsNullOrWhiteSpace(tool))
      Assert.Ignore("Set CWB_COURGETTE to the courgette binary (a Linux path).");

    var work = Path.Combine(Path.GetTempPath(), "cwb_courgette_" + Guid.NewGuid().ToString("N")[..8]);
    Directory.CreateDirectory(work);
    try {
      var cases = new List<(string Old, string New)>();
      foreach (var (_, oldName, newName) in Pairs) {
        cases.Add((oldName, newName));
        cases.Add((newName, oldName));
      }
      cases.Add(("pe32.v1.exe", "pe64.v2.exe"));
      cases.Add(("elf32.v1", "elf32pie.v2"));

      foreach (var (oldName, newName) in cases) {
        File.WriteAllBytes(Path.Combine(work, "old"), Load(oldName));
        File.WriteAllBytes(Path.Combine(work, "new"), Load(newName));
        var w = OperatingSystem.IsWindows() ? FsInteropToolbox.WinToWsl(work) : work;
        var lib = Path.GetDirectoryName(Path.GetDirectoryName(tool!.Replace('\\', '/')))!.Replace('\\', '/') + "/lib";
        var (_, err, code) = Shell($"cd '{w}' && LD_LIBRARY_PATH='{lib}' '{tool}' -gen old new patch 2>/dev/null");
        Assert.That(code, Is.EqualTo(0), err);
        var applied = CourgettePatch.Apply(Load(oldName), File.ReadAllBytes(Path.Combine(work, "patch")));
        Assert.That(applied, Is.EqualTo(Load(newName)).AsCollection, $"{oldName} -> {newName}");

        // The other direction: the tool applies the patch we write.
        File.WriteAllBytes(Path.Combine(work, "ours"), CourgettePatch.Create(Load(oldName), Load(newName)));
        (_, err, code) = Shell($"cd '{w}' && LD_LIBRARY_PATH='{lib}' '{tool}' -apply old ours fromours 2>/dev/null");
        Assert.That(code, Is.EqualTo(0), err);
        Assert.That(File.ReadAllBytes(Path.Combine(work, "fromours")), Is.EqualTo(Load(newName)).AsCollection, $"tool on ours, {oldName} -> {newName}");
      }
    } finally {
      try { Directory.Delete(work, true); } catch (IOException) { }
    }
  }

  private static (string Out, string Err, int Code) Shell(string command) {
    if (OperatingSystem.IsWindows())
      return FsInteropToolbox.RunWsl(command);
    var psi = new ProcessStartInfo("bash") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
    psi.ArgumentList.Add("-c");
    psi.ArgumentList.Add(command);
    using var p = Process.Start(psi)!;
    var stdout = p.StandardOutput.ReadToEndAsync();
    var stderr = p.StandardError.ReadToEndAsync();
    p.WaitForExit();
    return (stdout.Result, stderr.Result, p.ExitCode);
  }
}
