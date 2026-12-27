using System.Security.Cryptography;
using System.Text.Json;
using FileSystem.Refs;

namespace Compression.Tests.Refs;

/// <summary>
/// ReFS volumes Windows formatted itself — Server 2022 (ReFS 3.7) and Server 2025 (ReFS 3.14),
/// each with 4 KiB clusters, 64 KiB clusters and integrity streams — captured by
/// <c>tools/foreign-os-oracles/refs-capture.ps1</c> on GitHub-hosted runners. Windows' own
/// Get-FileHash of every file is the oracle (<c>Refs/WindowsOracle/*.json</c>). The volumes are
/// Microsoft-written and not committed: set <c>CWB_REFS_WINDOWS_DIR</c> to the directory holding
/// the workflow's artifacts (<c>windows-2022/default.refs</c>, ...); each image is checked against
/// its recorded SHA-256 before use.
/// </summary>
[TestFixture]
public sealed class RefsWindowsOracleTests {

  private static readonly string[] Volumes = [
    "windows-2022-default", "windows-2022-cluster64k", "windows-2022-integrity",
    "windows-2025-default", "windows-2025-cluster64k", "windows-2025-integrity",
  ];

  private sealed record OracleFile(string Path, long Size, string Sha256);
  private sealed record Oracle(string Variant, string RefsVersion, string ImageFile, long ImageBytes, string ImageSha256, List<OracleFile> Files);

  private static Oracle Load(string volume) {
    using var resource = typeof(RefsWindowsOracleTests).Assembly.GetManifestResourceStream($"RefsWindowsOracle.{volume}.json")
                         ?? throw new InvalidOperationException($"{volume}.json is not embedded.");
    using var doc = JsonDocument.Parse(resource);
    var root = doc.RootElement;
    var image = root.GetProperty("image");
    return new Oracle(
      root.GetProperty("variant").GetString()!, root.GetProperty("refsVersion").GetString()!,
      image.GetProperty("file").GetString()!, image.GetProperty("bytes").GetInt64(), image.GetProperty("sha256").GetString()!,
      root.GetProperty("files").EnumerateArray()
        .Select(static f => new OracleFile(f.GetProperty("path").GetString()!, f.GetProperty("size").GetInt64(), f.GetProperty("sha256").GetString()!))
        .ToList());
  }

  private static string ImagePath(Oracle oracle) {
    var dir = Environment.GetEnvironmentVariable("CWB_REFS_WINDOWS_DIR");
    if (string.IsNullOrWhiteSpace(dir))
      Assert.Ignore("Set CWB_REFS_WINDOWS_DIR to the foreign-os-oracles ReFS artifacts (windows-2022/, windows-2025/).");
    var path = Path.Combine(dir!, oracle.ImageFile.Replace('/', Path.DirectorySeparatorChar));
    if (!File.Exists(path)) Assert.Ignore($"{path} is not there.");
    using (var stream = File.OpenRead(path))
      Assert.That(Convert.ToHexStringLower(SHA256.HashData(stream)), Is.EqualTo(oracle.ImageSha256), "not the captured volume");
    return path;
  }

  [Test, Category("HappyPath")]
  public void GivenTheRecordedOracles_WhenLoaded_ThenEachNamesTheFileSetWindowsHashed([ValueSource(nameof(Volumes))] string volume) {
    var oracle = Load(volume);
    Assert.Multiple(() => {
      Assert.That(oracle.Files, Has.Count.EqualTo(209));
      Assert.That(oracle.Files.Select(static f => f.Path), Does.Contain("dir1/nested/deep.txt"));
      Assert.That(oracle.RefsVersion, Is.EqualTo(volume.StartsWith("windows-2022", StringComparison.Ordinal) ? "3.7" : "3.14"));
    });
  }

  [Test, Category("ExternalFsInterop")]
  public void GivenAVolumeWindowsFormatted_WhenListedAndExtracted_ThenEveryFileHasTheBytesWindowsHashed([ValueSource(nameof(Volumes))] string volume) {
    var oracle = Load(volume);
    var image = ImagePath(oracle);
    var descriptor = new RefsFormatDescriptor();
    var outDir = Path.Combine(Path.GetTempPath(), "cwb_refs_win_" + Guid.NewGuid().ToString("N")[..8]);
    Directory.CreateDirectory(outDir);
    try {
      using var stream = File.OpenRead(image);
      var listed = descriptor.List(stream, null).Where(static e => !e.IsDirectory).ToDictionary(static e => e.Name, static e => e.OriginalSize);
      stream.Position = 0;
      descriptor.Extract(stream, outDir, null, null);
      Assert.Multiple(() => {
        foreach (var file in oracle.Files) {
          Assert.That(listed.TryGetValue(file.Path, out var size), Is.True, $"{file.Path} listed");
          Assert.That(size, Is.EqualTo(file.Size), $"{file.Path} size");
          var extracted = Path.Combine(outDir, file.Path.Replace('/', Path.DirectorySeparatorChar));
          Assert.That(File.Exists(extracted), Is.True, $"{file.Path} extracted");
          Assert.That(Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(extracted))), Is.EqualTo(file.Sha256), file.Path);
        }
      });
    } finally {
      try { Directory.Delete(outDir, recursive: true); } catch { /* best effort */ }
    }
  }

  [Test, Category("ExternalFsInterop")]
  public void GivenAVolumeWindowsFormatted_WhenAFileIsOverwrittenWithTheSameLength_ThenOnlyItsClustersChange([ValueSource(nameof(Volumes))] string volume) {
    var oracle = Load(volume);
    var source = ImagePath(oracle);
    var copy = Path.Combine(Path.GetTempPath(), "cwb_refs_over_" + Guid.NewGuid().ToString("N")[..8] + ".refs");
    File.Copy(source, copy);
    try {
      var replacement = new byte[65536];
      new Random(30).NextBytes(replacement);
      var descriptor = new RefsFormatDescriptor();
      using (var stream = File.Open(copy, FileMode.Open, FileAccess.ReadWrite)) {
        // On an integrity stream the overwrite also rewrites the per-cluster checksums in the
        // file's directory row.
        descriptor.Add(stream, [Compression.Registry.ArchiveInputInfo.InMemory("replace-me.bin", replacement)]);
      }
      var outDir = Path.Combine(Path.GetTempPath(), "cwb_refs_over_x_" + Guid.NewGuid().ToString("N")[..8]);
      try {
        using (var stream = File.OpenRead(copy)) descriptor.Extract(stream, outDir, null, null);
        Assert.Multiple(() => {
          foreach (var file in oracle.Files) {
            var bytes = File.ReadAllBytes(Path.Combine(outDir, file.Path.Replace('/', Path.DirectorySeparatorChar)));
            if (file.Path == "replace-me.bin") Assert.That(bytes, Is.EqualTo(replacement));
            else Assert.That(Convert.ToHexStringLower(SHA256.HashData(bytes)), Is.EqualTo(file.Sha256), file.Path);
          }
        });
      } finally {
        try { Directory.Delete(outDir, recursive: true); } catch { /* best effort */ }
      }
    } finally {
      File.Delete(copy);
    }
  }

  [Test, Category("ExternalFsInterop")]
  public void GivenAVolumeWindowsFormatted_WhenAFileIsClonedOntoAnother_ThenBothHoldItAndFurtherEditsOfThemAreRefused([ValueSource(nameof(Volumes))] string volume) {
    var oracle = Load(volume);
    var source = ImagePath(oracle);
    var copy = Path.Combine(Path.GetTempPath(), "cwb_refs_clone_" + Guid.NewGuid().ToString("N")[..8] + ".refs");
    File.Copy(source, copy);
    var outDir = Path.Combine(Path.GetTempPath(), "cwb_refs_clone_x_" + Guid.NewGuid().ToString("N")[..8]);
    try {
      var descriptor = new RefsFormatDescriptor();
      using (var stream = File.Open(copy, FileMode.Open, FileAccess.ReadWrite)) {
        RefsOfflineBlockCloner.CloneWholeFile(stream, "clone-source.bin", "clone-destination.bin");
        stream.Position = 0;
        var cloned = SHA256.HashData(stream);
        // Either edit would reach into the other file's clusters.
        Assert.Throws<NotSupportedException>(() => descriptor.Add(stream, [Compression.Registry.ArchiveInputInfo.InMemory("clone-destination.bin", new byte[262144])]));
        Assert.Throws<NotSupportedException>(() => descriptor.Remove(stream, ["clone-source.bin"]));
        stream.Position = 0;
        Assert.That(SHA256.HashData(stream), Is.EqualTo(cloned), "a refused edit leaves the image unchanged");
        var metadata = RefsMetadataReader.Open(stream);
        Assert.That(new RefsMetadataGraph(stream, metadata).FindStaleReferences(), Is.Empty);
        stream.Position = 0;
        descriptor.Extract(stream, outDir, null, null);
      }
      var expected = oracle.Files.ToDictionary(static f => f.Path, static f => f.Sha256);
      expected["clone-destination.bin"] = expected["clone-source.bin"];
      Assert.Multiple(() => {
        foreach (var (path, sha256) in expected)
          Assert.That(Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Path.Combine(outDir, path.Replace('/', Path.DirectorySeparatorChar))))), Is.EqualTo(sha256), path);
      });
    } finally {
      File.Delete(copy);
      try { Directory.Delete(outDir, recursive: true); } catch { /* best effort */ }
    }
  }

  [Test, Category("ExternalFsInterop")]
  public void GivenAVolumeWindowsFormatted_WhenAFileIsRenamed_ThenOnlyItsNameChanges([ValueSource(nameof(Volumes))] string volume) {
    var oracle = Load(volume);
    var source = ImagePath(oracle);
    var copy = Path.Combine(Path.GetTempPath(), "cwb_refs_ren_" + Guid.NewGuid().ToString("N")[..8] + ".refs");
    File.Copy(source, copy);
    var outDir = Path.Combine(Path.GetTempPath(), "cwb_refs_ren_x_" + Guid.NewGuid().ToString("N")[..8]);
    try {
      var descriptor = new RefsFormatDescriptor();
      using (var stream = File.Open(copy, FileMode.Open, FileAccess.ReadWrite)) {
        var before = SHA256.HashData(stream);
        stream.Position = 0;
        Assert.Throws<IOException>(() => descriptor.Rename(stream, "rename-me.txt", "SMALL.TXT"), "an existing name, case-insensitively");
        stream.Position = 0;
        Assert.That(SHA256.HashData(stream), Is.EqualTo(before), "a refused rename leaves the image unchanged");
        descriptor.Rename(stream, "rename-me.txt", "renamed.txt");
      }
      using (var stream = File.OpenRead(copy)) descriptor.Extract(stream, outDir, null, null);
      Assert.Multiple(() => {
        Assert.That(File.Exists(Path.Combine(outDir, "rename-me.txt")), Is.False);
        foreach (var file in oracle.Files) {
          var name = file.Path == "rename-me.txt" ? "renamed.txt" : file.Path;
          var bytes = File.ReadAllBytes(Path.Combine(outDir, name.Replace('/', Path.DirectorySeparatorChar)));
          Assert.That(Convert.ToHexStringLower(SHA256.HashData(bytes)), Is.EqualTo(file.Sha256), name);
        }
      });
    } finally {
      File.Delete(copy);
      try { Directory.Delete(outDir, recursive: true); } catch { /* best effort */ }
    }
  }

  [Test, Category("ExternalFsInterop")]
  public void GivenAVolumeWindowsFormatted_WhenAFileIsRemoved_ThenItIsGoneItsClustersAreFreeAndTheRestIsIntact([ValueSource(nameof(Volumes))] string volume) {
    var oracle = Load(volume);
    var source = ImagePath(oracle);
    var copy = Path.Combine(Path.GetTempPath(), "cwb_refs_rm_" + Guid.NewGuid().ToString("N")[..8] + ".refs");
    File.Copy(source, copy);
    var outDir = Path.Combine(Path.GetTempPath(), "cwb_refs_rm_x_" + Guid.NewGuid().ToString("N")[..8]);
    try {
      var descriptor = new RefsFormatDescriptor();
      // Every volume kind must apply (Windows accepted all six).
      using (var stream = File.Open(copy, FileMode.Open, FileAccess.ReadWrite))
        descriptor.Remove(stream, ["remove-me.bin"]);
      using (var stream = File.OpenRead(copy)) descriptor.Extract(stream, outDir, null, null);
      Assert.Multiple(() => {
        Assert.That(File.Exists(Path.Combine(outDir, "remove-me.bin")), Is.False);
        foreach (var file in oracle.Files.Where(static f => f.Path != "remove-me.bin")) {
          var bytes = File.ReadAllBytes(Path.Combine(outDir, file.Path.Replace('/', Path.DirectorySeparatorChar)));
          Assert.That(Convert.ToHexStringLower(SHA256.HashData(bytes)), Is.EqualTo(file.Sha256), file.Path);
        }
      });
    } finally {
      File.Delete(copy);
      try { Directory.Delete(outDir, recursive: true); } catch { /* best effort */ }
    }
  }

  [Test, Category("ExternalFsInterop")]
  public void GivenAVolumeWindowsFormatted_WhenAFileIsReplacedByALongerThenAShorterOne_ThenEachIsReadBackAndTheRestIsIntact(
      [ValueSource(nameof(Volumes))] string volume) {
    var oracle = Load(volume);
    var source = ImagePath(oracle);
    var copy = Path.Combine(Path.GetTempPath(), "cwb_refs_rs_" + Guid.NewGuid().ToString("N")[..8] + ".refs");
    File.Copy(source, copy);
    try {
      var descriptor = new RefsFormatDescriptor();
      foreach (var length in new[] { 300000, 20000 }) {
        var replacement = new byte[length];
        new Random(length).NextBytes(replacement);
        using (var stream = File.Open(copy, FileMode.Open, FileAccess.ReadWrite)) {
          // Proven layouts must apply; the refusal left (on 3.7 integrity, the grown file's
          // extents moved to a page, which a further replacement does not rewrite) must leave
          // the image unchanged.
          if (volume != "windows-2022-default") {
            var before = SHA256.HashData(stream);
            stream.Position = 0;
            try {
              descriptor.Add(stream, [Compression.Registry.ArchiveInputInfo.InMemory("replace-me.bin", replacement)]);
            } catch (NotSupportedException refused) when (volume == "windows-2022-integrity" && length == 20000) {
              TestContext.Out.WriteLine($"{volume}: resize to {length} refused: {refused.Message}");
              stream.Position = 0;
              Assert.That(SHA256.HashData(stream), Is.EqualTo(before), "a refused resize leaves the image unchanged");
              continue;
            }
          } else {
            descriptor.Add(stream, [Compression.Registry.ArchiveInputInfo.InMemory("replace-me.bin", replacement)]);
          }
        }
        var outDir = Path.Combine(Path.GetTempPath(), "cwb_refs_rs_x_" + Guid.NewGuid().ToString("N")[..8]);
        try {
          using (var stream = File.OpenRead(copy)) descriptor.Extract(stream, outDir, null, null);
          Assert.Multiple(() => {
            foreach (var file in oracle.Files) {
              var bytes = File.ReadAllBytes(Path.Combine(outDir, file.Path.Replace('/', Path.DirectorySeparatorChar)));
              if (file.Path == "replace-me.bin") Assert.That(bytes, Is.EqualTo(replacement), $"replace-me.bin at {length} bytes");
              else Assert.That(Convert.ToHexStringLower(SHA256.HashData(bytes)), Is.EqualTo(file.Sha256), file.Path);
            }
          });
        } finally {
          try { Directory.Delete(outDir, recursive: true); } catch { /* best effort */ }
        }
      }
    } finally {
      File.Delete(copy);
    }
  }

  [Test, Category("ExternalFsInterop")]
  public void GivenAVolumeWindowsFormatted_WhenAFileIsRenamedToANonAsciiName_ThenItIsFoundUnderThatName([ValueSource(nameof(Volumes))] string volume) {
    var oracle = Load(volume);
    var source = ImagePath(oracle);
    var copy = Path.Combine(Path.GetTempPath(), "cwb_refs_uni_" + Guid.NewGuid().ToString("N")[..8] + ".refs");
    File.Copy(source, copy);
    try {
      const string name = "Grüße-Ωμέγα-日本.txt";
      var descriptor = new RefsFormatDescriptor();
      using (var stream = File.Open(copy, FileMode.Open, FileAccess.ReadWrite)) descriptor.Rename(stream, "rename-me.txt", name);
      using var check = File.OpenRead(copy);
      var listed = descriptor.List(check, null).Select(static e => e.Name).ToList();
      Assert.Multiple(() => {
        Assert.That(listed, Does.Contain(name));
        Assert.That(listed, Does.Not.Contain("rename-me.txt"));
        Assert.That(listed.Count(static n => !n.EndsWith('/')), Is.GreaterThanOrEqualTo(oracle.Files.Count));
      });
    } finally {
      File.Delete(copy);
    }
  }

  [Test, Category("ExternalFsInterop")]
  public void GivenAVolumeWindowsFormatted_WhenDirectoryObjectRowsAreRead_ThenTheCounterEqualsTheHighestFileNumber([ValueSource(nameof(Volumes))] string volume) {
    var oracle = Load(volume);
    using var stream = File.OpenRead(ImagePath(oracle));
    var metadata = RefsMetadataReader.Open(stream);
    var directories = 0;
    Assert.Multiple(() => {
      foreach (var row in metadata.WalkRoot(0)) {
        var oid = System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(row.Key.AsSpan(8));
        if (oid < 0x600 || RefsDirectoryRows.ObjectRow(metadata, oid) is not { } objectRow) continue;
        var reference = RefsPageReference.Parse(row.Value.AsSpan(0x20));
        var highest = metadata.WalkTree(reference, virtualAddresses: true)
          .Where(static r => r.Key.Length >= 16 && System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(r.Key) == 0x20)
          .Select(static r => System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(r.Key.AsSpan(8))).DefaultIfEmpty(0UL).Max();
        var counter = System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(objectRow.Row.Value.AsSpan(objectRow.CounterOffset));
        Assert.That(counter, Is.EqualTo(Math.Max(highest, 1UL)), $"directory 0x{oid:X} (an empty directory starts at 1)");
        ++directories;
      }
    });
    Assert.That(directories, Is.GreaterThanOrEqualTo(4), "the root and the test tree's directories carry a counter");
  }

  /// <summary>Every integrity-stream cluster of the root directory's files whose CRC32C does not match its entry, as "name#cluster".</summary>
  private static List<string> StaleClusterChecksums(Stream stream) {
    var metadata = RefsMetadataReader.Open(stream);
    var stale = new List<string>();
    var root = RefsInPlaceRename.ResolveDirectoryRoot(metadata, "");
    var buffer = new byte[metadata.ClusterSize];
    foreach (var row in metadata.WalkTree(root, virtualAddresses: true)) {
      if (row.Key.Length <= 4 || System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(row.Key) != 0x30
          || System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(row.Key.AsSpan(2)) != 1) continue;
      var name = System.Text.Encoding.Unicode.GetString(row.Key, 4, row.Key.Length - 4);
      for (uint count = 1; count <= 8; ++count) {
        var leaf = RefsExtentLeaf.Find(row.Value, count);
        if (leaf < 0 || RefsExtentLeaf.Read(row.Value, leaf) is not { } entries) continue;
        foreach (var entry in entries.Where(static e => e.IsIntegrity))
          for (var i = 0; i < entry.Run; ++i) {
            stream.Position = (long)metadata.TranslateVirtualLcn(entry.Vlcn + (ulong)i) * metadata.ClusterSize;
            stream.ReadExactly(buffer);
            if (RefsChecksum.Crc32C(buffer) != entry.Crcs![i]) stale.Add($"{name}#{entry.Vcn + i}");
          }
      }
    }
    return stale;
  }

  private static readonly string[] ManyEdits = ["add-many", "remove-many", "rename-many", "mkdir-many", "grow-many"];

  [Test, Category("ExternalFsInterop")]
  public void GivenADirectoryOverSeveralPages_WhenEdited_ThenTheListingAndTheRowCountFollow(
      [ValueSource(nameof(Volumes))] string volume, [ValueSource(nameof(ManyEdits))] string edit) {
    var oracle = Load(volume);
    var copy = Path.Combine(Path.GetTempPath(), "cwb_refs_many_" + Guid.NewGuid().ToString("N")[..8] + ".refs");
    File.Copy(ImagePath(oracle), copy);
    try {
      var descriptor = new RefsFormatDescriptor();
      var expected = oracle.Files.ToDictionary(static f => f.Path, static f => f.Sha256);
      var added = Pattern(30000);
      var grown = Pattern(70000);
      using (var stream = File.Open(copy, FileMode.Open, FileAccess.ReadWrite)) {
        var before = SHA256.HashData(stream);
        stream.Position = 0;
        try {
          switch (edit) {
            case "add-many":
              descriptor.Add(stream, [Compression.Registry.ArchiveInputInfo.InMemory("many/added.bin", added)]);
              expected["many/added.bin"] = Convert.ToHexStringLower(SHA256.HashData(added));
              break;
            case "remove-many":
              descriptor.Remove(stream, ["many/f007.txt"]);
              expected.Remove("many/f007.txt");
              break;
            case "rename-many":
              descriptor.Rename(stream, "many/f010.txt", "many/f010-renamed.txt");
              expected["many/f010-renamed.txt"] = expected["many/f010.txt"];
              expected.Remove("many/f010.txt");
              break;
            case "mkdir-many":
              descriptor.Add(stream, [new Compression.Registry.ArchiveInputInfo("many/new-folder", "many/new-folder", true)]);
              break;
            case "grow-many":
              descriptor.Add(stream, [Compression.Registry.ArchiveInputInfo.InMemory("many/f020.txt", grown)]);
              expected["many/f020.txt"] = Convert.ToHexStringLower(SHA256.HashData(grown));
              break;
          }
        } catch (NotSupportedException refused) {
          TestContext.Out.WriteLine($"{volume}: {edit} refused: {refused.Message}");
          stream.Position = 0;
          Assert.That(SHA256.HashData(stream), Is.EqualTo(before), "a refused edit leaves the image as it was");
          // ReFS 3.14 keeps the small files of "many" in their rows (resident), which are not resized.
          var expectedRefusal = oracle.RefsVersion == "3.14" && edit == "grow-many";
          Assert.That(expectedRefusal, Is.True, $"{edit} is only refused for a file kept in its row: {refused.Message}");
          return;
        }
      }
      using var check = File.OpenRead(copy);
      var metadata = RefsMetadataReader.Open(check);
      var many = RefsInPlaceRename.ResolveDirectory(metadata, "many");
      var tree = RefsDirectoryTree.Open(metadata, many.Root);
      var root = metadata.TryReadReferencedPage(many.Root, virtualAddresses: true)!;
      Assert.That(System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(root.AsSpan(0x70)), Is.EqualTo((ulong)tree.Rows.Count), "the root's row count");
      var files = new RefsNamespaceReader(metadata).ReadAll();
      if (edit == "mkdir-many") Assert.That(files.Any(static f => f.IsDirectory && f.Path == "many/new-folder"), Is.True);
      Assert.That(files.Where(static f => !f.IsDirectory && !f.Path.StartsWith("System Volume Information/", StringComparison.Ordinal)).Select(static f => f.Path).Order().ToList(), Is.EqualTo(expected.Keys.Order().ToList()), "the files listed");
      var outDir = Path.Combine(Path.GetTempPath(), "cwb_refs_many_x_" + Guid.NewGuid().ToString("N")[..8]);
      try {
        check.Position = 0;
        descriptor.Extract(check, outDir, null, null);
        Assert.Multiple(() => {
          foreach (var (path, sha) in expected)
            Assert.That(Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Path.Combine(outDir, path.Replace('/', Path.DirectorySeparatorChar))))), Is.EqualTo(sha), path);
        });
      } finally {
        try { Directory.Delete(outDir, recursive: true); } catch { /* best effort */ }
      }
    } finally {
      File.Delete(copy);
    }
  }

  [Test, Category("ExternalFsInterop")]
  public void GivenADirectoryOverSeveralPages_WhenEveryFileOfALeafIsRemoved_ThenTheLeafLeavesTheTree([ValueSource(nameof(Volumes))] string volume) {
    var oracle = Load(volume);
    var copy = Path.Combine(Path.GetTempPath(), "cwb_refs_drop_" + Guid.NewGuid().ToString("N")[..8] + ".refs");
    File.Copy(ImagePath(oracle), copy);
    try {
      var descriptor = new RefsFormatDescriptor();
      var expected = oracle.Files.ToDictionary(static f => f.Path, static f => f.Sha256);
      List<string> names;
      ulong leaf, leavesBefore;
      IReadOnlyList<ulong> slots;
      using (var s = File.OpenRead(copy)) {
        var md = RefsMetadataReader.Open(s);
        var tree = RefsDirectoryTree.Open(md, RefsInPlaceRename.ResolveDirectory(md, "many").Root);
        // The smallest leaf, not the last, holding only the name rows of files.
        (leaf, names) = tree.Leaves.SkipLast(1)
          .Select(l => (Leaf: l, Rows: tree.Rows.Where(r => r.PhysicalPageLcn == l).ToList()))
          .Where(static c => c.Rows.All(static r => r.Key.Length > 4 && System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(r.Key) == 0x00010030))
          .OrderBy(static c => c.Rows.Count)
          .Select(static c => (c.Leaf, c.Rows.Select(static r => "many/" + System.Text.Encoding.Unicode.GetString(r.Key, 4, r.Key.Length - 4)).ToList()))
          .First();
        leavesBefore = System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(md.TryReadReferencedPage(RefsInPlaceRename.ResolveDirectory(md, "many").Root, virtualAddresses: true)!.AsSpan(0x68));
        slots = new RefsMetadataGraph(s, md).GetPageSlots(leaf).ToList();
      }
      foreach (var name in names) {
        using (var stream = File.Open(copy, FileMode.Open, FileAccess.ReadWrite))
          descriptor.Remove(stream, [name]);
        expected.Remove(name);
      }
      using var check = File.OpenRead(copy);
      var metadata = RefsMetadataReader.Open(check);
      var graph = new RefsMetadataGraph(check, metadata);
      var after = RefsDirectoryTree.Open(metadata, RefsInPlaceRename.ResolveDirectory(metadata, "many").Root);
      var root = metadata.TryReadReferencedPage(RefsInPlaceRename.ResolveDirectory(metadata, "many").Root, virtualAddresses: true)!;

      Assert.Multiple(() => {
        Assert.That(after.Leaves, Does.Not.Contain(leaf), "the emptied leaf");
        Assert.That(System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(root.AsSpan(0x68)), Is.EqualTo(leavesBefore - 1).And.EqualTo((ulong)after.Leaves.Count()), "the root's leaf count");
        Assert.That(System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(root.AsSpan(0x70)), Is.EqualTo((ulong)after.Rows.Count), "the root's row count");
        Assert.That(graph.FindStaleReferences(), Is.Empty);
        Assert.That(new RefsAllocatorWriter(metadata, graph, RefsAllocatorTier.Medium, physicalAddressing: true).AreAllocated(slots, expectedAllocated: false), Is.True, "the emptied page is released");
      });
      var outDir = Path.Combine(Path.GetTempPath(), "cwb_refs_drop_x_" + Guid.NewGuid().ToString("N")[..8]);
      try {
        check.Position = 0;
        descriptor.Extract(check, outDir, null, null);
        var files = new RefsNamespaceReader(metadata).ReadAll();
        Assert.That(files.Where(static f => !f.IsDirectory && !f.Path.StartsWith("System Volume Information/", StringComparison.Ordinal)).Select(static f => f.Path).Order().ToList(), Is.EqualTo(expected.Keys.Order().ToList()), "the files listed");
        Assert.Multiple(() => {
          foreach (var (path, sha) in expected)
            Assert.That(Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Path.Combine(outDir, path.Replace('/', Path.DirectorySeparatorChar))))), Is.EqualTo(sha), path);
        });
      } finally {
        try { Directory.Delete(outDir, recursive: true); } catch { /* best effort */ }
      }
    } finally {
      File.Delete(copy);
    }
  }

  [Test, Category("ExternalFsInterop")]
  public void GivenADirectoryOverSeveralPages_WhenFilesAreAddedUntilALeafSplits_ThenEveryFileIsReadBack([ValueSource(nameof(Volumes))] string volume) {
    var oracle = Load(volume);
    var copy = Path.Combine(Path.GetTempPath(), "cwb_refs_split_" + Guid.NewGuid().ToString("N")[..8] + ".refs");
    File.Copy(ImagePath(oracle), copy);
    try {
      var descriptor = new RefsFormatDescriptor();
      var expected = oracle.Files.ToDictionary(static f => f.Path, static f => f.Sha256);
      ulong LeafCount(Stream s) {
        var md = RefsMetadataReader.Open(s);
        var page = md.TryReadReferencedPage(RefsInPlaceRename.ResolveDirectory(md, "many").Root, virtualAddresses: true)!;
        return System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(page.AsSpan(0x68));
      }
      ulong leavesBefore;
      using (var s = File.OpenRead(copy)) leavesBefore = LeafCount(s);
      // At least the 24 files the Windows check adds, and on until a leaf has split.
      for (var i = 0; i < SplitFiles || (i < 200 && LeafCountOf(copy) == leavesBefore); ++i) {
        var name = $"many/f015-{i:D3}.bin";
        var data = Pattern(5000 + i);
        using (var stream = File.Open(copy, FileMode.Open, FileAccess.ReadWrite))
          descriptor.Add(stream, [Compression.Registry.ArchiveInputInfo.InMemory(name, data)]);
        expected[name] = Convert.ToHexStringLower(SHA256.HashData(data));
      }
      ulong LeafCountOf(string path) {
        using var s = File.OpenRead(path);
        return LeafCount(s);
      }
      using var check = File.OpenRead(copy);
      Assert.That(LeafCount(check), Is.GreaterThan(leavesBefore), "a leaf was split");
      var metadata = RefsMetadataReader.Open(check);
      Assert.That(new RefsMetadataGraph(check, metadata).FindStaleReferences(), Is.Empty);
      var tree = RefsDirectoryTree.Open(metadata, RefsInPlaceRename.ResolveDirectory(metadata, "many").Root);
      var root = metadata.TryReadReferencedPage(RefsInPlaceRename.ResolveDirectory(metadata, "many").Root, virtualAddresses: true)!;
      Assert.That(System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(root.AsSpan(0x70)), Is.EqualTo((ulong)tree.Rows.Count));
      Assert.That(System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(root.AsSpan(0x68)), Is.EqualTo((ulong)tree.Leaves.Count()));
      var outDir = Path.Combine(Path.GetTempPath(), "cwb_refs_split_x_" + Guid.NewGuid().ToString("N")[..8]);
      try {
        check.Position = 0;
        descriptor.Extract(check, outDir, null, null);
        Assert.Multiple(() => {
          foreach (var (path, sha) in expected)
            Assert.That(Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Path.Combine(outDir, path.Replace('/', Path.DirectorySeparatorChar))))), Is.EqualTo(sha), path);
        });
      } finally {
        try { Directory.Delete(outDir, recursive: true); } catch { /* best effort */ }
      }
    } finally {
      File.Delete(copy);
    }
  }

  [Test, Category("ExternalFsInterop")]
  public void GivenAOnePageDirectory_WhenFilesAreAddedUntilItGrowsALevel_ThenEveryFileIsReadBack([ValueSource(nameof(Volumes))] string volume) {
    var oracle = Load(volume);
    var copy = Path.Combine(Path.GetTempPath(), "cwb_refs_grow_" + Guid.NewGuid().ToString("N")[..8] + ".refs");
    File.Copy(ImagePath(oracle), copy);
    try {
      var descriptor = new RefsFormatDescriptor();
      var expected = oracle.Files.ToDictionary(static f => f.Path, static f => f.Sha256);
      bool OnePage() {
        using var s = File.OpenRead(copy);
        var md = RefsMetadataReader.Open(s);
        return RefsDirectoryTree.Open(md, RefsInPlaceRename.ResolveDirectory(md, "dir1").Root).IsSingleLeaf;
      }
      Assert.That(OnePage(), Is.True, "dir1 starts as one page");
      var added = 0;
      for (; added < 400 && OnePage(); ++added) {
        var name = $"dir1/grow-{added:D3}.bin";
        var data = Pattern(3000 + added);
        using (var stream = File.Open(copy, FileMode.Open, FileAccess.ReadWrite))
          descriptor.Add(stream, [Compression.Registry.ArchiveInputInfo.InMemory(name, data)]);
        expected[name] = Convert.ToHexStringLower(SHA256.HashData(data));
      }
      Assert.That(OnePage(), Is.False, $"dir1 grew a level after {added} files");
      using var check = File.OpenRead(copy);
      var metadata = RefsMetadataReader.Open(check);
      Assert.That(new RefsMetadataGraph(check, metadata).FindStaleReferences(), Is.Empty);
      var reference = RefsInPlaceRename.ResolveDirectory(metadata, "dir1").Root;
      var tree = RefsDirectoryTree.Open(metadata, reference);
      var root = metadata.TryReadReferencedPage(reference, virtualAddresses: true)!;
      Assert.Multiple(() => {
        Assert.That(System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(root.AsSpan(0x70)), Is.EqualTo((ulong)tree.Rows.Count), "row count");
        Assert.That(System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(root.AsSpan(0x68)), Is.EqualTo((ulong)tree.Leaves.Count()), "leaf count");
      });
      var outDir = Path.Combine(Path.GetTempPath(), "cwb_refs_grow_x_" + Guid.NewGuid().ToString("N")[..8]);
      try {
        check.Position = 0;
        descriptor.Extract(check, outDir, null, null);
        Assert.Multiple(() => {
          foreach (var (path, sha) in expected)
            Assert.That(Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Path.Combine(outDir, path.Replace('/', Path.DirectorySeparatorChar))))), Is.EqualTo(sha), path);
        });
      } finally {
        try { Directory.Delete(outDir, recursive: true); } catch { /* best effort */ }
      }
    } finally {
      File.Delete(copy);
    }
  }

  /// <summary>Enough 5 KB files sorting into one leaf of "many" to split it on every volume kind.</summary>
  private const int SplitFiles = 24;

  /// <summary>Every Medium Allocator row by key: its upper index word and whether its key lies inside its value.</summary>
  private static Dictionary<string, (uint Tag, bool KeyInValue)> MediumRowForms(Stream stream) {
    var metadata = RefsMetadataReader.Open(stream);
    var graph = new RefsMetadataGraph(stream, metadata);
    var forms = new Dictionary<string, (uint, bool)>();
    foreach (var page in metadata.WalkRoot(1).Select(static r => r.PhysicalPageLcn).Distinct())
      foreach (var row in RefsPageEditor.ReadRows(graph.ReadPage(page)).Rows)
        forms[Convert.ToHexString(row.Key)] = (row.EncodedIndex & 0xFFFF0000u, row.KeyInValue);
    return forms;
  }

  private static (ulong Header, ulong Rows) MediumFreeCounts(Stream stream) {
    var metadata = RefsMetadataReader.Open(stream);
    var counts = new RefsAllocatorWriter(metadata, new RefsMetadataGraph(stream, metadata), RefsAllocatorTier.Medium, physicalAddressing: true).FreeCounts();
    Assert.That(counts, Is.Not.Null, "the Medium Allocator's root keeps a free count");
    return counts!.Value;
  }

  private static byte[] Pattern(int length) {
    var bytes = new byte[length];
    for (var i = 0; i < length; ++i) bytes[i] = (byte)(i * 31 + (i >> 9));
    return bytes;
  }

  [Test, Category("ExternalFsInterop")]
  public void GivenAFileGrownPastItsRecord_WhenRead_ThenEveryFileMatches([ValueSource(nameof(Volumes))] string volume) {
    // 300 000 bytes: on the 3.7 integrity volume the entries (with a CRC32C per cluster) outgrow
    // the record's leaf and move to a page of their own; elsewhere the leaf takes them.
    var oracle = Load(volume);
    var copy = Path.Combine(Path.GetTempPath(), "cwb_refs_page_" + Guid.NewGuid().ToString("N")[..8] + ".refs");
    File.Copy(ImagePath(oracle), copy);
    var outDir = Path.Combine(Path.GetTempPath(), "cwb_refs_page_x_" + Guid.NewGuid().ToString("N")[..8]);
    try {
      var descriptor = new RefsFormatDescriptor();
      var grown = Pattern(300000);
      var expected = oracle.Files.ToDictionary(static f => f.Path, static f => f.Sha256);
      expected["replace-me.bin"] = Convert.ToHexStringLower(SHA256.HashData(grown));
      using (var stream = File.Open(copy, FileMode.Open, FileAccess.ReadWrite))
        descriptor.Add(stream, [Compression.Registry.ArchiveInputInfo.InMemory("replace-me.bin", grown)]);
      using var check = File.OpenRead(copy);
      var metadata = RefsMetadataReader.Open(check);
      Assert.That(new RefsMetadataGraph(check, metadata).FindStaleReferences(), Is.Empty);
      Assert.That(StaleClusterChecksums(check), Is.Empty, "integrity-stream cluster checksums");
      check.Position = 0;
      descriptor.Extract(check, outDir, null, null);
      Assert.Multiple(() => {
        foreach (var (path, sha) in expected)
          Assert.That(Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Path.Combine(outDir, path.Replace('/', Path.DirectorySeparatorChar))))), Is.EqualTo(sha), path);
      });
    } finally {
      try { Directory.Delete(outDir, recursive: true); } catch { /* best effort */ }
      File.Delete(copy);
    }
  }

  [Test, Category("ExternalFsInterop")]
  public void GivenTheMegabyteFile_WhenRemoved_ThenItsClustersAndAnyExtentPageAreReleased([ValueSource(nameof(Volumes))] string volume) {
    // data-1m.bin: on the 3.7 integrity volume Windows keeps its 256 checksummed entries in a page.
    var oracle = Load(volume);
    var copy = Path.Combine(Path.GetTempPath(), "cwb_refs_rmpage_" + Guid.NewGuid().ToString("N")[..8] + ".refs");
    File.Copy(ImagePath(oracle), copy);
    try {
      IReadOnlyList<ulong> page;
      using (var s = File.OpenRead(copy)) {
        var md = RefsMetadataReader.Open(s);
        var row = md.WalkTree(RefsInPlaceRename.ResolveDirectoryRoot(md, ""), true)
          .Single(static r => r.Key.Length > 4 && System.Text.Encoding.Unicode.GetString(r.Key, 4, r.Key.Length - 4) == "data-1m.bin");
        page = RefsExtentLeaf.IndirectPage(row.Value).Select(md.TranslateVirtualLcn).ToList();
      }
      if (volume == "windows-2022-integrity") Assert.That(page, Is.Not.Empty, "the extents live in a page");
      using (var stream = File.Open(copy, FileMode.Open, FileAccess.ReadWrite))
        new RefsFormatDescriptor().Remove(stream, ["data-1m.bin"]);
      using var check = File.OpenRead(copy);
      var metadata = RefsMetadataReader.Open(check);
      var graph = new RefsMetadataGraph(check, metadata);
      Assert.Multiple(() => {
        Assert.That(graph.FindStaleReferences(), Is.Empty);
        Assert.That(new RefsNamespaceReader(metadata).ReadAll().Any(static f => f.Path == "data-1m.bin"), Is.False);
        if (page.Count > 0)
          Assert.That(new RefsAllocatorWriter(metadata, graph, RefsAllocatorTier.Medium, physicalAddressing: true).AreAllocated(page, expectedAllocated: false), Is.True, "the extent page is released");
      });
    } finally {
      File.Delete(copy);
    }
  }

  [Category("ExternalFsInterop")]
  [TestCase(1500)]
  [TestCase(3)]
  [TestCase(1)]
  public void GivenASmallFileOfMany_WhenReplaced_ThenEveryFileMatches(int length) {
    // On ReFS 3.14 "many"'s small files are kept in their rows; 1 500 bytes stays there, as on
    // Windows Server 2025, and so does a shorter file.
    foreach (var volume in Volumes) {
      var oracle = Load(volume);
      var copy = Path.Combine(Path.GetTempPath(), "cwb_refs_res_" + Guid.NewGuid().ToString("N")[..8] + ".refs");
      File.Copy(ImagePath(oracle), copy);
      var outDir = Path.Combine(Path.GetTempPath(), "cwb_refs_res_x_" + Guid.NewGuid().ToString("N")[..8]);
      try {
        var data = Pattern(length);
        var expected = oracle.Files.ToDictionary(static f => f.Path, static f => f.Sha256);
        expected["many/f021.txt"] = Convert.ToHexStringLower(SHA256.HashData(data));
        bool wasResident;
        using (var stream = File.Open(copy, FileMode.Open, FileAccess.ReadWrite)) {
          wasResident = new RefsNamespaceReader(RefsMetadataReader.Open(stream)).ReadAll().Single(static f => f.Path == "many/f021.txt").IsResident;
          stream.Position = 0;
          new RefsFormatDescriptor().Add(stream, [Compression.Registry.ArchiveInputInfo.InMemory("many/f021.txt", data)]);
        }
        using var check = File.OpenRead(copy);
        var metadata = RefsMetadataReader.Open(check);
        Assert.That(new RefsMetadataGraph(check, metadata).FindStaleReferences(), Is.Empty, volume);
        if (wasResident)
          Assert.That(new RefsNamespaceReader(metadata).ReadAll().Single(static f => f.Path == "many/f021.txt").IsResident, Is.True, $"{volume}: kept in its row");
        check.Position = 0;
        new RefsFormatDescriptor().Extract(check, outDir, null, null);
        Assert.Multiple(() => {
          foreach (var (path, sha) in expected)
            Assert.That(Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Path.Combine(outDir, path.Replace('/', Path.DirectorySeparatorChar))))), Is.EqualTo(sha), $"{volume}: {path}");
        });
      } finally {
        try { Directory.Delete(outDir, recursive: true); } catch { /* best effort */ }
        File.Delete(copy);
      }
    }
  }

  private static readonly string[] Edits = ["none", "overwrite", "grow", "shrink", "rename", "rename-unicode", "remove", "add", "mkdir", "add-many", "remove-many", "rename-many", "mkdir-many", "grow-many"];

  [Test, Category("ExternalFsInterop")]
  public void GivenAVolumeWindowsFormatted_WhenAnyEditIsMade_ThenEveryPageReferenceChecksumStillMatches(
      [ValueSource(nameof(Volumes))] string volume, [ValueSource(nameof(Edits))] string edit) {
    var oracle = Load(volume);
    var source = ImagePath(oracle);
    var copy = Path.Combine(Path.GetTempPath(), "cwb_refs_ck_" + Guid.NewGuid().ToString("N")[..8] + ".refs");
    File.Copy(source, copy);
    try {
      var descriptor = new RefsFormatDescriptor();
      (ulong Header, ulong Rows) before;
      Dictionary<string, (uint Tag, bool KeyInValue)> formsBefore;
      using (var original = File.OpenRead(source)) {
        before = MediumFreeCounts(original);
        original.Position = 0;
        formsBefore = MediumRowForms(original);
      }
      using (var stream = File.Open(copy, FileMode.Open, FileAccess.ReadWrite)) {
        try {
          switch (edit) {
            case "overwrite": descriptor.Add(stream, [Compression.Registry.ArchiveInputInfo.InMemory("replace-me.bin", Pattern(65536))]); break;
            case "grow": descriptor.Add(stream, [Compression.Registry.ArchiveInputInfo.InMemory("replace-me.bin", Pattern(300000))]); break;
            case "shrink": descriptor.Add(stream, [Compression.Registry.ArchiveInputInfo.InMemory("replace-me.bin", Pattern(20000))]); break;
            case "rename": descriptor.Rename(stream, "rename-me.txt", "renamed.txt"); break;
            case "rename-unicode": descriptor.Rename(stream, "rename-me.txt", "Grüße-日本.txt"); break;
            case "remove": descriptor.Remove(stream, ["remove-me.bin"]); break;
            case "add": descriptor.Add(stream, [Compression.Registry.ArchiveInputInfo.InMemory("added.bin", Pattern(30000))]); break;
            case "mkdir": descriptor.Add(stream, [new Compression.Registry.ArchiveInputInfo("new-folder", "new-folder", true)]); break;
            // "many" holds 200 files over several leaf pages under one inner root.
            case "add-many": descriptor.Add(stream, [Compression.Registry.ArchiveInputInfo.InMemory("many/added.bin", Pattern(30000))]); break;
            case "remove-many": descriptor.Remove(stream, ["many/f007.txt"]); break;
            case "rename-many": descriptor.Rename(stream, "many/f010.txt", "many/f010-renamed.txt"); break;
            case "mkdir-many": descriptor.Add(stream, [new Compression.Registry.ArchiveInputInfo("many/new-folder", "many/new-folder", true)]); break;
            case "grow-many": descriptor.Add(stream, [Compression.Registry.ArchiveInputInfo.InMemory("many/f020.txt", Pattern(70000))]); break;
          }
        } catch (NotSupportedException refused) {
          Assert.Ignore($"{edit} refused on {volume}: {refused.Message}");
        }
      }
      using var check = File.OpenRead(copy);
      var stale = new RefsMetadataGraph(check, RefsMetadataReader.Open(check)).FindStaleReferences();
      Assert.That(stale, Is.Empty, $"{edit} on {volume} left stale page-reference checksums");
      Assert.That(StaleClusterChecksums(check), Is.Empty, $"{edit} on {volume} left integrity-stream cluster checksums that do not match");
      var after = MediumFreeCounts(check);
      Assert.That((long)after.Header - (long)before.Header, Is.EqualTo((long)after.Rows - (long)before.Rows),
        $"{edit} on {volume}: the Medium Allocator's free count moves with its rows");
      check.Position = 0;
      Assert.That(MediumRowForms(check), Is.EquivalentTo(formsBefore), $"{edit} on {volume}: Medium Allocator rows keep their index words and stored form");
    } finally {
      File.Delete(copy);
    }
  }

  [Test, Category("ExternalFsInterop")]
  public void GivenAVolumeWindowsFormatted_WhenADirectoryIsCreated_ThenItIsListedAndTheRestIsIntact([ValueSource(nameof(Volumes))] string volume) {
    var oracle = Load(volume);
    var source = ImagePath(oracle);
    var copy = Path.Combine(Path.GetTempPath(), "cwb_refs_mkdir_" + Guid.NewGuid().ToString("N")[..8] + ".refs");
    File.Copy(source, copy);
    var outDir = Path.Combine(Path.GetTempPath(), "cwb_refs_mkdir_x_" + Guid.NewGuid().ToString("N")[..8]);
    try {
      var descriptor = new RefsFormatDescriptor();
      using (var stream = File.Open(copy, FileMode.Open, FileAccess.ReadWrite)) {
        var before = SHA256.HashData(stream);
        stream.Position = 0;
        descriptor.Add(stream, [new Compression.Registry.ArchiveInputInfo("new-folder", "new-folder", true)]);
        stream.Position = 0;
        Assert.That(SHA256.HashData(stream), Is.Not.EqualTo(before));
      }
      using (var stream = File.OpenRead(copy)) {
        var listed = descriptor.List(stream, null);
        Assert.That(listed.Any(static e => e.IsDirectory && e.Name == "new-folder"), Is.True, "the new directory is listed");
        stream.Position = 0;
        descriptor.Extract(stream, outDir, null, null);
      }
      Assert.Multiple(() => {
        Assert.That(Directory.Exists(Path.Combine(outDir, "new-folder")), Is.True);
        foreach (var file in oracle.Files) {
          var bytes = File.ReadAllBytes(Path.Combine(outDir, file.Path.Replace('/', Path.DirectorySeparatorChar)));
          Assert.That(Convert.ToHexStringLower(SHA256.HashData(bytes)), Is.EqualTo(file.Sha256), file.Path);
        }
      });
    } finally {
      File.Delete(copy);
      try { Directory.Delete(outDir, recursive: true); } catch { /* best effort */ }
    }
  }

  [Test, Category("ExternalFsInterop")]
  public void GivenAVolumeWindowsFormatted_WhenANewFileIsAdded_ThenItIsReadBackAndTheRestIsIntact([ValueSource(nameof(Volumes))] string volume) {
    var oracle = Load(volume);
    var source = ImagePath(oracle);
    var copy = Path.Combine(Path.GetTempPath(), "cwb_refs_add_" + Guid.NewGuid().ToString("N")[..8] + ".refs");
    File.Copy(source, copy);
    var outDir = Path.Combine(Path.GetTempPath(), "cwb_refs_add_x_" + Guid.NewGuid().ToString("N")[..8]);
    try {
      var added = new byte[30000];
      new Random(34).NextBytes(added);
      var descriptor = new RefsFormatDescriptor();
      using (var stream = File.Open(copy, FileMode.Open, FileAccess.ReadWrite)) {
        var before = SHA256.HashData(stream);
        stream.Position = 0;
        descriptor.Add(stream, [Compression.Registry.ArchiveInputInfo.InMemory("added.bin", added)]);
        stream.Position = 0;
        Assert.That(SHA256.HashData(stream), Is.Not.EqualTo(before));
      }
      using (var stream = File.OpenRead(copy)) descriptor.Extract(stream, outDir, null, null);
      Assert.Multiple(() => {
        Assert.That(File.ReadAllBytes(Path.Combine(outDir, "added.bin")), Is.EqualTo(added));
        foreach (var file in oracle.Files) {
          var bytes = File.ReadAllBytes(Path.Combine(outDir, file.Path.Replace('/', Path.DirectorySeparatorChar)));
          Assert.That(Convert.ToHexStringLower(SHA256.HashData(bytes)), Is.EqualTo(file.Sha256), file.Path);
        }
      });
    } finally {
      File.Delete(copy);
      try { Directory.Delete(outDir, recursive: true); } catch { /* best effort */ }
    }
  }

  [Test, Category("ExternalFsInterop")]
  public void GivenAVolumeWindowsFormatted_WhenAnEditIsAsked_ThenItIsRefusedAndTheImageIsUnchanged([ValueSource(nameof(Volumes))] string volume) {
    var oracle = Load(volume);
    var source = ImagePath(oracle);
    var copy = Path.Combine(Path.GetTempPath(), "cwb_refs_edit_" + Guid.NewGuid().ToString("N")[..8] + ".refs");
    File.Copy(source, copy);
    try {
      var descriptor = new RefsFormatDescriptor();
      using (var stream = File.Open(copy, FileMode.Open, FileAccess.ReadWrite)) {
        Assert.Multiple(() => {
          Assert.Throws<NotSupportedException>(() => descriptor.Add(stream, [Compression.Registry.ArchiveInputInfo.InMemory("new-a.bin", new byte[10]), Compression.Registry.ArchiveInputInfo.InMemory("new-b.bin", new byte[10])]), "two new files at once");
          Assert.Throws<NotSupportedException>(() => descriptor.Add(stream, [Compression.Registry.ArchiveInputInfo.InMemory("replace-me.bin", new byte[70000]), Compression.Registry.ArchiveInputInfo.InMemory("small.txt", new byte[5])]), "two length changes at once");
          Assert.Throws<NotSupportedException>(() => descriptor.Defragment(stream));
        });
      }
      using var check = File.OpenRead(copy);
      Assert.That(Convert.ToHexStringLower(SHA256.HashData(check)), Is.EqualTo(oracle.ImageSha256));
    } finally {
      File.Delete(copy);
    }
  }
}
