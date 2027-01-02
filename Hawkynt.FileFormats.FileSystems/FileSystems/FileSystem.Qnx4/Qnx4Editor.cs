using System.Buffers.Binary;
using System.Collections;
using System.Text;
using FileSystem.MinixFs;
using static FileSystem.Qnx4.Qnx4Layout;

namespace FileSystem.Qnx4;

/// <summary>
/// Adds and removes files of a volume of any maker where they lie. Other names of the same file,
/// links, devices, owners and rights stay as they are.
/// </summary>
internal sealed class Qnx4Editor {
  private const int BitsPerBlock = BlockSize * 8;
  private const int FolderBlocks = 8;
  private const int InodeFileBlocks = 16;

  private readonly MinixEditBuffer _image;
  private readonly bool _grows;
  private readonly uint _now = (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
  private readonly Qnx4Node _bitmap;
  private readonly Qnx4Node _inodeFile;
  private readonly Qnx4Node? _longNames;
  private readonly SortedSet<long> _freeInodes;
  private readonly BitArray _used;
  private uint _end;
  private uint _limit;
  private uint _next = 2;

  private Qnx4Editor(Stream image, bool grows) {
    using var tree = new Qnx4Tree(image);
    RequireChangeable(tree);
    this._image = new MinixEditBuffer(image);
    (this._bitmap, this._inodeFile, this._longNames) = (tree.Bitmap!, tree.InodeFile!, tree.LongNames);
    this._freeInodes = [.. Qnx4Tree.FreeInodes(this._inodeFile, this.Read)];
    this._end = tree.BlockCount;
    // A volume that something else follows in the image cannot grow into it.
    this._grows = grows && image.Length <= (long)this._end * BlockSize;
    this._used = new BitArray((int)this._end);
    for (var block = 0u; block < this._end; ++block) this._used[(int)block] = !tree.IsFree(block);
    // What the image does not hold cannot be used, unless the image may grow.
    this._limit = this._grows ? this._end : (uint)Math.Min(this._end, image.Length / BlockSize);
  }

  /// <exception cref="NotSupportedException">The volume is damaged.</exception>
  public static void RequireChangeable(Qnx4Tree tree) {
    if (tree.Damage is { } damage) throw new NotSupportedException($"QNX4: the volume was left unchanged, because it is damaged: {damage}.");
  }

  /// <summary>Changes an image, or leaves it as it was when an error occurs.</summary>
  /// <exception cref="NotSupportedException">The volume is damaged.</exception>
  /// <exception cref="IOException">There is no room.</exception>
  public static T Edit<T>(Stream image, Func<Qnx4Editor, T> change, bool grows = false) {
    ArgumentNullException.ThrowIfNull(image);
    if (Qnx4Operations.LaidOutAnew(image) is { } current) {
      var done = Edit(current, change, grows);
      image.Position = 0;
      current.WriteTo(image);
      image.SetLength(current.Length);
      return done;
    }

    var editor = new Qnx4Editor(image, grows);
    var result = change(editor);
    editor.WriteBitmap();
    editor._image.Commit();
    return result;
  }

  // ── files ───────────────────────────────────────────────────────────────

  /// <summary>Stores a file under a path, and makes the folders that are missing. The name leaves the file it had.</summary>
  public bool Add(string path, byte[] data) {
    ArgumentNullException.ThrowIfNull(data);
    var at = 0;
    foreach (var run in this.Add(path, data.Length, this._now)) {
      var bytes = new byte[run.Count * BlockSize];
      data.AsSpan(at, Math.Min(bytes.Length, data.Length - at)).CopyTo(bytes);
      this.Write((long)run.Block * BlockSize, bytes);
      at += bytes.Length;
    }
    return true;
  }

  /// <summary>Makes a file of a length, and returns the blocks that its content belongs in.</summary>
  public IReadOnlyList<Qnx4Run> Add(string path, long length, uint time) {
    // off_t of QNX 4 has 32 bits and a sign.
    if (length > int.MaxValue) throw new NotSupportedException($"QNX4: '{path}' is too long: a file holds at most 2 GiB - 1 byte.");
    var (folder, name) = this.OpenParent(path);
    if (this.Names(folder).FirstOrDefault(n => n.Name == name) is { } existing) {
      if (!path.Replace('\\', '/').TrimEnd('/').EndsWith(name, StringComparison.Ordinal))
        throw new NotSupportedException($"QNX4: the volume was left unchanged: '{path}' is too long for its names, and cut to '{name}' it names another file.");
      if (this.Open(existing.Record.Target).IsFolder) throw new NotSupportedException($"QNX4: the volume was left unchanged: '{path}' is a folder.");
      this.Unlink(folder, existing);
    }

    var file = new Qnx4Node(Qnx4Inode.Create(Qnx4Layout.FileMode, FileUsed | FileModified, time));
    this.Insert(folder, name, file.Inode);
    this.Append(file, (uint)((length + BlockSize - 1) / BlockSize));
    file.Inode.Size = (uint)length;
    this.Save(file);
    return file.Runs;
  }

  /// <summary>Takes a name away, and the file with its last one. A folder goes with all it holds.</summary>
  public bool Remove(string path) {
    if (Qnx4Tree.IsSystemName(path.Replace('\\', '/').Trim('/'))) throw new NotSupportedException($"QNX4: the volume was left unchanged: '{path}' belongs to the file system.");
    if (this.Find(path) is not var (folder, entry)) return false;
    this.RemoveAll(folder, entry);
    return true;
  }

  /// <summary>Whether a path names a folder.</summary>
  public bool IsFolder(string path) => this.Find(path) is var (_, entry) && this.Open(entry.Record.Target).IsFolder;

  private void RemoveAll(long folderAt, Entry entry) {
    var node = this.Open(entry.Record.Target);
    if (node.IsFolder) {
      foreach (var inner in this.Names(node).ToList())
        if (inner.Name is not ("." or "..")) this.RemoveAll(node.Inode.At, inner);
      node = this.Open(entry.Record.Target);
    }
    this.Unlink(this.Open(folderAt), entry);
  }

  /// <summary>Clears what removed names left in the folders, and returns how many bytes of it were not clear.</summary>
  public long ClearRemovedRecords() {
    var cleared = 0L;
    var removed = RemovedRecord();
    var pending = new Stack<long>([RootAt]);
    while (pending.TryPop(out var at)) {
      var isNeeded = false;
      foreach (var record in Qnx4Tree.Records(this.Open(at), this.Read).Reverse()) {
        if (record.IsLive) {
          isNeeded = true;
          if (record.Name is not ("." or "..") && this.Open(record.Target).IsFolder) pending.Push(record.Target);
          continue;
        }
        var bytes = this.Read(record.At, InodeSize);
        if ((bytes[InStatus] & FileBusy) != 0 || bytes.AsSpan().SequenceEqual(removed)) continue;
        if ((bytes[InStatus] != 0 || !isNeeded) && !bytes.AsSpan(0, InStatus).ContainsAnyExcept((byte)0)) continue;
        this.Write(record.At, removed);
        cleared += InodeSize;
      }
    }
    return cleared;
  }

  private void Unlink(Qnx4Node folder, Entry entry) {
    var node = this.Open(entry.Record.Target);
    this.Write(entry.Record.At, RemovedRecord());
    if (entry.Record.LongName != 0) this.Write(ByteOffsetOf(entry.Record.LongName), new byte[BlockSize]);
    if (node.IsFolder) --folder.Inode.Names;
    folder.Inode.Touch(this._now, content: true);
    this.Save(folder);

    if (!node.IsFolder && entry.Record.IsLink && node.Inode.Names > 1) {
      --node.Inode.Names;
      node.Inode.Touch(this._now, content: false);
      this.Save(node);
      return;
    }
    foreach (var run in node.Runs) this.Give(run);
    foreach (var block in node.Chain) this.Give(new Qnx4Run(block, 1));
    if (!entry.Record.IsLink) return;
    this.Write(node.Inode.At, new byte[InodeSize]);
    this._freeInodes.Add(node.Inode.At);
  }

  // ── folders ─────────────────────────────────────────────────────────────

  private sealed record Entry(string Name, Qnx4Tree.Record Record);

  /// <summary>The names in a folder, its own two among them.</summary>
  private IEnumerable<Entry> Names(Qnx4Node folder) {
    foreach (var record in Qnx4Tree.Records(folder, this.Read)) {
      if (!record.IsLive) continue;
      var name = record.Name;
      if (record.LongName != 0) name = MinixName.Decode(this.Read(ByteOffsetOf(record.LongName) + LongNameAt, BlockSize - LongNameAt));
      yield return new Entry(name, record);
    }
  }

  /// <summary>Gives an inode a name and its place: in the folder when the name is short, else in <c>.inodes</c>.</summary>
  private void Insert(Qnx4Node folder, string name, Qnx4Inode inode) {
    var bytes = Encoding.UTF8.GetBytes(name);
    var at = this.FreeRecord(folder);
    if (bytes.Length <= NameBytes) {
      bytes.CopyTo(inode.Bytes.AsSpan());
      inode.At = at;
    } else {
      inode.At = this.TakeInode();
      inode.Status |= FileInode;
      var longName = bytes.Length > LinkNameBytes ? this.StoreLongName(bytes, at) : 0;
      if (longName != 0) bytes = [.. bytes.AsSpan(0, LongNamePrefix), .. Encoding.ASCII.GetBytes($"~{longName:x8}")];
      this.WriteLink(at, bytes, inode.At, longName);
    }

    this.Write(inode.At, inode.Bytes);
    if (inode.Kind == Qnx4Kind.Folder) ++folder.Inode.Names;
    folder.Inode.Touch(this._now, content: true);
    this.Save(folder);
  }

  private void WriteLink(long at, ReadOnlySpan<byte> name, long target, uint longName = 0) {
    var record = new byte[InodeSize];
    name.CopyTo(record);
    BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(LinkBlock), ExtentValueFor(target / BlockSize));
    record[LinkIndex] = (byte)(target % BlockSize / InodeSize);
    BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(LinkLongName), longName);
    record[InStatus] = FileLink;
    this.Write(at, record);
  }

  private long FreeRecord(Qnx4Node folder) {
    foreach (var record in Qnx4Tree.Records(folder, this.Read))
      if (!record.IsLive && (this.Read(record.At + InStatus, 1)[0] & FileBusy) == 0) return record.At;
    return (long)this.Extend(folder, FolderBlocks) * BlockSize;
  }

  private long TakeInode() {
    if (this._freeInodes.Count == 0) {
      this.Extend(this._inodeFile, InodeFileBlocks);
      foreach (var free in Qnx4Tree.FreeInodes(this._inodeFile, this.Read)) this._freeInodes.Add(free);
    }
    var at = this._freeInodes.Min;
    this._freeInodes.Remove(at);
    return at;
  }

  /// <summary>Puts a full name into <c>.longfilenames</c>, and returns the number of its block.</summary>
  private uint StoreLongName(ReadOnlySpan<byte> name, long entry) {
    var file = this._longNames!;
    var block = Qnx4Tree.BlocksOf(file).FirstOrDefault(b => this.Read((long)b * BlockSize + LongNameStatus, 1)[0] != 1);
    if (block == 0) block = this.Extend(file, InodeFileBlocks);
    var record = new byte[BlockSize];
    BinaryPrimitives.WriteUInt32LittleEndian(record, ExtentValueFor(entry / BlockSize));
    record[LongNameIndex] = (byte)(entry % BlockSize / InodeSize);
    record[LongNameStatus] = 1;
    name.CopyTo(record.AsSpan(LongNameAt));
    this.Write((long)block * BlockSize, record);
    return ExtentValueFor(block);
  }

  /// <summary>Gives a folder or a file of the system more blocks, and returns the first one.</summary>
  private uint Extend(Qnx4Node file, int blocks) {
    // Blocks behind the length, if there are any, come first.
    var held = (uint)file.Runs.Sum(r => r.Count);
    var covered = file.Inode.Size / BlockSize;
    if (held == covered) {
      this.Append(file, this.HasRoom((uint)blocks) ? (uint)blocks : 1);
      held = (uint)file.Runs.Sum(r => r.Count);
    }
    file.Inode.Size = held * BlockSize;
    var added = Qnx4Tree.BlocksOf(file).Skip((int)covered).ToList();
    foreach (var block in added) this.Write((long)block * BlockSize, new byte[BlockSize]);
    file.Inode.Touch(this._now, content: true);
    this.Save(file);
    return added[0];
  }

  private (Qnx4Node Folder, string Name) OpenParent(string path) {
    var parts = MinixName.Split(path, this._longNames == null ? LinkNameBytes : LongNameBytes);
    if (parts.Count == 0) throw new ArgumentException($"'{path}' names no file.", nameof(path));
    if (Qnx4Tree.IsSystemName(parts[0])) throw new NotSupportedException($"QNX4: the volume was left unchanged: '{parts[0]}' belongs to the file system.");
    var folder = this.Open(RootAt);
    foreach (var part in parts[..^1]) {
      if (this.Names(folder).FirstOrDefault(n => n.Name == part) is { } entry) {
        folder = this.Open(entry.Record.Target);
        if (!folder.IsFolder) throw new NotSupportedException($"QNX4: the volume was left unchanged: '{part}' in '{path}' is not a folder.");
        continue;
      }
      if (folder.Inode.Names == ushort.MaxValue) throw new IOException($"QNX4: a folder holds at most {ushort.MaxValue - 2} others.");
      var made = new Qnx4Node(Qnx4Inode.Create(FolderMode, FileUsed, this._now));
      made.Inode.Names = 2;
      this.Insert(folder, part, made.Inode);
      var first = (long)this.Extend(made, FolderBlocks) * BlockSize;
      this.WriteLink(first, SelfName(made.Inode.Size / BlockSize), made.Inode.At);
      this.WriteLink(first + InodeSize, ".."u8, folder.Inode.At);
      folder = made;
    }
    return (folder, parts[^1]);
  }

  /// <summary>Looks a path up as it is written, and else regardless of case if only one name is meant then.</summary>
  private (long Folder, Entry Entry)? Find(string path) {
    (long Folder, Entry Entry)? found = null;
    foreach (var part in path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries)) {
      var folder = this.Open(found?.Entry.Record.Target ?? RootAt);
      if (part is "." or ".." || !folder.IsFolder) return null;
      var entries = this.Names(folder).Where(e => folder.Inode.At != RootAt || !Qnx4Tree.IsSystemName(e.Name)).ToList();
      var matches = entries.Where(e => e.Name == part).ToList();
      if (matches.Count == 0) matches = [.. entries.Where(e => e.Name.Equals(part, StringComparison.OrdinalIgnoreCase))];
      if (matches.Count != 1) return null;
      found = (folder.Inode.At, matches[0]);
    }
    return found;
  }

  // ── inodes ──────────────────────────────────────────────────────────────

  private Qnx4Node Open(long at) {
    if (at == this._inodeFile.Inode.At) return this._inodeFile;
    var node = new Qnx4Node(new Qnx4Inode(at, this.Read(at, InodeSize)));
    (node.Runs, node.Chain, var problem) = Qnx4Extents.Read(node.Inode, this._end, this.Read);
    return problem == null ? node : throw new InvalidDataException($"QNX4: the inode at {at} is damaged: {problem}.");
  }

  private void Save(Qnx4Node node) => this.Write(node.Inode.At, node.Inode.Bytes);

  /// <summary>Puts new blocks at the end of a file, with the extent blocks it needs. The inode is not written.</summary>
  private void Append(Qnx4Node file, uint count) {
    if (count == 0) return;
    file.Runs = Qnx4Extents.Joined([.. file.Runs, .. this.Take(count)]);
    while (file.Chain.Count < Qnx4Extents.ChainLength(file.Runs.Count)) file.Chain.Add(this.Take(1)[0].Block);
    Qnx4Extents.Write(file.Inode, file.Runs, file.Chain, this.Write);
  }

  // ── blocks ──────────────────────────────────────────────────────────────

  /// <summary>Takes blocks in one piece if there is one, else the largest pieces there are.</summary>
  private List<Qnx4Run> Take(uint count) {
    if (this.FindRun(count) is { } whole) return [this.Mark(whole with { Count = count }, true)];
    if (this._grows) {
      // What is free at the end counts for the new piece.
      var tail = this._end;
      while (tail > 2 && !this._used[(int)tail - 1]) --tail;
      this.Grow(tail + (long)count);
      if (this.FindRun(count) is { } grown) return [this.Mark(grown with { Count = count }, true)];
    }

    var result = new List<Qnx4Run>();
    foreach (var run in this.FreeRuns().OrderByDescending(r => r.Count)) {
      var part = run with { Count = Math.Min(run.Count, count) };
      result.Add(part);
      count -= part.Count;
      if (count == 0) break;
    }
    if (count > 0) throw new IOException("QNX4: the volume has no room for that.");
    foreach (var run in result) this.Mark(run, true);
    return [.. result.OrderBy(r => r.Block)];
  }

  private bool HasRoom(uint count) => this._grows || this.FreeRuns().Any(r => r.Count >= count);

  private Qnx4Run? FindRun(uint count) {
    foreach (var run in this.FreeRuns())
      if (run.Count >= count) return run;
    return null;
  }

  private IEnumerable<Qnx4Run> FreeRuns() {
    while (this._next < this._limit && this._used[(int)this._next]) ++this._next;
    for (var block = this._next; block < this._limit;) {
      var from = block++;
      if (this._used[(int)from]) continue;
      while (block < this._limit && !this._used[(int)block]) ++block;
      yield return new Qnx4Run(from, block - from);
    }
  }

  /// <summary>Gives blocks back, without their content.</summary>
  private void Give(Qnx4Run run) {
    var zeros = new byte[BlockSize];
    for (var block = run.Block; block < run.End; ++block) this.Write((long)block * BlockSize, zeros);
    this.Mark(run, false);
    this._next = Math.Min(this._next, run.Block);
  }

  private Qnx4Run Mark(Qnx4Run run, bool used) {
    for (var block = run.Block; block < run.End; ++block) this._used[(int)block] = used;
    return run;
  }

  /// <summary>Makes the volume longer, as far as its bitmap reaches: QNX wants the root folder right behind the bitmap.</summary>
  private void Grow(long end) {
    end = (end + 7) / 8 * 8;
    if (end > this._bitmap.Runs.Sum(r => (long)r.Count) * BitsPerBlock) throw new IOException("QNX4: the volume has no room for that, and its bitmap none for a longer volume.");
    if (end <= this._end) return;
    this._used.Length = (int)end;
    this._limit = this._end = (uint)end;
    this._bitmap.Inode.Size = this._end / 8;
    this.Save(this._bitmap);
    if (this._image.Length < (long)this._end * BlockSize) this._image.SetLength((long)this._end * BlockSize);
  }

  /// <summary>Makes the volume at least that long, and returns its length in blocks.</summary>
  public uint GrowTo(uint end) {
    this.Grow(end);
    return this._end;
  }

  private void WriteBitmap() {
    var bits = new byte[BlockSize];
    var index = 0u;
    foreach (var block in Qnx4Tree.BlocksOf(this._bitmap)) {
      bits.AsSpan().Clear();
      for (var i = 0; i < BitsPerBlock; ++i, ++index)
        // QNX sets the bits for which there is no block.
        if (index >= this._end || this._used[(int)index]) bits[i >> 3] |= (byte)(1 << (i & 7));
      this.Write((long)block * BlockSize, bits);
    }
  }

  /// <summary>Says which blocks are used after files have moved: those that have an owner, and those marked before.</summary>
  public bool SetUsed(Func<uint, bool> isUsed) {
    for (var block = 0u; block < this._end; ++block) this._used[(int)block] = isUsed(block);
    return true;
  }

  private byte[] Read(long offset, int length) {
    var bytes = new byte[length];
    this._image.Position = offset;
    this._image.ReadExactly(bytes);
    return bytes;
  }

  private void Write(long offset, byte[] bytes) {
    this._image.Position = offset;
    this._image.Write(bytes, 0, bytes.Length);
  }
}
