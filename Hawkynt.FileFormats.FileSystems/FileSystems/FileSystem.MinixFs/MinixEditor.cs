using Compression.Registry;

namespace FileSystem.MinixFs;

/// <summary>
/// Adds and removes files of a MINIX volume of any version and maker where they lie. Other names
/// of the same file, links, devices, owners and times stay as they are.
/// </summary>
internal sealed class MinixEditor {
  private const uint RootInode = 1;

  private readonly MinixEditBuffer _buffer;
  private readonly MinixMountedVolume _volume;
  private readonly HashSet<uint> _touched = [RootInode];
  private readonly bool _hasTimes;

  private MinixEditor(Stream image, bool grows, bool clearsFreedZones) {
    using (var tree = new MinixTree(image)) {
      if (tree.Damage is { } damage) throw new NotSupportedException($"MINIX: the volume was left unchanged, because it is damaged: {damage}.");
      this._hasTimes = tree.HasTimes;
    }
    this._buffer = new MinixEditBuffer(image);
    this._volume = new MinixMountedVolume(this._buffer, MinixMountedGeometry.Parse(this._buffer)) { GrowsWhenFull = grows, ClearsFreedZones = clearsFreedZones };
  }

  /// <summary>Changes an image, or leaves it as it was when an error occurs.</summary>
  /// <exception cref="NotSupportedException">The volume is damaged.</exception>
  /// <exception cref="IOException">There is no room.</exception>
  public static T Edit<T>(Stream image, Func<MinixEditor, T> change, bool grows = false, bool clearsFreedZones = true) {
    var editor = new MinixEditor(image, grows, clearsFreedZones);
    var result = change(editor);
    if (!editor._hasTimes) editor.ForgetTimes();
    editor._buffer.Commit();
    return result;
  }

  /// <summary>A volume of this library has no times, so that the same files always give the same bytes.</summary>
  private void ForgetTimes() {
    foreach (var number in this._touched) {
      if (!this._volume.IsInodeAllocated(number)) continue;
      var inode = this._volume.ReadInode(number);
      inode.AccessTime = inode.ModifyTime = inode.ChangeTime = 0;
      this._volume.WriteInode(inode);
    }
  }

  private MinixMountedInode Open(uint number) {
    this._touched.Add(number);
    return this._volume.ReadInode(number);
  }

  /// <summary>Stores a file under a path, and makes the folders that are missing. The name leaves the file it had.</summary>
  public bool Add(string path, byte[] data) {
    var (folder, name) = this.OpenParent(path);
    if (this._volume.FindDirectoryEntry(folder, name) is { } existing) {
      if (!path.Replace('\\', '/').TrimEnd('/').EndsWith(name, StringComparison.Ordinal))
        throw new NotSupportedException($"MINIX: the volume was left unchanged: '{path}' is too long for its names, and cut to '{name}' it names another file.");
      if (this._volume.ReadInode(existing.Inode).Kind == FilesystemNodeKind.Directory)
        throw new NotSupportedException($"MINIX: the volume was left unchanged: '{path}' is a folder.");
      this.Unlink(folder, name, existing.Inode);
      folder = this.Open(folder.Number);
    }

    var file = this._volume.AllocateInode(FilesystemNodeKind.RegularFile);
    this._touched.Add(file.Number);
    this._volume.WriteFileBytes(file, 0, data);
    this._volume.InsertDirectoryEntry(folder, name, file.Number);
    return true;
  }

  /// <summary>Gives a file other content and keeps its inode, and with it every other name.</summary>
  public bool Replace(string path, byte[] data) {
    if (this.Find(path) is not var (_, _, number)) return false;
    var file = this.Open(number);
    if (file.Kind != FilesystemNodeKind.RegularFile) return false;
    this._volume.SetFileLength(file, Math.Min(data.Length, file.Size));
    this._volume.WriteFileBytes(file, 0, data);
    return true;
  }

  /// <summary>Takes a name away, and the file with its last one. A folder goes with all it holds.</summary>
  public bool Remove(string path) {
    if (this.Find(path) is not var (folder, name, number)) return false;
    this.RemoveAll(folder, name, number);
    return true;
  }

  private void RemoveAll(uint folder, string name, uint number) {
    var inode = this.Open(number);
    if (inode.Kind != FilesystemNodeKind.Directory) {
      this.Unlink(this.Open(folder), name, number);
      return;
    }
    foreach (var entry in this._volume.ReadDirectoryEntries(inode))
      if (entry.Name is not ("." or "..")) this.RemoveAll(number, entry.Name, entry.Inode);

    var parent = this.Open(folder);
    this._volume.RemoveDirectoryEntry(parent, name, number);
    parent = this.Open(folder);
    --parent.Links;
    this._volume.WriteInode(parent);
    this._volume.FreeInode(this.Open(number));
  }

  private void Unlink(MinixMountedInode folder, string name, uint number) {
    this._volume.RemoveDirectoryEntry(folder, name, number);
    var inode = this.Open(number);
    --inode.Links;
    MinixMountedVolume.Touch(inode, modify: false, change: true);
    this._volume.WriteInode(inode);
    if (inode.Links == 0) this._volume.FreeInode(inode);
  }

  private (MinixMountedInode Folder, string Name) OpenParent(string path) {
    var parts = MinixName.Split(path, this._volume.Geometry.NameLength);
    if (parts.Count == 0) throw new ArgumentException($"'{path}' names no file.", nameof(path));
    var folder = this.Open(RootInode);
    foreach (var part in parts[..^1]) {
      if (this._volume.FindDirectoryEntry(folder, part) is { } entry) {
        folder = this.Open(entry.Inode);
        if (folder.Kind != FilesystemNodeKind.Directory)
          throw new NotSupportedException($"MINIX: the volume was left unchanged: '{part}' in '{path}' is not a folder.");
        continue;
      }
      if (folder.Links >= this._volume.Geometry.MaxLinks) throw new IOException($"MINIX: a folder of this version holds at most {this._volume.Geometry.MaxLinks - 2} others.");
      var made = this._volume.AllocateInode(FilesystemNodeKind.Directory);
      this._touched.Add(made.Number);
      this._volume.InitializeDirectory(made, folder.Number);
      this._volume.InsertDirectoryEntry(folder, part, made.Number);
      ++folder.Links;
      this._volume.WriteInode(folder);
      folder = made;
    }
    return (folder, parts[^1]);
  }

  /// <summary>Looks a path up as it is written, and else regardless of case if only one name is meant then.</summary>
  private (uint Folder, string Name, uint Inode)? Find(string path) {
    (uint Folder, string Name, uint Inode) found = (RootInode, "", RootInode);
    foreach (var part in path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries)) {
      var folder = this._volume.ReadInode(found.Inode);
      if (part is "." or ".." || folder.Kind != FilesystemNodeKind.Directory) return null;
      var entries = this._volume.ReadDirectoryEntries(folder);
      var matches = entries.Where(e => e.Name == part).ToList();
      if (matches.Count == 0) matches = entries.Where(e => e.Name.Equals(part, StringComparison.OrdinalIgnoreCase)).ToList();
      if (matches.Count != 1) return null;
      found = (folder.Number, matches[0].Name, matches[0].Inode);
    }
    return found.Name.Length == 0 ? null : found;
  }
}
