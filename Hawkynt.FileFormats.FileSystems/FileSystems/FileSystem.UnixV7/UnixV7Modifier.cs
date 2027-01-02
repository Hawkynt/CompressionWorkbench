#pragma warning disable CS1591
using FileSystem.SysV;

namespace FileSystem.UnixV7;

/// <summary>Changes single files of a V7 volume where it lies. An edit that fails leaves the volume as it was.</summary>
public static class UnixV7Modifier {
  /// <summary>Adds a file, or takes the name away from the one that has it. Folders in the path are made as needed.</summary>
  /// <exception cref="NotSupportedException">The volume is damaged.</exception>
  /// <exception cref="IOException">There is no free block or inode.</exception>
  public static void AddFile(Stream image, string name, byte[] data) {
    ArgumentNullException.ThrowIfNull(name);
    ArgumentNullException.ThrowIfNull(data);
    S5Editor.Edit(image, S5Family.V7, editor => editor.Add(name, data), grows: true);
  }

  /// <summary>Removes a file. Returns false if there is none or the name is that of a folder.</summary>
  public static bool RemoveFile(Stream image, string name) {
    ArgumentNullException.ThrowIfNull(name);
    return S5Editor.Edit(image, S5Family.V7, editor => !editor.IsFolder(name) && editor.Remove(name));
  }
}
