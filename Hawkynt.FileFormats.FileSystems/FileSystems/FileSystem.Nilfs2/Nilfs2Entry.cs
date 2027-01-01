#pragma warning disable CS1591
namespace FileSystem.Nilfs2;

/// <summary>
/// Represents a nilfs 2 entry.
/// </summary>
public sealed class Nilfs2Entry {
  /// <summary>
  /// Gets or sets the name.
  /// </summary>
  public string Name { get; init; } = "";
  /// <summary>
  /// Gets or sets the size.
  /// </summary>
  public long Size { get; init; }
  /// <summary>
  /// Gets a value indicating whether is directory.
  /// </summary>
  public bool IsDirectory { get; init; }
  /// <summary>
  /// Gets or sets the data.
  /// </summary>
  public byte[] Data { get; init; } = [];

  /// <summary>
  /// Where the entry's bytes live in the image, for entries the reader leaves in
  /// place rather than copying. -1 when <see cref="Data" /> carries them.
  /// </summary>
  public long Offset { get; init; } = -1;

  /// <summary>When the contents last changed, where the volume records it.</summary>
  public DateTime? LastModified { get; init; }

  /// <summary>The inode, for an entry that is read through the log, or 0.</summary>
  internal ulong Inode { get; init; }

  /// <summary>Whether the entry tells of the volume itself and is no file on it.</summary>
  internal bool IsSynthetic { get; init; }
}
