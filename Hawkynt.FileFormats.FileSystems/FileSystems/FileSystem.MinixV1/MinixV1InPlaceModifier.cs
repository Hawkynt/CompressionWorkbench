#pragma warning disable CS1591
using FileSystem.MinixFs;

namespace FileSystem.MinixV1;

/// <summary>
/// Changes single files of a MINIX v1 volume of any maker where they lie. Only the bitmaps, the
/// inodes, the folder and the blocks concerned are written, and they are written together: after
/// an error the image is as it was. A full volume is given another block behind its last one.
/// </summary>
public static class MinixV1InPlaceModifier {
  /// <summary>Stores a file under a path and makes the folders that are missing.</summary>
  /// <exception cref="IOException">The volume has no room for it.</exception>
  /// <exception cref="NotSupportedException">The volume is damaged.</exception>
  public static void AddFile(Stream image, string name, byte[] data) {
    ArgumentNullException.ThrowIfNull(image);
    ArgumentNullException.ThrowIfNull(name);
    ArgumentNullException.ThrowIfNull(data);
    MinixEditor.Edit(image, editor => editor.Add(name, data), grows: true);
  }

  /// <summary>Takes a name away, and the file with its last one. Returns false if there is none.</summary>
  public static bool RemoveFile(Stream image, string name, bool wipeData = true) {
    ArgumentNullException.ThrowIfNull(image);
    ArgumentNullException.ThrowIfNull(name);
    return MinixEditor.Edit(image, editor => editor.Remove(name), clearsFreedZones: wipeData);
  }

  /// <summary>Gives a file other content and keeps its inode and the blocks it has. Returns false if there is none.</summary>
  /// <exception cref="IOException">The volume has no room for it.</exception>
  public static bool Replace(Stream image, string name, byte[] data) {
    ArgumentNullException.ThrowIfNull(image);
    ArgumentNullException.ThrowIfNull(name);
    ArgumentNullException.ThrowIfNull(data);
    return MinixEditor.Edit(image, editor => editor.Replace(name, data), grows: true);
  }
}
