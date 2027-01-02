#pragma warning disable CS1591
using FileSystem.SysV;

namespace FileSystem.Coherent;

/// <summary>Changes single files of a Coherent volume where it lies. An edit that fails leaves the volume as it was.</summary>
public static class CoherentModifier {
  /// <summary>Adds a file, or takes the name away from the one that has it. Folders in the path are made as needed.</summary>
  /// <exception cref="NotSupportedException">The volume is damaged.</exception>
  /// <exception cref="IOException">There is no free block or inode.</exception>
  public static void AddFile(Stream image, string name, byte[] data) {
    ArgumentNullException.ThrowIfNull(name);
    ArgumentNullException.ThrowIfNull(data);
    S5Editor.Edit(image, S5Family.Coherent, editor => editor.Add(name, data), grows: true);
  }

  /// <summary>Removes a file. Returns false if there is none or the name is that of a folder.</summary>
  /// <param name="wipeData">Kept for callers of earlier versions: the blocks are always cleared.</param>
  public static bool RemoveFile(Stream image, string name, bool wipeData = true) {
    ArgumentNullException.ThrowIfNull(name);
    return S5Editor.Edit(image, S5Family.Coherent, editor => !editor.IsFolder(name) && editor.Remove(name));
  }
}
