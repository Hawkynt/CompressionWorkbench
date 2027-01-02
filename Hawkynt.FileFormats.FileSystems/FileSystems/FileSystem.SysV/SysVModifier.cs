#pragma warning disable CS1591
namespace FileSystem.SysV;

/// <summary>Changes single files of a System V volume where it lies. An edit that fails leaves the volume as it was.</summary>
public static class SysVModifier {
  /// <summary>Adds a file, or takes the name away from the one that has it. Folders in the path are made as needed.</summary>
  /// <exception cref="NotSupportedException">The volume is damaged.</exception>
  /// <exception cref="IOException">There is no free block or inode.</exception>
  public static void AddFile(Stream image, string name, byte[] data) {
    ArgumentNullException.ThrowIfNull(name);
    ArgumentNullException.ThrowIfNull(data);
    S5Editor.Edit(image, S5Family.SystemV, editor => editor.Add(name, data), grows: true);
  }

  /// <summary>Removes a file. Returns false if there is none or the name is that of a folder.</summary>
  public static bool RemoveFile(Stream image, string name) {
    ArgumentNullException.ThrowIfNull(name);
    return S5Editor.Edit(image, S5Family.SystemV, editor => !editor.IsFolder(name) && editor.Remove(name));
  }

  /// <summary>Entries of the free list in the superblock, and the number of free blocks.</summary>
  public static (ushort NFree, uint TFree) ReadFreeStats(Stream image) {
    var superblock = Superblock(image);
    return (superblock.FreeListLength, superblock.FreeBlocks);
  }

  /// <summary>Free inodes that the superblock lists, and the number of all.</summary>
  public static (ushort NInode, ushort TInode) ReadInodeStats(Stream image) {
    var superblock = Superblock(image);
    return (superblock.FreeInodeListLength, superblock.FreeInodes);
  }

  private static S5Superblock Superblock(Stream image) => S5Superblock.Read(image, S5Geometry.Parse(image, S5Family.SystemV), now: 0);
}
