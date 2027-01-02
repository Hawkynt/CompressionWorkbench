using FileSystem.MinixFs;

namespace FileSystem.SysV;

/// <summary>
/// Adds and removes files of a volume of any maker where they lie. Other names
/// of the same file, links, devices, owners and rights stay as they are.
/// </summary>
internal sealed class S5Editor {
  private const ushort FileMode = 0x81A4;
  private const ushort FolderMode = 0x41ED;

  private readonly MinixEditBuffer _image;
  private readonly S5Geometry _geometry;
  private readonly S5Superblock _superblock;
  private readonly SortedSet<uint> _freeInodes;
  private readonly bool _grows;
  private readonly uint _now = (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds();

  private S5Editor(Stream image, S5Family family, bool grows) {
    using var tree = new S5Tree(image, family);
    RequireChangeable(tree);
    this._image = new MinixEditBuffer(image);
    this._geometry = tree.Geometry.Converted();
    this._freeInodes = [.. tree.FreeInodes];
    // A volume that something else follows in the image cannot grow into it.
    this._grows = grows && image.Length <= this._geometry.End;
    if (tree.Geometry.IsLegacy) {
      var label = new byte[6];
      if (family == S5Family.SystemV) {
        this._image.Position = tree.Geometry.Start + 512 + 440;
        this._image.ReadExactly(label);
      }
      this._superblock = S5Superblock.Create(this._image, this._geometry, label, this._now);
    } else {
      this._superblock = S5Superblock.Read(this._image, this._geometry, this._now);
    }
    if (!tree.IsListExact) this._superblock.Rebuild(tree.IsUnused);
    else this._superblock.FreeBlocks = tree.UnusedBlocks;
  }

  /// <exception cref="NotSupportedException">The volume is damaged, or of a kind that is only read.</exception>
  public static void RequireChangeable(S5Tree tree) {
    if (tree.Damage is { } damage) throw new NotSupportedException($"{tree.Geometry.Name}: the volume was left unchanged, because it is damaged: {damage}.");
    if (tree.Geometry.ReadOnly is { } reason) throw new NotSupportedException($"{tree.Geometry.Name}: the volume was left unchanged, because {reason}.");
  }

  /// <summary>Changes an image, or leaves it as it was when an error occurs.</summary>
  /// <exception cref="NotSupportedException">The volume is damaged.</exception>
  /// <exception cref="IOException">There is no room.</exception>
  public static T Edit<T>(Stream image, S5Family family, Func<S5Editor, T> change, bool grows = false) {
    ArgumentNullException.ThrowIfNull(image);
    if (S5Operations.LaidOutAnew(image, family) is { } current) {
      var done = Edit(current, family, change, grows);
      image.Position = 0;
      current.WriteTo(image);
      image.SetLength(current.Length);
      return done;
    }

    var editor = new S5Editor(image, family, grows);
    var result = change(editor);
    editor._superblock.ListInodes(editor._freeInodes);
    editor._superblock.Write();
    editor._image.Commit();
    return result;
  }

  // ── files ───────────────────────────────────────────────────────────────

  /// <summary>Stores a file under a path, and makes the folders that are missing. The name leaves the file it had.</summary>
  public bool Add(string path, byte[] data) {
    var (folder, name) = this.OpenParent(path);
    if (this.Names(folder).FirstOrDefault(n => n.Name == name) is { Inode: not 0 } existing) {
      if (!path.Replace('\\', '/').TrimEnd('/').EndsWith(name, StringComparison.Ordinal))
        throw new NotSupportedException($"{this._geometry.Name}: the volume was left unchanged: '{path}' is too long for its names, and cut to '{name}' it names another file.");
      if (this.Open(existing.Inode).Kind == S5Kind.Folder)
        throw new NotSupportedException($"{this._geometry.Name}: the volume was left unchanged: '{path}' is a folder.");
      this.Unlink(folder, existing);
    }

    var file = this.Create(FileMode);
    this.Fill(file, data);
    this.Insert(folder, name, file.Number);
    return true;
  }

  /// <summary>Gives a file other content and keeps its inode, and with it every other name.</summary>
  public bool Replace(string path, byte[] data) {
    if (this.Find(path) is not var (_, entry)) return false;
    var file = this.Open(entry.Inode);
    if (file.Kind != S5Kind.File) return false;
    this.Clear(file);
    this.Fill(file, data);
    return true;
  }

  /// <summary>Takes a name away, and the file with its last one. A folder goes with all it holds.</summary>
  public bool Remove(string path) {
    if (this.Find(path) is not var (folder, entry)) return false;
    this.RemoveAll(this.Open(folder), entry);
    return true;
  }

  /// <summary>Whether a path names a folder.</summary>
  public bool IsFolder(string path) => this.Find(path) is var (_, entry) && this.Open(entry.Inode).Kind == S5Kind.Folder;

  private void RemoveAll(S5Inode folder, Entry entry) {
    var inode = this.Open(entry.Inode);
    if (inode.Kind != S5Kind.Folder) {
      this.Unlink(folder, entry);
      return;
    }
    foreach (var inner in this.Names(inode).ToList())
      if (inner.Name is not ("." or "..")) this.RemoveAll(this.Open(entry.Inode), inner);

    this.ClearEntry(folder, entry);
    --folder.Names;
    this.Save(folder);
    inode = this.Open(entry.Inode);
    this.Clear(inode);
    this.Free(inode);
  }

  private void Unlink(S5Inode folder, Entry entry) {
    this.ClearEntry(folder, entry);
    var inode = this.Open(entry.Inode);
    if (inode.Names > 1) {
      --inode.Names;
      inode.Touch(this._now, content: false);
      this.Save(inode);
      return;
    }
    if (inode.HasBlocks) this.Clear(inode);
    this.Free(inode);
  }

  // ── folders ─────────────────────────────────────────────────────────────

  private sealed record Entry(string Name, uint Inode, long At);

  /// <summary>The names in a folder, its own two among them.</summary>
  private IEnumerable<Entry> Names(S5Inode folder) {
    for (var at = 0L; at < folder.Size; at += this._geometry.BlockSize) {
      var offset = this._geometry.OffsetOf(this.BlockAt(folder, at / this._geometry.BlockSize));
      var block = this.Read(offset, (int)Math.Min(this._geometry.BlockSize, folder.Size - at));
      for (var i = 0; i + S5Geometry.EntrySize <= block.Length; i += S5Geometry.EntrySize)
        if (this._geometry.Read16(block.AsSpan(i)) is var inode and not 0)
          yield return new Entry(MinixName.Decode(block.AsSpan(i + 2, S5Geometry.NameLength)), inode, offset + i);
    }
  }

  private void Insert(S5Inode folder, string name, uint inode) {
    var record = new byte[S5Geometry.EntrySize];
    this._geometry.Write16(record, (ushort)inode);
    System.Text.Encoding.UTF8.GetBytes(name).CopyTo(record.AsSpan(2));

    folder.Touch(this._now, content: true);
    for (var at = 0L; at < folder.Size; at += S5Geometry.EntrySize) {
      var offset = this._geometry.OffsetOf(this.BlockAt(folder, at / this._geometry.BlockSize)) + at % this._geometry.BlockSize;
      if (this._geometry.Read16(this.Read(offset, 2)) != 0) continue;
      this.Write(offset, record);
      this.Save(folder);
      return;
    }

    var (block, within) = Math.DivRem(folder.Size, (uint)this._geometry.BlockSize);
    if (within == 0) this.Append(folder, block, new byte[this._geometry.BlockSize]);
    this.Write(this._geometry.OffsetOf(this.BlockAt(folder, block)) + within, record);
    folder.Size += S5Geometry.EntrySize;
    this.Save(folder);
  }

  private void ClearEntry(S5Inode folder, Entry entry) {
    this.Write(entry.At, new byte[S5Geometry.EntrySize]);
    folder.Touch(this._now, content: true);
    this.Save(folder);
  }

  private (S5Inode Folder, string Name) OpenParent(string path) {
    var parts = MinixName.Split(path, S5Geometry.NameLength);
    if (parts.Count == 0) throw new ArgumentException($"'{path}' names no file.", nameof(path));
    var folder = this.Open(S5Geometry.RootInode);
    foreach (var part in parts[..^1]) {
      if (this.Names(folder).FirstOrDefault(n => n.Name == part) is { } entry) {
        folder = this.Open(entry.Inode);
        if (folder.Kind != S5Kind.Folder)
          throw new NotSupportedException($"{this._geometry.Name}: the volume was left unchanged: '{part}' in '{path}' is not a folder.");
        continue;
      }
      if (folder.Names >= S5Geometry.MaxNames) throw new IOException($"{this._geometry.Name}: a folder holds at most {S5Geometry.MaxNames - 2} others.");
      var made = this.Create(FolderMode);
      made.Names = 2;
      this.Insert(made, ".", made.Number);
      this.Insert(made, "..", folder.Number);
      this.Insert(folder, part, made.Number);
      ++folder.Names;
      this.Save(folder);
      folder = made;
    }
    return (folder, parts[^1]);
  }

  /// <summary>Looks a path up as it is written, and else regardless of case if only one name is meant then.</summary>
  private (uint Folder, Entry Entry)? Find(string path) {
    (uint Folder, Entry Entry)? found = null;
    foreach (var part in path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries)) {
      var folder = this.Open(found?.Entry.Inode ?? S5Geometry.RootInode);
      if (part is "." or ".." || folder.Kind != S5Kind.Folder) return null;
      var entries = this.Names(folder).ToList();
      var matches = entries.Where(e => e.Name == part).ToList();
      if (matches.Count == 0) matches = [.. entries.Where(e => e.Name.Equals(part, StringComparison.OrdinalIgnoreCase))];
      if (matches.Count != 1) return null;
      found = (folder.Number, matches[0]);
    }
    return found;
  }

  // ── inodes ──────────────────────────────────────────────────────────────

  private S5Inode Open(uint number) => new(number, this._geometry, this.Read(this._geometry.InodeOffset(number), S5Geometry.InodeSize));
  private void Save(S5Inode inode) => this.Write(this._geometry.InodeOffset(inode.Number), inode.Bytes);

  private S5Inode Create(ushort mode) {
    if (this._freeInodes.Count == 0) throw new IOException($"{this._geometry.Name}: the volume has no free inode.");
    var number = this._freeInodes.Min;
    this._freeInodes.Remove(number);
    return S5Inode.Create(number, this._geometry, mode, this._now);
  }

  private void Free(S5Inode inode) {
    this.Write(this._geometry.InodeOffset(inode.Number), new byte[S5Geometry.InodeSize]);
    this._freeInodes.Add(inode.Number);
  }

  // ── blocks ──────────────────────────────────────────────────────────────

  private void Fill(S5Inode inode, ReadOnlySpan<byte> data) {
    for (var block = 0L; block * this._geometry.BlockSize < data.Length; ++block) {
      var part = data[(int)(block * this._geometry.BlockSize)..];
      var content = new byte[this._geometry.BlockSize];
      part[..Math.Min(part.Length, content.Length)].CopyTo(content);
      this.Append(inode, block, content);
    }
    inode.Size = (uint)data.Length;
    inode.Touch(this._now, content: true);
    this.Save(inode);
  }

  /// <summary>Takes a block that is still free.</summary>
  private uint Take() {
    var block = this._superblock.Take();
    if (block != 0) return block;
    if (!this._grows || this._geometry.BlockCount >= S5Geometry.MaxBlocks) throw new IOException($"{this._geometry.Name}: the volume has no free block.");
    return (uint)this._geometry.BlockCount++;
  }

  /// <summary>Gives every block of a file back, without its content.</summary>
  private void Clear(S5Inode inode) {
    void Give(uint block, int depth) {
      if (block == 0) return;
      if (depth > 0) {
        var pointers = this.Read(this._geometry.OffsetOf(block), this._geometry.BlockSize);
        for (var i = 0; i < pointers.Length; i += 4) Give(this._geometry.Read32(pointers.AsSpan(i)), depth - 1);
      }
      this.Write(this._geometry.OffsetOf(block), new byte[this._geometry.BlockSize]);
      this._superblock.Give(block);
    }

    for (var slot = S5Geometry.PointerSlots - 1; slot >= 0; --slot) {
      Give(inode.GetPointer(slot), Math.Max(0, slot - S5Geometry.DirectBlocks + 1));
      inode.SetPointer(slot, 0);
    }
    inode.Size = 0;
  }

  /// <summary>Which pointer of an inode leads to a block of its file, and which pointers from there on.</summary>
  private (int Slot, int[] Path) PathTo(long index) {
    if (index < S5Geometry.DirectBlocks) return ((int)index, []);
    index -= S5Geometry.DirectBlocks;
    var reach = (long)this._geometry.PointersPerBlock;
    for (var depth = 1; depth <= 3; ++depth, reach *= this._geometry.PointersPerBlock) {
      if (index >= reach) {
        index -= reach;
        continue;
      }
      var path = new int[depth];
      for (var i = depth - 1; i >= 0; --i) (index, path[i]) = (index / this._geometry.PointersPerBlock, (int)(index % this._geometry.PointersPerBlock));
      return (S5Geometry.DirectBlocks + depth - 1, path);
    }
    throw new IOException($"{this._geometry.Name}: a file on this volume cannot be that long.");
  }

  private uint BlockAt(S5Inode inode, long index) {
    var (slot, path) = this.PathTo(index);
    var block = inode.GetPointer(slot);
    foreach (var step in path) block = this._geometry.Read32(this.Read(this._geometry.OffsetOf(block) + step * 4, 4));
    return block;
  }

  /// <summary>Puts a new block at the end of a file, with the pointer blocks it needs.</summary>
  private void Append(S5Inode inode, long index, byte[] content) {
    var (slot, path) = this.PathTo(index);
    var block = inode.GetPointer(slot);
    if (block == 0) inode.SetPointer(slot, block = this.TakeCleared(path.Length > 0 ? null : content));
    for (var i = 0; i < path.Length; ++i) {
      var at = this._geometry.OffsetOf(block) + path[i] * 4;
      block = this._geometry.Read32(this.Read(at, 4));
      if (block != 0) continue;
      block = this.TakeCleared(i < path.Length - 1 ? null : content);
      var pointer = new byte[4];
      this._geometry.Write32(pointer, block);
      this.Write(at, pointer);
    }
  }

  private uint TakeCleared(byte[]? content) {
    var block = this.Take();
    this.Write(this._geometry.OffsetOf(block), content ?? new byte[this._geometry.BlockSize]);
    return block;
  }

  private byte[] Read(long offset, int length) {
    var bytes = new byte[length];
    this._image.Position = offset;
    this._image.ReadExactly(bytes);
    return bytes;
  }

  private void Write(long offset, ReadOnlySpan<byte> bytes) {
    this._image.Position = offset;
    this._image.Write(bytes);
  }
}
