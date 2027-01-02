#pragma warning disable CS1591
namespace FileSystem.Qnx4;

/// <summary>Changes single files of a QNX4 volume where it lies. An edit that fails leaves the volume as it was.</summary>
public static class Qnx4Modifier {
  /// <summary>
  /// Adds a file, or takes the name away from the one that has it. Folders in the path are made as
  /// needed, and a full volume grows.
  /// </summary>
  /// <exception cref="NotSupportedException">The volume is damaged, or the name belongs to a folder or the file system.</exception>
  /// <exception cref="ArgumentException">The path names no file.</exception>
  /// <exception cref="IOException">There is no room.</exception>
  public static void AddFile(Stream image, string name, byte[] data) {
    ArgumentNullException.ThrowIfNull(name);
    ArgumentNullException.ThrowIfNull(data);
    Qnx4Operations.Add(image, [(name, data)]);
  }

  /// <summary>
  /// Removes a file. What it held and its name are cleared, whatever <paramref name="wipeData"/> says.
  /// </summary>
  /// <returns>False if there is none or the name is that of a folder.</returns>
  public static bool RemoveFile(Stream image, string name, bool wipeData = true) {
    ArgumentNullException.ThrowIfNull(name);
    return Qnx4Editor.Edit(image, editor => !editor.IsFolder(name) && editor.Remove(name));
  }
}
