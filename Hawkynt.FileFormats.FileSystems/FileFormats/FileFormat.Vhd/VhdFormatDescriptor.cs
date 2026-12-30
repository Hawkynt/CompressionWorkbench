#pragma warning disable CS1591
using Compression.Core.DiskImage;
using Compression.Registry;
using Hawkynt.FileFormats.FileSystems;
using static Compression.Registry.FormatHelpers;

namespace FileFormat.Vhd;

/// <summary>
/// Microsoft VHD virtual hard disk (fixed/dynamic/differencing; 512-byte footer).
///
/// References:
/// <list type="bullet">
///   <item><description>Microsoft, "Virtual Hard Disk Image Format Specification" v1.0 (2006, published under the Open Specification Promise)</description></item>
///   <item><description><c>https://github.com/libyal/libvhdi</c> — libvhdi — open implementation with format documentation</description></item>
///   <item><description><c>https://en.wikipedia.org/wiki/VHD_(file_format)</c> — Wikipedia overview</description></item>
/// </list>
/// </summary>
public sealed class VhdFormatDescriptor : IFormatDescriptor, IArchiveFormatOperations, IArchiveCreatable, IArchiveModifiable, IArchiveDefragmentable, IArchiveShrinkable, IArchiveLayoutMap, IFilesystemExtentMap, IPartitionEditable, IRandomAccessBlockDeviceProvider {
  /// <summary>
  /// Gets the id.
  /// </summary>
  public string Id => "Vhd";
  /// <summary>
  /// Gets the display name.
  /// </summary>
  public string DisplayName => "VHD";
  /// <summary>
  /// Gets the category.
  /// </summary>
  public FormatCategory Category => FormatCategory.Archive;
  /// <summary>
  /// Gets the capabilities.
  /// </summary>
  public FormatCapabilities Capabilities =>
    FormatCapabilities.CanList | FormatCapabilities.CanExtract |
    FormatCapabilities.CanTest | FormatCapabilities.CanCreate |
    FormatCapabilities.CanModify |
    FormatCapabilities.SupportsMultipleEntries;
  /// <summary>
  /// Gets the default extension.
  /// </summary>
  public string DefaultExtension => ".vhd";
  /// <summary>
  /// Gets the extensions.
  /// </summary>
  public IReadOnlyList<string> Extensions => [".vhd"];
  /// <summary>
  /// Gets the compound extensions.
  /// </summary>
  public IReadOnlyList<string> CompoundExtensions => [];
  /// <summary>
  /// Gets the magic signatures.
  /// </summary>
  public IReadOnlyList<MagicSignature> MagicSignatures =>
    [new("conectix"u8.ToArray(), Offset: 0, Confidence: 0.95)];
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
  public string Description => "Microsoft VHD virtual hard disk";

  // ── IArchiveFormatOperations ──────────────────────────────────────

  /// <summary>
  /// Lists the entries in the supplied container.
  /// </summary>
  public List<ArchiveEntryInfo> List(Stream stream, string? password) {
    if (TryOpenVhdStream(stream) is { } vhdStream) {
      using (vhdStream) {
        // Partition-aware path: if the guest disk carries an MBR/GPT, surface
        // each partition as a top-level directory prefix and delegate the inner
        // listing per partition.
        vhdStream.Position = 0;
        if (PartitionedDiskLister.List(vhdStream, password) is { } partitioned)
          return partitioned;

        var inner = InnerFsDetector.Detect(vhdStream);
        if (inner is IArchiveFormatOperations ops) {
          try {
            vhdStream.Position = 0;
            return ops.List(vhdStream, password);
          } catch {
            // fall through to raw listing
          }
        }
      }
    }

    // Fallback: raw disk listing
    var r = new VhdReader(stream);
    return r.Entries.Select((e, i) => new ArchiveEntryInfo(
      i, e.Name, e.Size, e.Size, "Stored", e.IsDirectory, false, null
    )).ToList();
  }

  /// <summary>
  /// Performs the create operation.
  /// </summary>
  public void Create(Stream output, IReadOnlyList<ArchiveInputInfo> inputs, FormatCreateOptions options) {
    var fatImage = FileSystem.Fat.FatWriter.BuildFromInputs(inputs);
    var w = new VhdWriter();
    w.SetDiskData(fatImage);
    output.Write(w.Build());
  }

  /// <summary>
  /// Decodes the supplied input.
  /// </summary>
  /// <exception cref="InvalidDataException">The image is damaged; what can be read is written all the same.</exception>
  public void Extract(Stream stream, string outputDir, string? password, string[]? files) {
    using var disk = TryOpenVhdStream(stream);
    if (disk is null)
      ExtractRaw(stream, outputDir, files);
    else
      DamagedDisk.Extract("VHD", disk, files, () => {
        if (!TryExtractInner(disk, outputDir, password, files))
          ExtractRaw(stream, outputDir, files);
      });
  }

  private static bool TryExtractInner(VhdStream disk, string outputDir, string? password, string[]? files) {
    disk.Position = 0;
    if (PartitionedDiskLister.Extract(disk, outputDir, password, files))
      return true;

    if (InnerFsDetector.Detect(disk) is not IArchiveFormatOperations ops)
      return false;

    try {
      disk.Position = 0;
      ops.Extract(disk, outputDir, password, files);
      return true;
    } catch {
      return false; // the raw disk is extracted instead
    }
  }

  private static void ExtractRaw(Stream stream, string outputDir, string[]? files) {
    var r = new VhdReader(stream);
    foreach (var e in r.Entries) {
      if (files != null && !MatchesFilter(e.Name, files)) continue;
      WriteFile(outputDir, e.Name, r.Extract(e));
    }
  }

  // ── IArchiveLayoutMap ───────────────────────────────────────────────

  /// <inheritdoc />
  public IEnumerable<DefragBlockInfo> EnumerateLayout(Stream archive) => VhdLayoutMap.Enumerate(archive);

  // ── IFilesystemExtentMap ────────────────────────────────────────────

  /// <inheritdoc />
  public IEnumerable<DefragBlockInfo> EnumerateExtents(Stream image) {
    if (TryOpenVhdStream(image) is { } vhdStream) {
      using (vhdStream) {
        var inner = InnerFsDetector.Detect(vhdStream);
        if (inner is IFilesystemExtentMap extentMap) {
          vhdStream.Position = 0;
          // Materialise to avoid use-after-dispose
          return extentMap.EnumerateExtents(vhdStream).ToList();
        }
      }
    }

    // Fallback: emit the container layout
    return VhdLayoutMap.Enumerate(image);
  }

  // ── IArchiveModifiable (inner-FS-aware) ────────────────────────────

  /// <inheritdoc />
  public void Add(Stream archive, IReadOnlyList<ArchiveInputInfo> inputs) {
    if (TryOpenVhdStream(archive) is { } guestForPart) {
      using (guestForPart) {
        try {
          guestForPart.Position = 0;
          if (PartitionedDiskLister.TryAdd(guestForPart, inputs)) {
            guestForPart.Flush();
            return;
          }
        } catch (InvalidOperationException) {
          throw; // honest signal — partition cap, no free space, no inner FS modifier
        } catch {
          // fall through if the partition path itself errored unexpectedly
        }
      }
    }

    if (TryDelegateModifiable(archive, out var vhdStream, out var modifiable) && vhdStream is not null && modifiable is not null) {
      using (vhdStream) {
        try {
          vhdStream.Position = 0;
          modifiable.Add(vhdStream, inputs);
          vhdStream.Flush();
          return;
        } catch {
          // fall through to rebuild
        }
      }
    }

    ModifyRebuilder.Add(archive, inputs, ReadDiskEntries, BuildImage);
  }

  /// <inheritdoc />
  public void Remove(Stream archive, string[] entryNames) {
    if (TryOpenVhdStream(archive) is { } guestForPart) {
      using (guestForPart) {
        try {
          guestForPart.Position = 0;
          if (PartitionedDiskLister.TryRemove(guestForPart, entryNames)) {
            guestForPart.Flush();
            return;
          }
        } catch (InvalidOperationException) {
          throw;
        } catch {
          // fall through
        }
      }
    }

    if (TryDelegateModifiable(archive, out var vhdStream, out var modifiable) && vhdStream is not null && modifiable is not null) {
      using (vhdStream) {
        try {
          vhdStream.Position = 0;
          modifiable.Remove(vhdStream, entryNames);
          vhdStream.Flush();
          return;
        } catch {
          // fall through to rebuild
        }
      }
    }

    ModifyRebuilder.Remove(archive, entryNames, ReadDiskEntries, BuildImage);
  }

  // ── Maintenance ────────────────────────────────────────────────────

  /// <inheritdoc />
  public void Defragment(Stream archive)
    => Defragment(archive, new DefragOptions { Mode = DefragMode.ConsolidateAtStart });

  /// <inheritdoc />
  public void Defragment(Stream archive, DefragOptions options) {
    if (TryOpenVhdStream(archive) is { } vhdStream) {
      using (vhdStream) {
        var inner = InnerFsDetector.Detect(vhdStream);
        if (inner is IArchiveDefragmentable defrag) {
          try {
            vhdStream.Position = 0;
            defrag.Defragment(vhdStream, options);
            vhdStream.Flush();
            return;
          } catch {
            // fall through to rebuild
          }
        }
      }
    }

    DefragRebuilder.Rebuild(archive, options, ReadDiskEntries, BuildImage);
  }

  /// <inheritdoc />
  public void Shrink(Stream input, Stream output)
    => RawDiskShrinkRebuilder.Shrink(
      input,
      output,
      static stream => {
        using var reader = new VhdReader(stream);
        var entry = reader.Entries.First(e => !e.IsDirectory);
        return reader.Extract(entry);
      },
      static disk => {
        var writer = new VhdWriter();
        writer.SetDiskData(disk);
        return writer.BuildDynamic();
      },
      CanRebuildFlatVhd);

  // ── IRandomAccessBlockDeviceProvider ────────────────────────────────

  /// <summary>
  /// Exposes the VHD guest disk as 512-byte logical blocks. The VHD parser,
  /// BAT translation and dynamic-block allocation stay inside CompressionWorkbench;
  /// callers never need a loop device or host OS VHD mount.
  /// </summary>
  public IRandomAccessBlockDevice OpenBlockDevice(
      Stream image,
      bool writable,
      bool leaveOpen = true) {
    ArgumentNullException.ThrowIfNull(image);
    if (writable && !image.CanWrite)
      throw new NotSupportedException("Writable VHD block access requires a writable container stream.");

    var guest = new VhdStream(image, leaveOpen: leaveOpen);
    try {
      return new StreamBlockDevice(guest, 512, writable, leaveOpen: false);
    } catch {
      guest.Dispose();
      throw;
    }
  }

  // ── IPartitionEditable ─────────────────────────────────────────────

  /// <inheritdoc />
  /// <remarks>
  /// Returns a <see cref="VhdStream"/> bound to <paramref name="image"/>. For
  /// fixed VHDs this is a direct pass-through view over bytes
  /// [0 .. fileLength-512), so partition-table edits land at the same
  /// byte offsets a real disk would expose. Dynamic VHDs are also supported
  /// (writes allocate new BAT blocks on demand) but partition-editing on a
  /// freshly-created dynamic VHD requires the virtual size to be large
  /// enough to hold any new partitions.
  /// </remarks>
  /// <summary>
  /// Performs the open guest disk stream operation.
  /// </summary>
  public Stream OpenGuestDiskStream(Stream image) {
    ArgumentNullException.ThrowIfNull(image);
    if (!image.CanWrite)
      throw new NotSupportedException("Partition editing requires a writable VHD stream.");
    return new VhdStream(image, leaveOpen: true);
  }

  // ── Private helpers ────────────────────────────────────────────────

  private static bool CanRebuildFlatVhd(Stream stream) {
    if (stream.Length < 512) return false;
    Span<byte> footer = stackalloc byte[512];
    stream.Position = stream.Length - 512;
    stream.ReadExactly(footer);
    if (!footer[..8].SequenceEqual("conectix"u8)) {
      stream.Position = 0;
      stream.ReadExactly(footer);
      if (!footer[..8].SequenceEqual("conectix"u8)) return false;
    }

    var diskType = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(footer[60..64]);
    return diskType is 2 or 3; // fixed or dynamic; never flatten a differencing chain
  }

  /// <summary>
  /// Tries to open a <see cref="VhdStream"/> for a VHD (fixed or dynamic).
  /// Returns <c>null</c> if the stream is not a valid VHD (too small, bad magic).
  /// The caller owns the returned stream and must dispose it.
  /// </summary>
  private static VhdStream? TryOpenVhdStream(Stream stream) {
    try {
      if (stream.Length < 512) return null;

      // Check the footer at EOF
      stream.Position = stream.Length - 512;
      Span<byte> magic = stackalloc byte[8];
      stream.ReadExactly(magic);
      if (!"conectix"u8.SequenceEqual(magic)) {
        // Could be a dynamic VHD with footer copy at offset 0
        stream.Position = 0;
        stream.ReadExactly(magic);
        if (!"conectix"u8.SequenceEqual(magic))
          return null;
      }

      stream.Position = 0;
      return new VhdStream(stream, leaveOpen: true);
    } catch {
      stream.Position = 0;
      return null;
    }
  }

  /// <summary>
  /// Tries to open the inner FS as an <see cref="IArchiveModifiable"/> via <see cref="VhdStream"/>.
  /// </summary>
  private static bool TryDelegateModifiable(Stream archive, out VhdStream? vhdStream, out IArchiveModifiable? modifiable) {
    vhdStream = null;
    modifiable = null;
    var vs = TryOpenVhdStream(archive);
    if (vs == null) return false;

    var inner = InnerFsDetector.Detect(vs);
    if (inner is IArchiveModifiable mod) {
      vhdStream = vs;
      modifiable = mod;
      return true;
    }

    vs.Dispose();
    return false;
  }

  // ── Rebuild-path delegates (fallback) ──────────────────────────────

  private static IEnumerable<(string Name, byte[] Data)> ReadDiskEntries(Stream stream) {
    var r = new VhdReader(stream);
    foreach (var e in r.Entries) {
      if (e.IsDirectory) continue;
      yield return (e.Name, r.Extract(e));
    }
  }

  private static byte[] BuildImage(IReadOnlyList<(string Name, byte[] Data)> files) {
    // VHD wraps a single raw disk image; the first file is used as the disk data
    var diskData = files.Count > 0 ? files[0].Data : [];
    var w = new VhdWriter();
    w.SetDiskData(diskData);
    return w.Build();
  }
}
