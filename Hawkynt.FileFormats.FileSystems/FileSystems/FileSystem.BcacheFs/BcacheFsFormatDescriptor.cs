#pragma warning disable CS1591
using System.Globalization;
using System.Text;
using Compression.Registry;
using Compression.Registry.Streaming;
using static Compression.Registry.FormatHelpers;

namespace FileSystem.BcacheFs;

/// <summary>
/// Full workbench descriptor for the single-device bcachefs profile implemented
/// here: native b-trees, true in-place CRUD, allocation and usage maintenance,
/// in-place defragmentation, purge and unused-space wiping.
/// </summary>
[FilesystemBlockMover(typeof(BcacheFsBlockMover))]
public sealed class BcacheFsFormatDescriptor : IFormatDescriptor, IArchiveFormatOperations,
    IArchiveCreatable, IArchiveShrinkable, IArchiveModifiable, IArchiveDefragmentable,
    IArchiveWriteConstraints, IFormatOptionsSchema, ILayoutOptimizable,
    IFilesystemExtentMap, IWipeEmpty {

  /// <summary>
  /// Gets the options schema.
  /// </summary>
  public IReadOnlyList<FormatOptionDescriptor> OptionsSchema { get; } = [
    FilesystemSchemaPresets.VolumeLabel(maxChars: 31),
    FilesystemSchemaPresets.ImageSize(["128 MB", "256 MB", "512 MB"],
      description: "Total image capacity. Must be at least 128 MB so the superblock copies fit."),
  ];

  /// <summary>
  /// Gets the id.
  /// </summary>
  public string Id => "BcacheFs";
  /// <summary>
  /// Gets the display name.
  /// </summary>
  public string DisplayName => "BcacheFS";
  /// <summary>
  /// Gets the category.
  /// </summary>
  public FormatCategory Category => FormatCategory.Archive;
  /// <summary>
  /// Gets the capabilities.
  /// </summary>
  public FormatCapabilities Capabilities =>
    FormatCapabilities.CanList | FormatCapabilities.CanExtract |
    FormatCapabilities.CanCreate | FormatCapabilities.CanModify |
    FormatCapabilities.CanTest | FormatCapabilities.SupportsOptimize |
    FormatCapabilities.SupportsMultipleEntries | FormatCapabilities.SupportsDirectories |
    FormatCapabilities.SupportsPassword;
  /// <summary>
  /// Gets the default extension.
  /// </summary>
  public string DefaultExtension => ".bcachefs";
  /// <summary>
  /// Gets the extensions.
  /// </summary>
  public IReadOnlyList<string> Extensions => [".bcachefs"];
  /// <summary>
  /// Gets the compound extensions.
  /// </summary>
  public IReadOnlyList<string> CompoundExtensions => [];
  /// <summary>
  /// Gets the magic signatures.
  /// </summary>
  public IReadOnlyList<MagicSignature> MagicSignatures => [
    new(BcacheFsSuperblock.MagicUuid, Offset: BcacheFsSuperblock.MagicOffset, Confidence: 0.85f),
  ];
  /// <summary>
  /// Gets the methods.
  /// </summary>
  public IReadOnlyList<FormatMethodInfo> Methods => [new("stored", "Stored")];
  /// <summary>
  /// Gets the tar compression format id.
  /// </summary>
  public string? TarCompressionFormatId => null;
  /// <summary>
  /// Gets the family.
  /// </summary>
  public AlgorithmFamily Family => AlgorithmFamily.Archive;
  /// <summary>
  /// Gets the description.
  /// </summary>
  public string Description =>
    "BcacheFS Linux filesystem image — native b-tree R/W with true in-place add/replace/remove, "
    + "purge, defragment, optimize/layout maintenance and free-space/slack wiping.";

  /// <summary>
  /// Gets the max total archive size.
  /// </summary>
  public long? MaxTotalArchiveSize => null;
  /// <summary>
  /// Gets the min total archive size.
  /// </summary>
  public long? MinTotalArchiveSize => BcacheFsWriter.MinImageSize;
  /// <summary>
  /// Gets the accepted inputs description.
  /// </summary>
  public string AcceptedInputsDescription =>
    "Regular files and nested directories; each UTF-8 path component is limited to 255 bytes.";

  /// <summary>
  /// Performs the can accept operation.
  /// </summary>
  public bool CanAccept(ArchiveInputInfo input, out string? reason) {
    ArgumentNullException.ThrowIfNull(input);
    var path = input.ArchiveName.Replace('\\', '/').Trim('/');
    if (path.Length == 0) {
      reason = "The bcachefs entry name must not be empty.";
      return false;
    }

    foreach (var component in path.Split('/', StringSplitOptions.RemoveEmptyEntries)) {
      if (component is "." or "..") {
        reason = $"The path component '{component}' is reserved.";
        return false;
      }
      if (component.Contains('\0')) {
        reason = "bcachefs file names cannot contain NUL.";
        return false;
      }
      if (Encoding.UTF8.GetByteCount(component) > 255) {
        reason = $"The path component '{component}' exceeds bcachefs' 255-byte UTF-8 name limit.";
        return false;
      }
    }

    reason = null;
    return true;
  }

  /// <summary>
  /// Lists the entries in the supplied container.
  /// </summary>
  public List<ArchiveEntryInfo> List(Stream stream, string? password) {
    var entries = new List<ArchiveEntryInfo>();
    byte[] header;
    try {
      header = ReadHeader(stream);
    } catch {
      return [
        new ArchiveEntryInfo(0, "FULL.bcachefs", 0, 0, "stored", false, false, null),
        new ArchiveEntryInfo(1, "metadata.ini", 0, 0, "stored", false, false, null),
      ];
    }

    BcacheFsSuperblock sb;
    try {
      sb = BcacheFsSuperblock.TryParse(header);
    } catch {
      return [
        new ArchiveEntryInfo(0, "FULL.bcachefs", header.LongLength, header.LongLength, "stored", false, false, null),
        new ArchiveEntryInfo(1, "metadata.ini", 0, 0, "stored", false, false, null),
      ];
    }

    try {
      if (stream.CanSeek) stream.Position = 0;
      using var reader = new BcacheFsReader(stream, password);
      if (reader.Entered) {
        var index = 0;
        foreach (var directory in reader.Directories)
          entries.Add(new ArchiveEntryInfo(index++, directory, 0, 0, "stored", true, false,
            reader.DirectoryMetadata.GetValueOrDefault(directory)?.LastWriteTimeUtc?.UtcDateTime));
        foreach (var entry in reader.Entries) {
          // A link lists the length of the target it stores, not of what it points at.
          var size = entry.LinkTarget is { } link ? Encoding.UTF8.GetByteCount(link) : entry.Size;
          entries.Add(new ArchiveEntryInfo(index++, entry.Name, size, size, "stored", false, reader.Encrypted,
            entry.Metadata.LastWriteTimeUtc?.UtcDateTime, IsSymlink: entry.LinkTarget != null, LinkTarget: entry.LinkTarget));
        }

        // the volume's own description travels with its files, on a readable
        // filesystem exactly as on a carved one
        entries.Add(new ArchiveEntryInfo(index++, "metadata.ini", 0, 0, "stored", false, false, null));
        if (sb.Valid)
          entries.Add(new ArchiveEntryInfo(index, "superblock.bin", sb.RawBytes.LongLength,
            sb.RawBytes.LongLength, "stored", false, false, null));
        return entries;
      }
    } catch {
      // A partial/carved superblock still has useful synthetic entries below.
    }

    var fullLength = stream.CanSeek ? stream.Length : header.LongLength;
    entries.Add(new ArchiveEntryInfo(0, "FULL.bcachefs", fullLength, fullLength, "stored", false, false, null));
    entries.Add(new ArchiveEntryInfo(1, "metadata.ini", 0, 0, "stored", false, false, null));
    if (sb.Valid)
      entries.Add(new ArchiveEntryInfo(2, "superblock.bin", sb.RawBytes.LongLength,
        sb.RawBytes.LongLength, "stored", false, false, null));
    return entries;
  }

  /// <summary>
  /// Writes every file, link and directory that is known to be whole, then names what is damaged
  /// or cannot be read here. A link is written as a file that holds its target, a device or a pipe as an empty one.
  /// </summary>
  /// <exception cref="InvalidDataException">The volume, or a file that was asked for, is damaged.</exception>
  /// <exception cref="NotSupportedException">A file that was asked for needs something that is not here, such as another member device.</exception>
  public void Extract(Stream stream, string outputDir, string? password, string[]? files) {
    byte[] header;
    try {
      header = ReadHeader(stream);
    } catch {
      WriteFile(outputDir, "metadata.ini", Encoding.UTF8.GetBytes("parse_status=partial\n"));
      return;
    }

    BcacheFsSuperblock sb;
    try {
      sb = BcacheFsSuperblock.TryParse(header);
    } catch {
      WriteIfMatch(outputDir, "FULL.bcachefs", header, files);
      WriteIfMatch(outputDir, "metadata.ini", Encoding.UTF8.GetBytes("parse_status=partial\n"), files);
      return;
    }

    string? unread = null;
    if (stream.CanSeek) {
      stream.Position = 0;
      using var reader = new BcacheFsReader(stream, password);
      if (reader.NeedsPassphrase)
        throw new UnauthorizedAccessException(reader.Status);
      if (reader.Entered) {
        ExtractEntries(reader, outputDir, files, out var failures);
        var damage = new List<string>();
        if (files is not { Length: > 0 }) {
          damage.AddRange(reader.CheckOtherTrees());
          if (!reader.Valid) damage.Insert(0, reader.Status);
        }
        WriteIfMatch(outputDir, "metadata.ini", BuildMetadata(sb, damage.Count == 0 && failures.Count == 0), files);
        if (sb.Valid) WriteIfMatch(outputDir, "superblock.bin", sb.RawBytes, files);

        // Somebody who asked for some files hears only of those.
        var broken = failures.Find(static f => f is InvalidDataException);
        var left = failures.Count == 1 ? "1 listed file was" : $"{failures.Count} listed files were";
        if (damage.Count != 0) throw new InvalidDataException($"bcachefs: the volume is damaged: {string.Join("; ", damage)}. {left} not written.", broken);
        if (broken != null) throw new InvalidDataException($"{broken.Message} {left} not written.", broken);
        if (failures.Count != 0) throw new NotSupportedException($"{failures[0].Message} {left} not written.", failures[0]);
        return;
      }
      unread = reader.Status;
    }

    // Nothing behind the superblock could be entered: what is there is handed out as it lies.

    if (stream.CanSeek) {
      stream.Position = 0;
      using var full = new MemoryStream();
      stream.CopyTo(full);
      WriteIfMatch(outputDir, "FULL.bcachefs", full.ToArray(), files);
    } else {
      WriteIfMatch(outputDir, "FULL.bcachefs", header, files);
    }
    WriteIfMatch(outputDir, "metadata.ini", BuildMetadata(sb, false), files);
    if (sb.Valid) WriteIfMatch(outputDir, "superblock.bin", sb.RawBytes, files);
    if (unread != null) throw new InvalidDataException($"The volume could not be read: {unread}");
  }

  private static void ExtractEntries(BcacheFsReader reader, string outputDir, string[]? files, out List<Exception> failures) {
    failures = [];
    var wanted = files is { Length: > 0 } ? files : null;
    foreach (var directory in reader.Directories)
      if (wanted == null || MatchesFilter(directory, wanted)) CreateEntryDirectory(outputDir, directory);
    foreach (var entry in reader.Entries) {
      if (wanted != null && !MatchesFilter(entry.Name, wanted)) continue;
      if (entry.Unreadable != null) {
        failures.Add(Failure(entry));
        continue;
      }
      var target = string.Empty;
      try {
        using (var output = CreateEntryFile(outputDir, entry.Name)) {
          target = output.Name;
          if (entry.LinkTarget is { } link) output.Write(Encoding.UTF8.GetBytes(link));
          else reader.ExtractTo(entry, output);
        }
      } catch (Exception e) when (e is InvalidDataException or NotSupportedException) {
        // Checksums are only known to fail once the data is read: what was written up to there goes again.
        File.Delete(target);
        failures.Add(e);
        continue;
      }
      if (entry is { LinkTarget: null, IsSpecial: false }) ApplyFileMetadata(target, entry.Metadata);
    }
  }

  private static Exception Failure(BcacheFsReader.Entry entry) {
    var why = $"bcachefs: '{entry.Name}': {entry.Unreadable}.";
    return entry.Damaged ? new InvalidDataException(why) : new NotSupportedException(why);
  }

  /// <summary>
  /// Performs the open entry operation.
  /// </summary>
  public Stream OpenEntry(Stream archive, string entryName, string? password) {
    ArgumentNullException.ThrowIfNull(archive);
    ArgumentNullException.ThrowIfNull(entryName);
    if (archive.CanSeek) archive.Position = 0;

    using var reader = new BcacheFsReader(archive, password);
    if (reader.NeedsPassphrase)
      throw new UnauthorizedAccessException(reader.Status);
    if (reader.Entered) {
      var entry = reader.Entries.FirstOrDefault(e =>
        string.Equals(e.Name, entryName, StringComparison.Ordinal));
      if (entry != null) {
        var scratch = new FileStream(Path.GetTempFileName(), FileMode.Create, FileAccess.ReadWrite,
          FileShare.None, 64 * 1024, FileOptions.DeleteOnClose);
        try {
          reader.ExtractTo(entry, scratch);
          scratch.Position = 0;
          return new BoundedEntryStream(scratch, entry.Size, leaveOpen: false);
        } catch {
          scratch.Dispose();
          throw;
        }
      }
    }

    return new BoundedEntryStream(new MemoryStream([], writable: false), 0, leaveOpen: false);
  }

  /// <summary>
  /// Performs the extract entry to memory operation.
  /// </summary>
  public byte[] ExtractEntryToMemory(Stream archive, string entryName, string? password) {
    using var entry = this.OpenEntry(archive, entryName, password);
    using var output = new MemoryStream();
    entry.CopyTo(output);
    return output.ToArray();
  }

  /// <summary>
  /// Performs the create operation.
  /// </summary>
  public void Create(Stream output, IReadOnlyList<ArchiveInputInfo> inputs, FormatCreateOptions options) {
    ArgumentNullException.ThrowIfNull(output);
    ArgumentNullException.ThrowIfNull(inputs);
    var writer = NewWriter(options);

    var sizes = new List<long>();
    foreach (var input in inputs) {
      if (!this.CanAccept(input, out var reason))
        throw new ArgumentException(reason, nameof(inputs));
      if (input.IsDirectory) {
        writer.AddDirectory(input.ArchiveName);
        continue;
      }

      var length = input.InMemoryContent?.LongLength ?? new FileInfo(input.FullPath).Length;
      sizes.Add(length);
      if (input.InMemoryContent is { } bytes)
        writer.AddFile(input.ArchiveName, bytes, input.Metadata);
      else {
        var path = input.FullPath;
        var metadata = input.Metadata ?? ArchiveInputInfo.FromFile(new FileInfo(path), input.ArchiveName).Metadata;
        writer.AddStreamingFile(input.ArchiveName, length, () => File.OpenRead(path), metadata);
      }
    }

    var requested = FilesystemSchemaPresets.ParseSize(options?.GetOption("ImageSize", ""));
    writer.SetImageSize(Math.Max(requested, BcacheFsWriter.EstimateSize(sizes)));
    WriteVolume(writer, output);
  }

  /// <summary>
  /// Performs the create from streams operation.
  /// </summary>
  public void CreateFromStreams(Stream output, IEnumerable<StreamingArchiveInput> inputs,
      FormatCreateOptions options) {
    ArgumentNullException.ThrowIfNull(output);
    ArgumentNullException.ThrowIfNull(inputs);
    var all = inputs.ToList();
    var files = all.Where(i => !i.IsDirectory).ToList();
    var writer = NewWriter(options);
    foreach (var directory in all.Where(i => i.IsDirectory))
      writer.AddDirectory(directory.Name);

    foreach (var input in files) {
      var probe = ArchiveInputInfo.InMemory(input.Name, []);
      if (!this.CanAccept(probe, out var reason))
        throw new ArgumentException(reason, nameof(inputs));
      writer.AddStreamingFile(input.Name, input.Size, input.OpenStream, input.Metadata);
    }

    var requested = FilesystemSchemaPresets.ParseSize(options?.GetOption("ImageSize", ""));
    writer.SetImageSize(Math.Max(requested,
      BcacheFsWriter.EstimateSize(files.Select(i => i.Size))));
    WriteVolume(writer, output);
  }

  /// <summary>
  /// True in-place add/replace. Unchanged file extents are not copied or relocated;
  /// new bytes go to free buckets and only bcachefs metadata is committed afterwards.
  /// </summary>
  public void Add(Stream archive, IReadOnlyList<ArchiveInputInfo> inputs) {
    ArgumentNullException.ThrowIfNull(archive);
    ArgumentNullException.ThrowIfNull(inputs);
    foreach (var input in inputs)
      if (!this.CanAccept(input, out var reason))
        throw new ArgumentException(reason, nameof(inputs));
    BcacheFsInPlaceModifier.Add(archive, inputs);
    BcacheFsSuperblockEditor.Restamp(archive);
  }

  /// <summary>
  /// True in-place remove/purge. Metadata keys are removed in the metadata zone and
  /// the old user extents are overwritten with zeroes after the new roots are live.
  /// </summary>
  public void Remove(Stream archive, string[] entryNames) {
    ArgumentNullException.ThrowIfNull(archive);
    BcacheFsInPlaceModifier.Remove(archive, entryNames ?? []);
    BcacheFsSuperblockEditor.Restamp(archive);
  }

  /// <summary>
  /// Adds or replaces files in a volume that may be encrypted: <see cref="ArchiveMutationOptions.Password"/>
  /// unwraps its key (a key stored in the clear needs none); new data is enciphered under fresh key versions.
  /// </summary>
  public void Add(Stream archive, IReadOnlyList<ArchiveInputInfo> inputs, ArchiveMutationOptions options) {
    ArgumentNullException.ThrowIfNull(archive);
    ArgumentNullException.ThrowIfNull(options);
    using (BcacheFsKeys.Remember(archive, options.Password))
      this.Add(archive, inputs);
  }

  /// <summary>Removes entries from a volume that may be encrypted (see the Add overload for the password).</summary>
  public void Remove(Stream archive, string[] entryNames, ArchiveMutationOptions options) {
    ArgumentNullException.ThrowIfNull(archive);
    ArgumentNullException.ThrowIfNull(options);
    using (BcacheFsKeys.Remember(archive, options.Password))
      this.Remove(archive, entryNames);
  }

  /// <summary>
  /// Opens a volume spread over several member <paramref name="devices" /> (every image
  /// <c>bcachefs format</c> was given, in any order) for reading.
  /// </summary>
  public BcacheFsReader OpenVolume(IReadOnlyList<Stream> devices) {
    ArgumentNullException.ThrowIfNull(devices);
    return new BcacheFsReader(devices);
  }

  /// <summary>
  /// Adds or replaces files in place in a volume spread over <paramref name="devices" />, every
  /// member in any order, as <see cref="Add(Stream, IReadOnlyList{ArchiveInputInfo})" /> does for
  /// one: data and nodes get as many copies, on different members, as the volume's replicas
  /// settings ask for.
  /// </summary>
  public void AddToVolume(IReadOnlyList<Stream> devices, IReadOnlyList<ArchiveInputInfo> inputs) {
    ArgumentNullException.ThrowIfNull(devices);
    ArgumentNullException.ThrowIfNull(inputs);
    BcacheFsInPlaceModifier.Add(devices, inputs);
    foreach (var device in devices) BcacheFsSuperblockEditor.Restamp(device);
  }

  /// <summary>
  /// Defragments a volume spread over <paramref name="devices" />: every file's data laid down
  /// again, file after file, at the front (<see cref="DefragMode.ConsolidateAtStart" />) or back
  /// (<see cref="DefragMode.ConsolidateAtEnd" />) of the members' data areas, member 0 filled
  /// first, with the volume's copies on different members. A volume of one member gets the
  /// single-device pass (<see cref="Defragment(Stream, DefragOptions)" />) with all its modes.
  /// </summary>
  public void DefragmentVolume(IReadOnlyList<Stream> devices, DefragOptions options) {
    ArgumentNullException.ThrowIfNull(devices);
    ArgumentNullException.ThrowIfNull(options);
    if (devices.Count == 1) {
      this.Defragment(devices[0], options);
      return;
    }
    BcacheFsInPlaceModifier.ConsolidateDevices(devices, options);
    foreach (var device in devices) BcacheFsSuperblockEditor.Restamp(device);
  }

  /// <summary>Removes files and directories in place from a volume spread over <paramref name="devices" />.</summary>
  public void RemoveFromVolume(IReadOnlyList<Stream> devices, string[] entryNames) {
    ArgumentNullException.ThrowIfNull(devices);
    BcacheFsInPlaceModifier.Remove(devices, entryNames ?? []);
    foreach (var device in devices) BcacheFsSuperblockEditor.Restamp(device);
  }

  /// <summary>
  /// Entries the reader derives rather than reads: the volume's own description,
  /// and the carver's view of an image that cannot be walked as a filesystem.
  /// </summary>
  private static readonly HashSet<string> SyntheticNames =
    new(StringComparer.OrdinalIgnoreCase) { "FULL.bcachefs", "metadata.ini", "superblock.bin" };

  /// <summary>
  /// Rebuilds the volume tightly around its content. The generic default writes
  /// the derived entries back as ordinary files, so the rebuilt volume lists more
  /// than the original did and the round-trip guard refuses it — leaving an
  /// oversized image at its original size.
  /// </summary>
  public void Shrink(Stream input, Stream output) {
    ArgumentNullException.ThrowIfNull(input);
    ArgumentNullException.ThrowIfNull(output);
    input.Position = 0;
    var superblock = BcacheFsDeviceSuperblocks.Read(input).Current;
    input.Position = 0;

    // a file, not a MemoryStream: a rebuilt volume can outgrow what a byte[] holds
    using var rebuilt = new FileStream(
      Path.Combine(Path.GetTempPath(), "cwb_bch_shrink_" + Guid.NewGuid().ToString("N") + ".tmp"),
      FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 64 * 1024, FileOptions.DeleteOnClose);
    var useRebuilt = false;
    if (LostByRebuilding(input) is not null) {
      // The volume is passed on as it is: a new one would not hold everything this one does.
    } else if (superblock != null && (BcacheFsCrypt.IsEncrypted(superblock) || HasCompressedExtents(input))) {
      // An encrypted volume is rebuilt encrypted under its own master key, crypt field and
      // UUIDs (so the passphrase still opens it; one whose key is wrapped needs its passphrase
      // remembered for the stream, as a shrink takes no password), and compressed extents are
      // copied as stored, so the rebuild keeps them compressed.
      RebuildPreserving(input, superblock, rebuilt);
      useRebuilt = rebuilt.Length < input.Length;
    } else {
      try {
        RebuildVerb.RebuildToStream(input, rebuilt, this, this, null, SyntheticNames);
        useRebuilt = rebuilt.Length > 0 && rebuilt.Length < input.Length;
      } catch {
        useRebuilt = false;
      }
    }

    input.Position = 0;
    output.Position = 0;
    output.SetLength(0);
    if (useRebuilt) {
      rebuilt.Position = 0;
      rebuilt.CopyTo(output);
    } else
      input.CopyTo(output);
  }

  /// <summary>What a volume made anew from the files would not have; null when nothing.</summary>
  private static string? LostByRebuilding(Stream input) {
    try {
      input.Position = 0;
      using var reader = new BcacheFsReader(input, leaveOpen: true);
      return reader.NeedsPassphrase ? null
        : !reader.Valid ? "what is damaged"
        : reader.Subvolumes != 1 ? "its subvolumes and snapshots"
        : reader.Entries.Any(static e => e.IsSpecial) ? "its pipes, sockets and devices"
        : reader.Entries.DistinctBy(static e => e.Inode).Count() != reader.Entries.Count ? "its hard links"
        : null;
    } finally {
      input.Position = 0;
    }
  }

  /// <summary>Whether any file of the volume has a compressed extent (which a generic rebuild would store decompressed).</summary>
  private static bool HasCompressedExtents(Stream input) {
    try {
      input.Position = 0;
      using var reader = new BcacheFsReader(input, leaveOpen: true);
      return reader.Valid && reader.Entries.Any(e => e.Extents.Any(x => x.Stored?.Crc?.Compressed == true));
    } finally {
      input.Position = 0;
    }
  }

  /// <summary>
  /// Rebuilds a volume into a fresh one of the smallest size, keeping what a decode-and-write
  /// rebuild would lose: every file whose extents all point at regions is copied as stored
  /// (compressed, checksummed and encrypted regions unchanged, holes kept), the rest written
  /// from their decoded bytes; an encrypted volume keeps its master key, crypt field and UUIDs
  /// and continues its key-version and journal counters, so no nonce meets new data twice.
  /// </summary>
  private static void RebuildPreserving(Stream input, BcacheFsSuperblockRecord superblock, Stream output) {
    var crypt = BcacheFsKeys.For(input, superblock);
    input.Position = 0;
    using var reader = new BcacheFsReader(input, leaveOpen: true);
    if (!reader.Valid) throw new InvalidDataException(reader.Status);

    var writer = new BcacheFsWriter();
    writer.SetLabel(reader.Label);
    writer.SetInternalUuid(new Guid(superblock.InternalUuidBytes));
    writer.SetUserUuid(new Guid(superblock.UserUuidBytes));
    if (crypt != null)
      writer.SetEncryptionKey(crypt.MasterKey.ToArray(), superblock.FieldsOf(BcacheFsSuperblockFieldType.Crypt).First().RawBytes,
        (superblock.Flags[1] & (1UL << 9)) != 0,
        // New extents continue the source's key-version counter: the same key must not meet the same nonce twice.
        BcacheFsInPlaceModifier.CurrentKeyVersion(input, []).KeyVersion,
        // And its journal sequences, the journal entry's nonce.
        BcacheFsSuperblockEditor.NextJournalSequence(input, crypt));
    var sizes = new List<long>();
    foreach (var directory in reader.Directories.Where(d => d != "lost+found"))
      writer.AddDirectory(directory);
    foreach (var entry in reader.Entries) {
      if (entry.LinkTarget is { } target) {
        writer.AddSymlink(entry.Name, target);
        continue;
      }
      if (entry.Extents.Count != 0 && entry.Extents.All(x => x.RawValue != null)) {
        var copied = new List<BcacheFsWriter.EncodedExtent>();
        foreach (var x in entry.Extents) {
          var at = BcacheFsAllocationBuilder.Footprint(new BcacheFsFormat.Key(BcacheFsFormat.KeyExtent, default, (uint)x.Sectors, x.RawValue!))
            ?? throw new InvalidDataException($"bcachefs: '{entry.Name}' has an extent without a pointer.");
          var region = new byte[at.RegionSectors * BcacheFsFormat.SectorSize];
          input.Position = at.Sector * BcacheFsFormat.SectorSize;
          input.ReadExactly(region);
          copied.Add(new BcacheFsWriter.EncodedExtent(x.FileOffset / BcacheFsFormat.SectorSize, (uint)x.Sectors, at.Sector,
            region, x.RawValue!, x.Version));
        }
        sizes.Add(copied.DistinctBy(c => c.RegionSector).Count() * (long)BcacheFsFormat.BucketBytes);
        writer.AddEncodedFile(entry.Name, entry.Size, entry.Metadata, copied);
        continue;
      }
      var data = reader.Read(entry);
      sizes.Add(data.LongLength);
      writer.AddFile(entry.Name, data, entry.Metadata);
    }
    foreach (var (path, attributes) in reader.ExtendedAttributes)
      foreach (var (name, value) in attributes)
        writer.AddExtendedAttribute(path, name, value);
    writer.SetImageSize(BcacheFsWriter.EstimateSize(sizes));
    output.Position = 0;
    output.SetLength(0);
    writer.WriteTo(output);
  }

  /// <summary>
  /// Performs the defragment operation.
  /// </summary>
  public void Defragment(Stream archive)
    => this.Defragment(archive, new DefragOptions { Mode = DefragMode.ConsolidateAtStart });

  /// <summary>
  /// Runs the bcachefs-specific offline relocation engine. It operates from the
  /// physical bucket map, may COW-relocate metadata according to the requested
  /// metadata zone/interleave policy, then moves data around the resulting live
  /// metadata barriers and republishes allocation metadata from the final map.
  /// There is no extract/re-create fallback.
  /// </summary>
  public void Defragment(Stream archive, DefragOptions options) {
    ArgumentNullException.ThrowIfNull(archive);
    ArgumentNullException.ThrowIfNull(options);
    BcacheFsDefragmenter.Defragment(archive, options);
  }

  /// <summary>
  /// bcachefs' allocation unit is fixed for this profile, so optimize means choosing
  /// a better extent placement; there is no fictional smaller bucket size to propose.
  /// </summary>
  public LayoutAnalysis AnalyzeLayout(Stream image) {
    ArgumentNullException.ThrowIfNull(image);
    if (image.CanSeek) image.Position = 0;
    using var reader = new BcacheFsReader(image);
    if (!reader.Valid)
      return new LayoutAnalysis { ImageSize = image.CanSeek ? image.Length : 0 };

    var slack = 0L;
    foreach (var entry in reader.Entries) {
      var allocated = entry.Extents.Sum(e => (long)e.Sectors * BcacheFsFormat.SectorSize);
      slack += Math.Max(0, allocated - entry.Size);
    }

    return new LayoutAnalysis {
      ImageSize = reader.Length,
      CurrentUnitSize = BcacheFsFormat.BucketBytes,
      CurrentSlackBytes = slack,
      OptimalUnitSize = BcacheFsFormat.BucketBytes,
      OptimalSlackBytes = slack,
      InPlaceChanges = ["VolumeLabel", "extent placement"],
      Notes = [
        "bcachefs bucket geometry is fixed by this profile; optimize is an in-place extent-layout pass.",
        "Use defragmentation modes/layout profiles to consolidate, tail-pack, fill holes or carve a region without rebuilding the volume.",
      ],
    };
  }

  /// <summary>
  /// Performs the patch in place operation.
  /// </summary>
  public void PatchInPlace(Stream image, LayoutPatch patch) {
    ArgumentNullException.ThrowIfNull(image);
    ArgumentNullException.ThrowIfNull(patch);
    if (patch.SerialNumber != null)
      throw new NotSupportedException("bcachefs has no FAT-style 32-bit serial field.");
    if (patch.Extra is { Count: > 0 })
      throw new NotSupportedException(
        $"Unsupported bcachefs in-place layout fields: {string.Join(", ", patch.Extra.Keys)}.");
    if (patch.VolumeLabel != null)
      BcacheFsSuperblockEditor.SetLabel(image, patch.VolumeLabel);
  }

  /// <summary>
  /// Structural optimize contract. When source and target are the same stream the
  /// operation is genuinely in-place. A distinct target necessarily receives one
  /// copy first, then the exact same in-place optimizer runs on that target.
  /// </summary>
  public void RebuildStreaming(Stream source, Stream target, LayoutRebuildOptions options) {
    ArgumentNullException.ThrowIfNull(source);
    ArgumentNullException.ThrowIfNull(target);
    ArgumentNullException.ThrowIfNull(options);
    if (options.UnitSize != 0 && options.UnitSize != BcacheFsFormat.BucketBytes)
      throw new NotSupportedException(
        $"bcachefs bucket size is fixed at {BcacheFsFormat.BucketBytes} bytes in this profile.");
    if (options.MakeSparse || options.DeduplicateWithLinks)
      throw new NotSupportedException("Sparse/reflink optimization is not part of the current writer profile.");

    if (!ReferenceEquals(source, target)) {
      if (!target.CanWrite || !target.CanSeek)
        throw new ArgumentException("bcachefs optimized target must be writable and seekable.", nameof(target));
      source.Position = 0;
      target.Position = 0;
      target.SetLength(0);
      source.CopyTo(target);
      target.Flush();
    }

    if (options.ImageSize > 0 && options.ImageSize != target.Length)
      throw new NotSupportedException(
        "Changing bcachefs device size is a resize operation, not an in-place layout optimization.");

    target.Position = 0;
    this.Defragment(target, new DefragOptions { Mode = DefragMode.ConsolidateAtStart });

    if (options.Parameters != null
        && options.Parameters.TryGetValue("VolumeLabel", out var label))
      BcacheFsSuperblockEditor.SetLabel(target, label);
  }

  /// <summary>
  /// What is in use on the volume: superblocks, journal, every node of every tree, and every region
  /// of data any snapshot holds. Nothing for a volume that is damaged or cannot be opened.
  /// </summary>
  public IEnumerable<DefragBlockInfo> EnumerateExtents(Stream image) {
    ArgumentNullException.ThrowIfNull(image);
    try {
      if (image.CanSeek) image.Position = 0;
      using var reader = new BcacheFsReader(image);
      return reader is { Valid: true, Core: { } core } ? BcacheFsSpace.InUse(core, reader, core.Superblock.DeviceIndex) : [];
    } catch (Exception e) when (e is InvalidDataException or NotSupportedException) {
      return [];
    }
  }

  /// <summary>
  /// Wipe/clean support: zero every unused byte plus optional final-extent slack,
  /// while preserving every live file and the image size.
  /// </summary>
  /// <exception cref="NotSupportedException">What is unused is not certain, and nothing was written: the volume is
  /// damaged, was not unmounted, has other members, or is newer than what is known here.</exception>
  public long WipeUnusedSpace(Stream image, bool wipeClusterTips = true,
      bool wipeDeletedEntries = true) {
    ArgumentNullException.ThrowIfNull(image);
    _ = wipeDeletedEntries;
    if (image.CanSeek) image.Position = 0;
    using var reader = new BcacheFsReader(image);
    if (reader.NeedsPassphrase) throw new NotSupportedException("bcachefs: the volume was left unchanged, because it is encrypted: " + reader.Status);
    if (reader.Core is not { } core) throw new NotSupportedException("bcachefs: the volume was left unchanged, because it could not be read: " + reader.Status);
    BcacheFsSpace.RequireWipeable(core, reader);

    var wiped = UnusedSpaceWiper.Wipe(image, BcacheFsSpace.InUse(core, reader, 0), image.Length,
      wipeClusterTips: false, fileSizeLookup: null);
    // Two versions of a file may share an extent and differ in length.
    if (!wipeClusterTips || reader.Subvolumes != 1) return wiped;

    var zeros = new byte[64 * 1024];
    foreach (var entry in reader.Entries)
      foreach (var extent in entry.Extents) {
        var allocated = (long)extent.Sectors * BcacheFsFormat.SectorSize;
        var live = Math.Max(0, entry.Size - extent.FileOffset);
        // Shared data has no value of its own here, and another file may use more of it.
        if (live >= allocated || extent.RawValue == null) continue;
        // Compressed or inline bytes are not laid out by file offset, and a checksum
        // covers the tail too: zero it only where the checksum was taken over zeroes.
        if (extent.Stored is { } stored
            && !BcacheFsExtentData.ZeroingTailKeepsChecksum(image, stored, live, allocated)) continue;
        wiped += ZeroNonZeroRange(image,
          extent.FirstSector * BcacheFsFormat.SectorSize + live,
          allocated - live, zeros);
      }

    image.Flush();
    return wiped;
  }

  private static BcacheFsWriter NewWriter(FormatCreateOptions? options) {
    var writer = new BcacheFsWriter();
    var label = options?.GetOption("VolumeLabel", "") ?? "";
    if (!string.IsNullOrEmpty(label)) writer.SetLabel(label);
    // A password makes an encrypted volume whose key it wraps, as `bcachefs format --encrypted` does.
    if (options?.Password is { Length: > 0 } password) writer.SetEncryption(password);
    return writer;
  }

  private static void ApplyFileMetadata(string path, ArchiveEntryMetadata metadata) {
    if (metadata.LastAccessTimeUtc is { } access)
      File.SetLastAccessTimeUtc(path, access.UtcDateTime);
    if (metadata.LastWriteTimeUtc is { } write)
      File.SetLastWriteTimeUtc(path, write.UtcDateTime);
    if (!OperatingSystem.IsWindows() && metadata.UnixMode is { } mode)
      File.SetUnixFileMode(path, (UnixFileMode)(mode & 0x1FF));
    // Creation/birth time is not settable on every host filesystem. Preserve the
    // extraction result when the destination platform cannot represent it.
    if (metadata.CreationTimeUtc is { } creation) {
      try {
        File.SetCreationTimeUtc(path, creation.UtcDateTime);
      } catch (PlatformNotSupportedException) {
      } catch (IOException) {
      }
    }
  }

  private static void WriteVolume(BcacheFsWriter writer, Stream output) {
    if (!output.CanWrite)
      throw new ArgumentException("Writing a bcachefs volume needs a writable stream.", nameof(output));
    if (output.CanSeek) {
      writer.WriteTo(output);
      return;
    }

    var path = Path.GetTempFileName();
    try {
      using var scratch = new FileStream(path, FileMode.Create, FileAccess.ReadWrite,
        FileShare.None, 64 * 1024, FileOptions.SequentialScan);
      writer.WriteTo(scratch);
      scratch.Position = 0;
      scratch.CopyTo(output);
      output.Flush();
    } finally {
      try { File.Delete(path); } catch { }
    }
  }

  private static void WriteIfMatch(string outputDir, string name, byte[] data, string[]? filter) {
    if (filter is { Length: > 0 } && !MatchesFilter(name, filter)) return;
    WriteFile(outputDir, name, data);
  }

  private static byte[] BuildMetadata(BcacheFsSuperblock sb, bool whole) {
    var builder = new StringBuilder();
    builder.Append(CultureInfo.InvariantCulture, $"parse_status={(sb.Valid && whole ? "ok" : "partial")}\n");
    builder.Append(CultureInfo.InvariantCulture, $"uuid={sb.Uuid}\n");
    builder.Append(CultureInfo.InvariantCulture, $"user_uuid={sb.UserUuid}\n");
    builder.Append(CultureInfo.InvariantCulture, $"label={sb.Label}\n");
    builder.Append(CultureInfo.InvariantCulture, $"version={sb.FormatVersion()}\n");
    builder.Append(CultureInfo.InvariantCulture, $"version_raw={sb.Version}\n");
    builder.Append(CultureInfo.InvariantCulture, $"version_min_raw={sb.VersionMin}\n");
    builder.Append(CultureInfo.InvariantCulture, $"block_size={sb.BlockSize}\n");
    builder.Append(CultureInfo.InvariantCulture, $"dev_idx={sb.DevIdx}\n");
    builder.Append(CultureInfo.InvariantCulture, $"nr_devices={sb.NrDevices}\n");
    builder.Append(CultureInfo.InvariantCulture, $"u64s={sb.U64s}\n");
    builder.Append(CultureInfo.InvariantCulture, $"offset={sb.Offset}\n");
    builder.Append(CultureInfo.InvariantCulture, $"seq={sb.Seq}\n");
    return Encoding.UTF8.GetBytes(builder.ToString());
  }

  private const int HeaderReadCap = 64 * 1024;

  private static byte[] ReadHeader(Stream stream) {
    if (stream.CanSeek) stream.Position = 0;
    using var buffer = new MemoryStream();
    var chunk = new byte[8192];
    int read;
    while (buffer.Length < HeaderReadCap
        && (read = stream.Read(chunk, 0, chunk.Length)) > 0)
      buffer.Write(chunk, 0, read);
    return buffer.ToArray();
  }

  private static long ZeroNonZeroRange(Stream stream, long offset, long length, byte[] zeros) {
    if (length <= 0) return 0;
    var readBuffer = new byte[zeros.Length];
    var remaining = length;
    var changed = 0L;
    stream.Position = offset;
    while (remaining > 0) {
      var chunk = (int)Math.Min(readBuffer.Length, remaining);
      var read = stream.Read(readBuffer, 0, chunk);
      if (read == 0) break;
      var nonZero = false;
      for (var i = 0; i < read; ++i)
        if (readBuffer[i] != 0) { nonZero = true; break; }
      if (nonZero) {
        stream.Position -= read;
        stream.Write(zeros, 0, read);
        changed += read;
      }
      remaining -= read;
    }
    return changed;
  }
}
