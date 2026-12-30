#pragma warning disable CS1591
namespace FileSystem.Lustre;

/// <summary>
/// Represents a lustre entry.
/// </summary>
public sealed class LustreEntry {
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
  /// Gets or sets the offset.
  /// </summary>
  public long Offset { get; init; }
  /// <summary>
  /// Gets or sets the data.
  /// </summary>
  public byte[] Data { get; init; } = [];
  /// <summary>Why the contents cannot be given back, or <see langword="null" /> when <see cref="Data" /> has them.</summary>
  internal Exception? Problem { get; init; }
}
