#pragma warning disable CS1591
using Compression.Registry;

namespace FileSystem.SysV;

/// <summary>Adds, replaces and removes files of a System V volume where it lies.</summary>
public static class SysVInPlaceModifier {
  /// <summary>Adds files, all or none. Folders in their paths are made as needed.</summary>
  public static void Add(Stream image, IReadOnlyList<ArchiveInputInfo> inputs) {
    ArgumentNullException.ThrowIfNull(inputs);
    var files = FormatHelpers.FilesOnly(inputs).ToList();
    S5Editor.Edit(image, S5Family.SystemV, editor => files.TrueForAll(f => editor.Add(f.Name, f.Data)), grows: true);
  }

  /// <inheritdoc cref="SysVModifier.AddFile"/>
  public static void Add(Stream image, string name, byte[] data) => SysVModifier.AddFile(image, name, data);

  /// <summary>Gives a file other content. It keeps its inode, and with it its other names, owner and rights.</summary>
  /// <returns>False if there is no such file.</returns>
  public static bool Replace(Stream image, string name, byte[] newData) {
    ArgumentNullException.ThrowIfNull(name);
    ArgumentNullException.ThrowIfNull(newData);
    return S5Editor.Edit(image, S5Family.SystemV, editor => editor.Replace(name, newData), grows: true);
  }

  /// <inheritdoc cref="SysVModifier.RemoveFile"/>
  public static bool Remove(Stream image, string name) => SysVModifier.RemoveFile(image, name);

  /// <inheritdoc cref="SysVModifier.ReadFreeStats"/>
  public static (ushort NFree, uint TFree) ReadFreeStats(Stream image) => SysVModifier.ReadFreeStats(image);

  /// <inheritdoc cref="SysVModifier.ReadInodeStats"/>
  public static (ushort NInode, ushort TInode) ReadInodeStats(Stream image) => SysVModifier.ReadInodeStats(image);
}
