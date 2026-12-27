using Compression.Core.DiskImage;
using Compression.Core.Streams;

namespace FileFormat.AndroidSuper;

/// <summary>A partition as listed: its entry name and the slot whose metadata describes it.</summary>
internal sealed record SuperEntry(string Name, SuperMetadata Metadata, SuperPartition Partition, int Slot);

/// <summary>An opened <c>super</c> image: every slot's metadata and the contents of the partitions.</summary>
internal sealed class SuperImage {
  public const string Extension = ".img";

  private readonly Stream _stream;

  /// <summary>Metadata of each slot; null when neither of its copies is intact.</summary>
  public IReadOnlyList<SuperMetadata?> Slots { get; }

  /// <summary>Whether this is a <c>super_empty.img</c>: definitions without contents.</summary>
  public bool IsEmptyImage { get; }

  public SuperGeometry Geometry { get; }

  /// <summary>The first readable slot.</summary>
  public int MainSlot { get; }
  public SuperMetadata Main => this.Slots[this.MainSlot]!;

  private SuperImage(Stream stream, SuperGeometry geometry, IReadOnlyList<SuperMetadata?> slots, bool isEmptyImage) {
    this._stream = stream;
    this.Geometry = geometry;
    this.Slots = slots;
    this.IsEmptyImage = isEmptyImage;
    this.MainSlot = slots.TakeWhile(s => s is null).Count();
  }

  /// <summary>Opens an image; the stream stays the caller's.</summary>
  /// <exception cref="InvalidDataException">It has no intact geometry or no intact metadata.</exception>
  public static SuperImage Open(Stream stream) {
    ArgumentNullException.ThrowIfNull(stream);
    if (GeometryAt(stream, 0) is { } leading)
      return new(stream, leading, [SuperMetadata.Read(stream, SuperGeometry.AreaSize, leading)], true);
    var geometry = GeometryAt(stream, SuperGeometry.ReservedBytes) ?? GeometryAt(stream, SuperGeometry.ReservedBytes + SuperGeometry.AreaSize)
      ?? throw new InvalidDataException("Android super: neither copy of the geometry is intact.");

    var slots = new List<SuperMetadata?>();
    InvalidDataException? reason = null;
    for (var slot = 0; slot < geometry.SlotCount && geometry.MetadataOffset(slot, 0) < stream.Length; ++slot) {
      SuperMetadata? metadata = null;
      for (var copy = 0; copy < 2 && metadata is null; ++copy)
        try {
          metadata = SuperMetadata.Read(stream, geometry.MetadataOffset(slot, copy), geometry);
        } catch (InvalidDataException e) {
          reason ??= e;
        }
      slots.Add(metadata);
    }
    return slots.Exists(s => s is not null)
      ? new(stream, geometry, slots, false)
      : throw reason ?? new InvalidDataException("Android super: the image ends before its metadata.");
  }

  private static SuperGeometry? GeometryAt(Stream stream, long offset) {
    if (stream.Length < offset + SuperGeometry.StructSize)
      return null;
    var data = new byte[SuperGeometry.StructSize];
    stream.Position = offset;
    stream.ReadExactly(data);
    return SuperGeometry.TryParse(data);
  }

  /// <summary>
  /// The partitions of the main slot, then those other slots describe differently, in a directory
  /// for the slot. An empty image has none: it holds no contents.
  /// </summary>
  public List<SuperEntry> Entries() {
    var result = new List<SuperEntry>();
    if (this.IsEmptyImage)
      return result;
    for (var slot = this.MainSlot; slot < this.Slots.Count; ++slot)
      if (this.Slots[slot] is { } metadata)
        foreach (var partition in metadata.Partitions)
          if (!result.Exists(e => e.Partition.Matches(partition)))
            result.Add(new((slot == this.MainSlot ? "" : $"slot{slot}/") + SuperMetadata.EffectiveName(partition, slot) + Extension, metadata, partition, slot));
    return result;
  }

  /// <summary>Why a partition's contents cannot be read, or null.</summary>
  public string? Unavailable(SuperEntry entry) {
    foreach (var extent in entry.Partition.Extents)
      if (extent.Type is not (SuperExtent.Linear or SuperExtent.Zero))
        return $"it uses mapping type {extent.Type}, which is not known";
      else if (extent is { Type: SuperExtent.Linear, Device: 0 } && extent.End * SuperMetadata.SectorSize > this._stream.Length)
        return "the image ends before it";
      else if (extent is { Type: SuperExtent.Linear, Device: > 0 } && this.FindDevice(entry, extent.Device) is null)
        return $"it continues on the block device '{DeviceName(entry, extent.Device)}'; put super_{DeviceName(entry, extent.Device)}.img beside the image";
    return null;
  }

  private static string DeviceName(SuperEntry entry, int device) => SuperMetadata.EffectiveName(entry.Metadata.Devices[device], entry.Slot);

  /// <summary>The image of another block device of the set, beside this one: named for it, and as long as the metadata says.</summary>
  private string? FindDevice(SuperEntry entry, int device) {
    var name = DeviceName(entry, device);
    if (this._stream is not FileStream { Name: var path } || name.AsSpan().ContainsAny('/', '\\') || Path.GetDirectoryName(path) is not { } directory)
      return null;
    return new[] { $"super_{name}{Extension}", name + Extension }.Select(file => Path.Combine(directory, file))
      .FirstOrDefault(file => File.Exists(file) && new FileInfo(file).Length == entry.Metadata.Devices[device].Size
        && entry.Partition.Extents.TrueForAll(e => e.Type != SuperExtent.Linear || e.Device != device || e.End * SuperMetadata.SectorSize <= entry.Metadata.Devices[device].Size));
  }

  /// <summary>Opens a partition's contents, read in place.</summary>
  /// <exception cref="IOException">They cannot be read; the message says why.</exception>
  public Stream OpenPartition(SuperEntry entry) {
    if (this.Unavailable(entry) is { } reason)
      throw new IOException($"Android super: partition '{Path.GetFileNameWithoutExtension(entry.Name)}': {reason}.");
    var devices = new Dictionary<int, FileStream>();
    try {
      var pieces = new List<Stream>();
      foreach (var extent in entry.Partition.Extents.Where(e => e.Sectors > 0)) {
        long offset = extent.FirstSector * SuperMetadata.SectorSize, length = extent.Sectors * SuperMetadata.SectorSize;
        if (extent.Type == SuperExtent.Zero)
          pieces.Add(new ZeroStream(length));
        else if (extent.Device == 0)
          pieces.Add(new PartitionWindowStream(this._stream, offset, length));
        else {
          if (!devices.TryGetValue(extent.Device, out var device))
            devices.Add(extent.Device, device = File.OpenRead(this.FindDevice(entry, extent.Device)!));
          pieces.Add(new PartitionWindowStream(device, offset, length, leaveOpen: false));
        }
      }
      return pieces.Count == 0 ? new MemoryStream([], writable: false) : new ConcatenatedStream([.. pieces]);
    } catch {
      foreach (var device in devices.Values) device.Dispose();
      throw;
    }
  }

  /// <summary>The bytes of an extent that maps to zeros.</summary>
  private sealed class ZeroStream(long length) : Stream {
    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length => length;
    public override long Position { get; set; }
    public override int Read(byte[] buffer, int offset, int count) {
      var n = (int)Math.Clamp(length - this.Position, 0, count);
      buffer.AsSpan(offset, n).Clear();
      this.Position += n;
      return n;
    }
    public override long Seek(long offset, SeekOrigin origin)
      => this.Position = offset + origin switch { SeekOrigin.Begin => 0, SeekOrigin.Current => this.Position, _ => length };
    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
  }
}
