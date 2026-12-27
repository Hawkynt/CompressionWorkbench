namespace FileFormat.Pack200;

/// <summary>A file a Pack200 archive holds: a class rebuilt from the bands, or a resource stored as it was.</summary>
/// <param name="Name">The path with '/' as separator; a directory ends with it.</param>
/// <param name="Data">The content.</param>
/// <param name="ModTime">Seconds since the Unix epoch, or zero when the archive has no time.</param>
/// <param name="IsClass">Whether the content was rebuilt from the class bands.</param>
public sealed record Pack200File(string Name, ReadOnlyMemory<byte> Data, long ModTime, bool IsClass) {
  /// <summary>Whether the entry is a directory.</summary>
  public bool IsDirectory => this.Name.EndsWith('/');
}
