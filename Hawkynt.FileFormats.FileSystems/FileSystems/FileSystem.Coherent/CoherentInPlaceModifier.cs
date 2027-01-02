#pragma warning disable CS1591
using Compression.Registry;
using FileSystem.SysV;

namespace FileSystem.Coherent;

/// <summary>Adds, replaces and removes files of a Coherent volume where it lies.</summary>
public static class CoherentInPlaceModifier {
  /// <summary>Adds files, all or none. Folders in their paths are made as needed.</summary>
  public static void Add(Stream image, IReadOnlyList<ArchiveInputInfo> inputs) {
    ArgumentNullException.ThrowIfNull(inputs);
    var files = FormatHelpers.FilesOnly(inputs).ToList();
    if (files.Count == 0) return;
    S5Editor.Edit(image, S5Family.Coherent, editor => files.TrueForAll(f => editor.Add(f.Name, f.Data)), grows: true);
  }

  /// <inheritdoc cref="CoherentModifier.AddFile"/>
  public static void Add(Stream image, string name, byte[] data) => CoherentModifier.AddFile(image, name, data);

  /// <summary>Gives a file other content. It keeps its inode, and with it its other names, owner and rights. One that is not there is added.</summary>
  /// <returns>Whether there was such a file.</returns>
  public static bool Replace(Stream image, string name, byte[] newData) {
    ArgumentNullException.ThrowIfNull(name);
    ArgumentNullException.ThrowIfNull(newData);
    return S5Editor.Edit(image, S5Family.Coherent, editor => editor.Replace(name, newData) || !editor.Add(name, newData), grows: true);
  }

  /// <inheritdoc cref="CoherentModifier.RemoveFile"/>
  public static bool Remove(Stream image, string name) => CoherentModifier.RemoveFile(image, name);
}
