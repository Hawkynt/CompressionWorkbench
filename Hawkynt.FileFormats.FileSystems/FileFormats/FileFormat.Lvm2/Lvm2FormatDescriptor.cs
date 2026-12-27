#pragma warning disable CS1591
using Compression.Core.DiskImage.Lvm;
using Compression.Registry;

namespace FileFormat.Lvm2;

/// <summary>
/// A Linux LVM2 physical volume: lists the logical volumes of its group, each as the filesystem or
/// disk inside it or as <c>name.raw</c>, plus the group's metadata text. Linear, striped, mirrored,
/// RAID 0/1/4/5/6/10, snapshot and thin volumes read as device-mapper shows them; a group on
/// several disks is completed from the physical volumes in the same directory. Read-only.
/// </summary>
/// <remarks>Specification: <c>docs/LVM2-ON-DISK.md</c>.</remarks>
public sealed class Lvm2FormatDescriptor : IFormatDescriptor, IArchiveFormatOperations, ISyntheticEntryNames {
  private const string WholeEntry = "FULL.lvm";

  private static readonly IReadOnlySet<string> Synthetic =
    new HashSet<string>(StringComparer.OrdinalIgnoreCase) { LvmVolumeLister.MetadataName, WholeEntry };

  public string Id => "Lvm2";
  public string DisplayName => "LVM2 volume group";
  public FormatCategory Category => FormatCategory.Archive;
  public FormatCapabilities Capabilities =>
    FormatCapabilities.CanList | FormatCapabilities.CanExtract | FormatCapabilities.CanTest |
    FormatCapabilities.SupportsMultipleEntries | FormatCapabilities.SupportsDirectories;
  public string DefaultExtension => ".lvm";
  public IReadOnlyList<string> Extensions => [".lvm"];
  public IReadOnlyList<string> CompoundExtensions => [];

  /// <summary>The label, in any of the four sectors lvm2 looks at; it writes the second.</summary>
  public IReadOnlyList<MagicSignature> MagicSignatures { get; } = [.. new[] { 1, 0, 2, 3 }.Select(LabelIn)];

  /// <summary><c>LABELONE</c>, the number of its own sector, and <c>LVM2 001</c> behind CRC and offset.</summary>
  private static MagicSignature LabelIn(int sector) {
    var bytes = new byte[32];
    var mask = new byte[32];
    "LABELONE"u8.CopyTo(bytes);
    bytes[8] = (byte)sector;
    "LVM2 001"u8.CopyTo(bytes.AsSpan(24));
    mask.AsSpan(0, 16).Fill(0xFF);
    mask.AsSpan(24).Fill(0xFF);
    return new(bytes, Offset: sector * 512, Confidence: 0.97, Mask: mask);
  }

  public IReadOnlyList<FormatMethodInfo> Methods => [new("stored", "Stored")];
  public string? TarCompressionFormatId => null;
  public AlgorithmFamily Family => AlgorithmFamily.Archive;
  public string Description => "Linux LVM2 physical volume; logical volumes (linear, striped, mirror, RAID, snapshot, thin) with the filesystems in them";
  public IReadOnlySet<string> SyntheticEntryNames => Synthetic;

  public List<ArchiveEntryInfo> List(Stream stream, string? password) {
    try {
      using var group = LvmVolumeGroup.OpenWithNeighbours(stream);
      if (group is not null)
        return LvmVolumeLister.List(group, password);
    } catch (Exception e) when (e is InvalidDataException or IOException) {
      // damaged metadata: the volume as a whole
    }
    return [new(0, WholeEntry, stream.Length, stream.Length, "stored", false, false, null)];
  }

  public void Extract(Stream stream, string outputDir, string? password, string[]? files) {
    using var group = Open(stream);
    LvmVolumeLister.Extract(group, outputDir, password, files);
  }

  /// <summary>Opens a volume, or a file inside its filesystem, in place.</summary>
  public Stream OpenEntry(Stream archive, string entryName, string? password) {
    ArgumentNullException.ThrowIfNull(archive);
    var group = Open(archive);
    Stream? entry = null;
    try {
      entry = LvmVolumeLister.OpenEntry(group, entryName, password);
    } finally {
      if (entry is null)
        group.Dispose();
    }
    return entry is not null
      ? new GroupEntryStream(entry, group)
      : ((IArchiveFormatOperations)new ExtractingView(this)).OpenEntry(archive, entryName, password);
  }

  private static LvmVolumeGroup Open(Stream stream) => LvmVolumeGroup.OpenWithNeighbours(stream)
    ?? throw new InvalidDataException("LVM2: no intact volume group metadata on this physical volume or beside it.");

  /// <summary>Exposes List/Extract without the OpenEntry override, to reach the interface default.</summary>
  private sealed class ExtractingView(Lvm2FormatDescriptor owner) : IArchiveFormatOperations {
    public List<ArchiveEntryInfo> List(Stream stream, string? password) => owner.List(stream, password);
    public void Extract(Stream stream, string outputDir, string? password, string[]? files) => owner.Extract(stream, outputDir, password, files);
  }

  /// <summary>An entry that keeps the group's other disks open for as long as it is read.</summary>
  private sealed class GroupEntryStream(Stream inner, LvmVolumeGroup group) : Stream {
    public override bool CanRead => inner.CanRead;
    public override bool CanSeek => inner.CanSeek;
    public override bool CanWrite => false;
    public override long Length => inner.Length;
    public override long Position { get => inner.Position; set => inner.Position = value; }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
    public override int Read(Span<byte> buffer) => inner.Read(buffer);
    public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    protected override void Dispose(bool disposing) {
      if (disposing) {
        inner.Dispose();
        group.Dispose();
      }
      base.Dispose(disposing);
    }
  }
}
