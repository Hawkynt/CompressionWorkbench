#pragma warning disable CS1591
namespace FileSystem.ReiserFs;

/// <summary>
/// Reads a ReiserFS volume of format 3.5 or 3.6 as Linux does, with what is only in its log.
/// </summary>
public sealed class ReiserFsReader : IDisposable {
  private readonly ReiserFsVolume _volume;

  /// <summary>Every file, folder, link and device that Linux shows.</summary>
  public IReadOnlyList<ReiserFsEntry> Entries { get; }

  /// <summary>Volume label from the superblock <c>s_label</c> field (16 bytes, up to the first zero); empty in format 3.5, which has none.</summary>
  public string Label => this._volume.Label;

  /// <summary>Total size of the backing image in bytes.</summary>
  public long Length => this._volume.ImageLength;

  /// <summary>Block size in bytes, as the superblock records it.</summary>
  public int BlockSize => this._volume.BlockSize;

  /// <summary>The first thing that is wrong with the volume, or null.</summary>
  public string? Damage => this._volume.Damage;

  /// <summary>
  /// Initializes a new instance of <see cref="ReiserFsReader"/>.
  /// </summary>
  /// <exception cref="InvalidDataException">There is no ReiserFS superblock.</exception>
  public ReiserFsReader(Stream stream, bool leaveOpen = true) {
    this._volume = new ReiserFsVolume(stream, leaveOpen);
    this.Entries = [.. this._volume.Entries.Select(e => new ReiserFsEntry {
      Name = e.Path,
      Size = ReiserFsOperations.SizeOf(e.Object),
      IsDirectory = e.Object.IsFolder,
      LastModified = ReiserFsOperations.TimeOf(e.Object),
      Object = e.Object,
    })];
  }

  /// <summary>Reads a file, or the target of a link.</summary>
  /// <exception cref="InvalidDataException">The file is damaged.</exception>
  public byte[] Extract(ReiserFsEntry entry) {
    ArgumentNullException.ThrowIfNull(entry);
    if (entry.Size > Array.MaxLength) throw new IOException($"ReiserFS: '{entry.Name}' is {entry.Size:N0} bytes, past the array limit; use ExtractTo.");
    using var buffer = new MemoryStream();
    this.ExtractTo(entry, buffer);
    return buffer.ToArray();
  }

  /// <summary>Writes a file, or the target of a link, into <paramref name="destination"/> and returns its length.</summary>
  /// <exception cref="InvalidDataException">The file is damaged.</exception>
  public long ExtractTo(ReiserFsEntry entry, Stream destination) {
    ArgumentNullException.ThrowIfNull(entry);
    ArgumentNullException.ThrowIfNull(destination);
    if (entry.IsDirectory || entry.Object is not { } item) return 0;
    ReiserFsVolume.RequireSound(entry.Name, item);
    return this._volume.CopyTo(item, destination);
  }

  /// <summary>
  /// The blocks of an entry, as runs that follow one another both on the volume and in the item that
  /// points to them, each with the place of its first pointer. What lies in the tree itself is not
  /// among them.
  /// </summary>
  public IEnumerable<(long Offset, long Length, long PointerOffset)> EnumerateDataExtents(ReiserFsEntry entry) {
    ArgumentNullException.ThrowIfNull(entry);
    long size = this._volume.BlockSize;
    return entry.Object is { } item ? item.Runs.Select(r => (r.Block * size, r.Count * size, r.Pointer)) : [];
  }

  /// <summary>
  /// Releases resources held by this instance.
  /// </summary>
  public void Dispose() => this._volume.Dispose();
}
