using Compression.Registry;
using FileFormat.ExePackers;

namespace Compression.Tests.ExePackers;

/// <summary>
/// The pseudo-archive descriptors over the RLPack, WinUpack, BeRoEXEPacker and PECompact
/// handlers. Real samples come from the public chesvectain/PackingData corpus
/// (<c>CWB_PACKINGDATA</c> = a checkout); they are third-party programs and not committed.
/// </summary>
[TestFixture]
public class PackedExecutableDescriptorTests {
  private static readonly (string Folder, Func<IArchiveFormatOperations> Create, string Id)[] Packers = [
    ("RLPack", () => new RlPackFormatDescriptor(), "RlPack"),
    ("WinUpack", () => new WinUpackFormatDescriptor(), "WinUpack"),
    ("BeRoEXEPacker", () => new BeRoExePackerFormatDescriptor(), "BeRoExePacker"),
    ("PECompact", () => new PeCompactFormatDescriptor(), "PeCompact"),
  ];

  private static IEnumerable<TestCaseData> Cases() =>
    Packers.Select(p => new TestCaseData(p.Folder, p.Create, p.Id).SetArgDisplayNames(p.Id));

  [TestCaseSource(nameof(Cases)), Category("Exceptional")]
  public void List_GivenBytesThatAreNotAnExecutable_ThenTheFormatIsRefused(string folder, Func<IArchiveFormatOperations> create, string id) {
    using var stream = new MemoryStream("not an executable at all"u8.ToArray());
    Assert.That(() => create().List(stream, null), Throws.InstanceOf<InvalidDataException>());
  }

  [TestCaseSource(nameof(Cases)), Category("Exceptional")]
  public void List_GivenAnEmptyStream_ThenTheFormatIsRefused(string folder, Func<IArchiveFormatOperations> create, string id) {
    using var stream = new MemoryStream();
    Assert.That(() => create().List(stream, null), Throws.InstanceOf<InvalidDataException>());
  }

  [TestCaseSource(nameof(Cases)), Category("HappyPath")]
  public void Id_GivenTheDescriptor_ThenItMatchesTheClassName(string folder, Func<IArchiveFormatOperations> create, string id) {
    var descriptor = (IFormatDescriptor)create();
    Assert.Multiple(() => {
      Assert.That(descriptor.Id, Is.EqualTo(id));
      Assert.That(descriptor.Capabilities.HasFlag(FormatCapabilities.CanCreate), Is.False, "packed executables are never written");
    });
  }

  [TestCaseSource(nameof(Cases)), Category("ExternalInterop")]
  public void List_GivenRealSamples_ThenThePayloadAndMetadataAreListed(string folder, Func<IArchiveFormatOperations> create, string id) {
    var root = Environment.GetEnvironmentVariable("CWB_PACKINGDATA");
    if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(Path.Combine(root, "PackingData", folder)))
      Assert.Ignore("Set CWB_PACKINGDATA to a chesvectain/PackingData checkout.");

    var descriptor = create();
    int listed = 0, decompressed = 0;
    foreach (var path in Directory.EnumerateFiles(Path.Combine(root!, "PackingData", folder)).Order().Take(20)) {
      byte[] bytes;
      try { bytes = File.ReadAllBytes(path); } catch (IOException) { continue; } catch (UnauthorizedAccessException) { continue; }
      using var stream = new MemoryStream(bytes);
      List<ArchiveEntryInfo> entries;
      try {
        entries = descriptor.List(stream, null);
      } catch (InvalidDataException) {
        continue; // a sample the handler does not recognise is not this format
      }
      ++listed;
      Assert.That(entries.Any(e => e.Name == "metadata.ini"), Is.True, Path.GetFileName(path));
      if (entries.Any(e => e.Name == "decompressed_payload.bin"))
        ++decompressed;

      var dir = Path.Combine(Path.GetTempPath(), "cwb_packed_" + Guid.NewGuid().ToString("N")[..8]);
      try {
        stream.Position = 0;
        descriptor.Extract(stream, dir, null, ["metadata.ini"]);
        Assert.That(File.ReadAllText(Path.Combine(dir, "metadata.ini")), Does.Contain("level = "));
      } finally {
        try { Directory.Delete(dir, true); } catch (IOException) { }
      }
    }

    TestContext.Out.WriteLine($"{id}: listed={listed} decompressed={decompressed}");
    Assert.Multiple(() => {
      Assert.That(listed, Is.GreaterThan(0), $"{id}: no sample listed");
      Assert.That(decompressed, Is.GreaterThanOrEqualTo(listed * 3 / 4), $"{id}: {decompressed} of {listed} decompressed");
    });
  }
}
