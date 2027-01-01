#pragma warning disable CS1591
namespace FileSystem.ReiserFs;

/// <summary>
/// A file, folder, link or device on a ReiserFS volume.
/// </summary>
public sealed class ReiserFsEntry {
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
  /// When the content was changed last, in UTC.
  /// </summary>
  public DateTime? LastModified { get; init; }
  internal ReiserObject? Object { get; init; }
}
