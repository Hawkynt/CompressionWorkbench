using System.Buffers.Binary;
using System.Text;
using Compression.Core.DiskImage;

namespace FileSystem.Tux3;

/// <summary>
/// Edits a Tux3 volume of revision 2015-06-01 in place, the way the kernel commits a change: as
/// one more delta in the log (<c>docs/TUX3-ON-DISK.md</c>, "Editing in place").
/// </summary>
/// <remarks>
/// <para>Nothing the volume already holds is overwritten except the superblock, which is written
/// last. New file and directory bodies, new inode-tree leaves and a new log block go to blocks the
/// replayed allocation map shows free; the log block records them as the kernel's replay expects
/// (allocations, frees, leaf and index-node redirects, index updates), so the next mount replays
/// the edit like any other delta. Index nodes are never written: the log rebuilds them, as it does
/// for the kernel's own deltas.</para>
/// <para>Refused rather than guessed: volumes with orphans pending, inodes carrying attributes this
/// editor does not decode (extended attributes, immediate data) when they would change, and edits
/// that need an index node to split or the volume to grow.</para>
/// </remarks>
internal sealed class Tux3Editor {

  private const byte LogBalloc = 0x33, LogBfree = 0x34, LogBfreeOnUnify = 0x35, LogBfreeRelog = 0x36, LogLeafRedirect = 0x37,
    LogLeafFree = 0x38, LogBnodeRedirect = 0x39, LogBnodeRoot = 0x3A, LogBnodeSplit = 0x3B, LogBnodeAdd = 0x3C, LogBnodeUpdate = 0x3D,
    LogBnodeMerge = 0x3E, LogBnodeFree = 0x41, LogOrphanAdd = 0x42, LogOrphanDel = 0x43, LogDelta = 0x46;
  private const ulong RootInum = 63, BitmapInum = 1, FirstNormalInum = 64;
  private const int MaxDirectBlocks = 0x7FFF;
  private const int SuperblockOffset = 4096;

  private sealed class Entry {
    public required byte[] Name { get; init; }
    public required ulong Inum { get; init; }
    public required byte Type { get; init; }
    public string Text => Encoding.UTF8.GetString(this.Name);
  }

  private readonly Stream _image;
  private readonly byte[] _super;
  private readonly Tux3FileTree _tree;
  private readonly int _blockSize;
  private readonly ulong _volBlocks;
  private readonly long _now;

  private readonly Dictionary<ulong, List<(int Kind, byte[] Body)>> _attrs = [];
  private readonly HashSet<ulong> _changed = [];
  private readonly HashSet<ulong> _deleted = [];
  private readonly HashSet<ulong> _created = [];
  private readonly Dictionary<ulong, List<Entry>> _dirs = [];
  private readonly HashSet<ulong> _dirtyDirs = [];
  private readonly Dictionary<ulong, byte[]> _content = [];
  private readonly List<ulong> _releasedRoots = [];
  private ulong _nextInum;

  /// <summary>Opens <paramref name="image" /> for editing; <paramref name="nowNanoseconds" /> is the time edits are stamped with.</summary>
  internal Tux3Editor(Stream image, long? nowNanoseconds = null, bool readOnly = false) {
    ArgumentNullException.ThrowIfNull(image);
    if (!image.CanRead || !image.CanSeek || !readOnly && !image.CanWrite)
      throw new ArgumentException("Tux3: editing needs a readable, writable, seekable stream.", nameof(image));
    this._image = image;
    this._now = nowNanoseconds ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1_000_000;
    this._super = new byte[0x80];
    image.Position = SuperblockOffset;
    image.ReadExactly(this._super);
    if (!this._super.AsSpan(0, 8).SequenceEqual(Tux3Reader.Magic2015))
      throw new NotSupportedException("Tux3: only volumes of revision 2015-06-01 are edited.");
    var bits = BinaryPrimitives.ReadUInt16BigEndian(this._super.AsSpan(0x18));
    if (bits is < 9 or > 16) throw new InvalidDataException($"Tux3: block size 2^{bits} is not supported.");
    this._blockSize = 1 << bits;
    this._volBlocks = BinaryPrimitives.ReadUInt64BigEndian(this._super.AsSpan(0x20));
    if (BinaryPrimitives.ReadUInt64BigEndian(this._super.AsSpan(0x30)) != 0)
      throw new NotSupportedException("Tux3: the volume has orphan inodes pending; mount it once so the kernel releases them.");
    this._tree = new Tux3FileTree(new ImageAccessor(image, leaveOpen: true), bits, this._volBlocks,
      BinaryPrimitives.ReadUInt64BigEndian(this._super.AsSpan(0x28)), BinaryPrimitives.ReadUInt64BigEndian(this._super.AsSpan(0x58)),
      BinaryPrimitives.ReadUInt32BigEndian(this._super.AsSpan(0x60)));
    var orphans = 0;
    foreach (var (code, _) in this._tree.LiveRecords)
      orphans += code == LogOrphanAdd ? 1 : code == LogOrphanDel ? -1 : 0;
    if (orphans != 0) throw new NotSupportedException("Tux3: the log holds orphan inodes; mount the volume once so the kernel releases them.");
    this._nextInum = Math.Max(FirstNormalInum, this._tree.RawInodes.Keys.Where(static i => i >= FirstNormalInum).DefaultIfEmpty(FirstNormalInum - 1).Max() + 1);
  }

  // ── attributes ──────────────────────────────────────────────────────

  private static int AttributeLength(int kind, ReadOnlySpan<byte> rest) => kind switch {
    0 => 10, 1 => 16, 2 => 4, 3 => 8, 4 => 8, 9 => 8,
    11 or 12 => rest.Length >= 2 ? 2 + BinaryPrimitives.ReadUInt16BigEndian(rest) : -1,
    _ => -1,
  };

  private List<(int Kind, byte[] Body)> Attrs(ulong inum) {
    if (this._attrs.TryGetValue(inum, out var list)) return list;
    if (!this._tree.RawInodes.TryGetValue(inum, out var raw)) throw new FileNotFoundException($"Tux3: inode {inum} does not exist.");
    list = [];
    for (var at = 0; at < raw.Length;) {
      var head = BinaryPrimitives.ReadUInt16BigEndian(raw.AsSpan(at));
      var kind = head >> 12;
      var length = AttributeLength(kind, raw.AsSpan(at + 2));
      if ((head & 0xFFF) != 0 || length < 0 || at + 2 + length > raw.Length)
        throw new NotSupportedException($"Tux3: inode {inum} carries attribute kind {kind} (version {head & 0xFFF}), which this editor does not change.");
      list.Add((kind, raw.AsSpan(at + 2, length).ToArray()));
      at += 2 + length;
    }
    return this._attrs[inum] = list;
  }

  private static byte[]? Get(List<(int Kind, byte[] Body)> attrs, int kind) => attrs.FirstOrDefault(a => a.Kind == kind).Body;

  private static void Set(List<(int Kind, byte[] Body)> attrs, int kind, byte[]? body) {
    var at = attrs.FindIndex(a => a.Kind == kind);
    if (body is null) {
      if (at >= 0) attrs.RemoveAt(at);
      return;
    }
    if (at >= 0) { attrs[at] = (kind, body); return; }
    var insert = attrs.FindIndex(a => a.Kind > kind);
    attrs.Insert(insert < 0 ? attrs.Count : insert, (kind, body));
  }

  private static byte[] U64(ulong value) {
    var bytes = new byte[8];
    BinaryPrimitives.WriteUInt64BigEndian(bytes, value);
    return bytes;
  }

  private static byte[] Encode(List<(int Kind, byte[] Body)> attrs) {
    var bytes = new List<byte>();
    foreach (var (kind, body) in attrs) {
      if (kind is 11 or 12) throw new NotSupportedException("Tux3: an inode with extended attributes or immediate data is not changed by this editor.");
      bytes.Add((byte)(kind << 4));
      bytes.Add(0);
      bytes.AddRange(body);
    }
    return [.. bytes];
  }

  private int ModeOf(ulong inum) => BinaryPrimitives.ReadUInt16BigEndian(Get(this.Attrs(inum), 0) ?? throw new InvalidDataException($"Tux3: inode {inum} has no mode."));
  private bool IsDirectory(ulong inum) => (this.ModeOf(inum) & 0xF000) == 0x4000;

  private ulong RootOf(ulong inum) => Get(this.Attrs(inum), 4) is { } root ? BinaryPrimitives.ReadUInt64BigEndian(root) : 0;

  private long SizeOf(ulong inum) => BinaryPrimitives.ReadInt64BigEndian(Get(this.Attrs(inum), 1)!.AsSpan(8));

  private uint LinksOf(ulong inum) => Get(this.Attrs(inum), 2) is { } links
    ? BinaryPrimitives.ReadUInt32BigEndian(links) : this.IsDirectory(inum) ? 2u : 1u;

  private void SetLinks(ulong inum, uint links) {
    var body = new byte[4];
    BinaryPrimitives.WriteUInt32BigEndian(body, links);
    Set(this.Attrs(inum), 2, links == (this.IsDirectory(inum) ? 2u : 1u) ? null : body);
    this._changed.Add(inum);
  }

  /// <summary>ctime and size, and an mtime kept only when it differs from the ctime.</summary>
  private void Stamp(ulong inum, long size, long? mtime) {
    var attrs = this.Attrs(inum);
    var ctimeSize = new byte[16];
    BinaryPrimitives.WriteInt64BigEndian(ctimeSize, this._now);
    BinaryPrimitives.WriteInt64BigEndian(ctimeSize.AsSpan(8), size);
    Set(attrs, 1, ctimeSize);
    var m = mtime ?? this._now;
    Set(attrs, 3, m == this._now ? null : U64((ulong)m));
    this._changed.Add(inum);
  }

  private void Touch(ulong dir) {
    this.Stamp(dir, this.SizeOf(dir), null);
    this._dirtyDirs.Add(dir);
  }

  private static byte[] ModeOwner(int mode, uint uid, uint gid) {
    var body = new byte[10];
    BinaryPrimitives.WriteUInt16BigEndian(body, (ushort)mode);
    BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(2), uid);
    BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(6), gid);
    return body;
  }

  private void ApplyMetadata(ulong inum, Tux3Writer.Metadata? metadata) {
    if (metadata is null) return;
    var mode = this.ModeOf(inum);
    if (metadata.Permissions is { } permissions) mode = mode & 0xF000 | permissions & 0xFFF;
    Set(this.Attrs(inum), 0, ModeOwner(mode, metadata.Uid, metadata.Gid));
    if (metadata.ModifiedNanoseconds is { } mtime) Set(this.Attrs(inum), 3, mtime == this._now ? null : U64((ulong)mtime));
    this._changed.Add(inum);
  }

  // ── namespace ───────────────────────────────────────────────────────

  private List<Entry> Directory(ulong inum) {
    if (this._dirs.TryGetValue(inum, out var entries)) return entries;
    if (!this.IsDirectory(inum)) throw new InvalidDataException($"Tux3: inode {inum} is not a directory.");
    entries = [];
    var data = this._tree.Data(this.RootOf(inum), this.SizeOf(inum));
    for (var block = 0; block < data.Length; block += this._blockSize)
      for (var at = block; at < block + this._blockSize;) {
        int recLen = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(at + 8));
        int nameLen = data[at + 10];
        if (recLen < 12 || at + recLen > block + this._blockSize || 12 + nameLen > recLen) throw new InvalidDataException("Tux3: a directory entry has an invalid length.");
        if (nameLen > 0)
          entries.Add(new Entry { Name = data.AsSpan(at + 12, nameLen).ToArray(), Inum = BinaryPrimitives.ReadUInt64BigEndian(data.AsSpan(at)), Type = data[at + 11] });
        at += recLen;
      }
    return this._dirs[inum] = entries;
  }

  private static string[] Split(string path) {
    var parts = (path ?? throw new ArgumentNullException(nameof(path))).Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
    foreach (var part in parts) {
      if (part is "." or "..") throw new NotSupportedException($"Tux3: '{path}' holds a '.' or '..' component.");
      if (Encoding.UTF8.GetByteCount(part) > 255) throw new NotSupportedException($"Tux3: '{part}' is longer than 255 bytes.");
    }
    return parts;
  }

  private Entry? Find(ulong dir, string name) => this.Directory(dir).FirstOrDefault(e => e.Text == name);

  private ulong Walk(ReadOnlySpan<string> parts, bool create) {
    var current = RootInum;
    foreach (var part in parts) {
      var entry = this.Find(current, part);
      if (entry is null) {
        if (!create) throw new FileNotFoundException($"Tux3: '{part}' was not found.", part);
        current = this.NewDirectory(current, part, null);
        continue;
      }
      if (!this.IsDirectory(entry.Inum)) throw new InvalidDataException($"Tux3: '{part}' is not a directory.");
      current = entry.Inum;
    }
    return current;
  }

  private ulong NewInode(int mode, Tux3Writer.Metadata? metadata, ulong? generic) {
    var inum = this._nextInum++;
    var attrs = new List<(int, byte[])> { (0, ModeOwner(mode, metadata?.Uid ?? 0, metadata?.Gid ?? 0)) };
    if (generic is { } g) attrs.Add((9, U64(g)));
    this._attrs[inum] = attrs;
    this._created.Add(inum);
    this.Stamp(inum, 0, metadata?.ModifiedNanoseconds);
    if (metadata?.Permissions is { } permissions) Set(attrs, 0, ModeOwner(mode & 0xF000 | permissions & 0xFFF, metadata.Uid, metadata.Gid));
    return inum;
  }

  private void Link(ulong dir, string name, ulong inum, int mode) {
    this.Directory(dir).Add(new Entry { Name = Encoding.UTF8.GetBytes(name), Inum = inum, Type = Tux3Writer.TypeOf(mode) });
    this.Touch(dir);
  }

  private ulong NewDirectory(ulong parent, string name, Tux3Writer.Metadata? metadata) {
    var inum = this.NewInode(0x41ED, metadata, parent);
    this._dirs[inum] = [];
    this.Link(parent, name, inum, 0x4000);
    this.SetLinks(parent, this.LinksOf(parent) + 1);
    return inum;
  }

  private (ulong Dir, string Name) ParentOf(string path, bool create) {
    var parts = Split(path);
    if (parts.Length == 0) throw new ArgumentException("Tux3: the root cannot be named here.", nameof(path));
    return (this.Walk(parts[..^1], create), parts[^1]);
  }

  /// <summary>Adds a directory (and its missing parents); an existing one only takes the metadata.</summary>
  internal void AddDirectory(string path, Tux3Writer.Metadata? metadata = null) {
    var (dir, name) = this.ParentOf(path, create: true);
    if (this.Find(dir, name) is { } existing) {
      if (!this.IsDirectory(existing.Inum)) throw new InvalidDataException($"Tux3: '{path}' exists and is not a directory.");
      this.ApplyMetadata(existing.Inum, metadata);
      return;
    }
    this.NewDirectory(dir, name, metadata);
  }

  /// <summary>Adds a file, or replaces the bytes of the one already there (every name of it sees the new bytes).</summary>
  internal void AddFile(string path, byte[] data, Tux3Writer.Metadata? metadata = null) => this.Put(path, data, 0x81A4, metadata);

  /// <summary>Adds a symbolic link.</summary>
  internal void AddSymlink(string path, string target, Tux3Writer.Metadata? metadata = null) {
    var bytes = Encoding.UTF8.GetBytes(target);
    if (bytes.Length is 0 or >= 4096) throw new NotSupportedException("Tux3: a symlink target must be 1 to 4095 bytes.");
    this.Put(path, bytes, 0xA1FF, metadata);
  }

  private void Put(string path, byte[] data, int mode, Tux3Writer.Metadata? metadata) {
    ArgumentNullException.ThrowIfNull(data);
    var (dir, name) = this.ParentOf(path, create: true);
    ulong inum;
    if (this.Find(dir, name) is { } existing) {
      if (this.IsDirectory(existing.Inum)) throw new InvalidDataException($"Tux3: '{path}' is a directory.");
      if ((this.ModeOf(existing.Inum) & 0xF000) != (mode & 0xF000)) throw new InvalidDataException($"Tux3: '{path}' exists as another kind of object.");
      inum = existing.Inum;
      this.Release(inum);
      this.Stamp(inum, data.LongLength, metadata?.ModifiedNanoseconds);
      this.ApplyMetadata(inum, metadata);
      this.Touch(dir);
    } else {
      inum = this.NewInode(mode, metadata, null);
      this.Link(dir, name, inum, mode);
      this.Stamp(inum, data.LongLength, metadata?.ModifiedNanoseconds);
    }
    this._content[inum] = data;
  }

  /// <summary>Removes a name; a directory goes with everything below it, an object with its last name.</summary>
  /// <returns>False when nothing has that name.</returns>
  internal bool Remove(string path) {
    ulong dir;
    string name;
    try {
      (dir, name) = this.ParentOf(path, create: false);
    } catch (FileNotFoundException) {
      return false;
    }
    if (this.Find(dir, name) is not { } entry) return false;
    if (this.IsDirectory(entry.Inum)) {
      foreach (var child in this.Directory(entry.Inum).ToList()) this.Remove(path.TrimEnd('/') + "/" + child.Text);
      this.Directory(dir).Remove(entry);
      this.Touch(dir);
      this.SetLinks(dir, this.LinksOf(dir) - 1);
      this.Delete(entry.Inum);
      return true;
    }
    this.Directory(dir).Remove(entry);
    this.Touch(dir);
    var links = this.LinksOf(entry.Inum);
    if (links <= 1) this.Delete(entry.Inum);
    else {
      this.SetLinks(entry.Inum, links - 1);
      this.Stamp(entry.Inum, this.SizeOf(entry.Inum), this.MtimeOf(entry.Inum));
    }
    return true;
  }

  private long MtimeOf(ulong inum) {
    var attrs = this.Attrs(inum);
    return Get(attrs, 3) is { } m ? BinaryPrimitives.ReadInt64BigEndian(m) : BinaryPrimitives.ReadInt64BigEndian(Get(attrs, 1)!);
  }

  /// <summary>Moves a name (and, for a directory, everything below it) to another path.</summary>
  internal void Rename(string from, string to) {
    var (fromDir, fromName) = this.ParentOf(from, create: false);
    var entry = this.Find(fromDir, fromName) ?? throw new FileNotFoundException($"Tux3: '{from}' was not found.", from);
    var (toDir, toName) = this.ParentOf(to, create: true);
    if (this.Find(toDir, toName) is not null) throw new IOException($"Tux3: '{to}' already exists.");
    var isDirectory = this.IsDirectory(entry.Inum);
    if (isDirectory)
      for (var walk = toDir; ; walk = BinaryPrimitives.ReadUInt64BigEndian(Get(this.Attrs(walk), 9)!)) {
        if (walk == entry.Inum) throw new IOException($"Tux3: '{from}' cannot move into itself.");
        if (walk == RootInum) break;
      }
    this.Directory(fromDir).Remove(entry);
    this.Touch(fromDir);
    this.Directory(toDir).Add(new Entry { Name = Encoding.UTF8.GetBytes(toName), Inum = entry.Inum, Type = entry.Type });
    this.Touch(toDir);
    if (isDirectory && fromDir != toDir) {
      this.SetLinks(fromDir, this.LinksOf(fromDir) - 1);
      this.SetLinks(toDir, this.LinksOf(toDir) + 1);
      Set(this.Attrs(entry.Inum), 9, U64(toDir));
      this._changed.Add(entry.Inum);
    }
    this.Stamp(entry.Inum, this.SizeOf(entry.Inum), this.MtimeOf(entry.Inum));
  }

  private void Release(ulong inum) {
    var root = this.RootOf(inum);
    if (root != 0 && !this._created.Contains(inum)) this._releasedRoots.Add(root);
    Set(this.Attrs(inum), 4, null);
    this._content.Remove(inum);
  }

  private void Delete(ulong inum) {
    this.Release(inum);
    this._dirs.Remove(inum);
    this._dirtyDirs.Remove(inum);
    this._changed.Remove(inum);
    if (!this._created.Remove(inum)) this._deleted.Add(inum);
    this._attrs.Remove(inum);
  }

  // ── commit ──────────────────────────────────────────────────────────

  private static ulong U48(ReadOnlySpan<byte> p) => (ulong)BinaryPrimitives.ReadUInt16BigEndian(p) << 32 | BinaryPrimitives.ReadUInt32BigEndian(p[2..]);

  /// <summary>The allocation the kernel's replay arrives at: the bitmap file, the live records, then the log blocks themselves.</summary>
  private byte[] AllocationMap() {
    var map = new byte[(this._volBlocks + 7) / 8];
    if (this._tree.RawInodes.ContainsKey(BitmapInum)) {
      var bitmap = this._tree.Data(this.RootOf(BitmapInum), Math.Min(this.SizeOf(BitmapInum), map.Length));
      bitmap.AsSpan(0, Math.Min(bitmap.Length, map.Length)).CopyTo(map);
    }
    void Mark(ulong block, ulong count, bool used) {
      for (var b = block; b < block + count; ++b) {
        if (b >= this._volBlocks) throw new InvalidDataException("Tux3: the log names a block outside the volume.");
        if (used) map[b >> 3] |= (byte)(1 << (int)(b & 7));
        else map[b >> 3] &= (byte)~(1 << (int)(b & 7));
      }
    }
    foreach (var (code, a) in this._tree.LiveRecords)
      switch (code) {
        case LogBalloc: Mark(U48(a.AsSpan(4)), BinaryPrimitives.ReadUInt32BigEndian(a), true); break;
        case LogBfree or LogBfreeRelog: Mark(U48(a.AsSpan(4)), BinaryPrimitives.ReadUInt32BigEndian(a), false); break;
        case LogBfreeOnUnify: break;
        case LogLeafRedirect: Mark(U48(a.AsSpan(6)), 1, true); Mark(U48(a), 1, false); break;
        case LogBnodeRedirect: Mark(U48(a.AsSpan(6)), 1, true); break;
        case LogLeafFree or LogBnodeFree: Mark(U48(a), 1, false); break;
        case LogBnodeRoot: Mark(U48(a.AsSpan(1)), 1, true); break;
        case LogBnodeSplit: Mark(U48(a.AsSpan(8)), 1, true); break;
        case LogBnodeMerge: Mark(U48(a), 1, false); break;
      }
    foreach (var log in this._tree.LogBlocks) Mark(log, 1, true);
    return map;
  }

  /// <summary>
  /// The volume's blocks as runs of used and free, by the allocation the next mount's replay
  /// arrives at; null when the volume is not one this editor opens (another revision, orphans
  /// pending, anything that does not parse).
  /// </summary>
  internal static List<(ulong Start, ulong Count, bool Used)>? AllocationRuns(Stream image) {
    try {
      var editor = new Tux3Editor(image, readOnly: true);
      var map = editor.AllocationMap();
      var runs = new List<(ulong Start, ulong Count, bool Used)>();
      for (ulong block = 0; block < editor._volBlocks; ++block) {
        var used = (map[block >> 3] & (1 << (int)(block & 7))) != 0;
        if (runs.Count > 0 && runs[^1].Used == used) runs[^1] = (runs[^1].Start, runs[^1].Count + 1, used);
        else runs.Add((block, 1, used));
      }
      return runs;
    } catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or IOException or ArgumentException or FileNotFoundException) {
      return null;
    }
  }

  /// <summary>Hands out blocks the map shows free, first fit from the volume's allocation hint.</summary>
  private sealed class Allocator(byte[] map, ulong volBlocks, ulong hint) {
    private ulong _cursor = hint < volBlocks ? hint : 0;
    public ulong Last { get; private set; }

    private bool Free(ulong block) => (map[block >> 3] & (1 << (int)(block & 7))) == 0;
    private void Take(ulong block) => map[block >> 3] |= (byte)(1 << (int)(block & 7));

    public List<(ulong Start, ulong Count)> Runs(ulong count) {
      // One run where possible, else the free blocks in order.
      for (ulong pass = 0, start = this._cursor; pass < volBlocks; ) {
        var block = (start + pass) % volBlocks;
        if (!this.Free(block) || block + count > volBlocks) { ++pass; continue; }
        ulong length = 1;
        while (length < count && this.Free(block + length)) ++length;
        if (length == count) {
          for (ulong i = 0; i < count; ++i) this.Take(block + i);
          this._cursor = this.Last = block + count - 1;
          return [(block, count)];
        }
        pass += length;
      }
      var runs = new List<(ulong, ulong)>();
      ulong got = 0;
      for (ulong pass = 0; pass < volBlocks && got < count; ++pass) {
        var block = (this._cursor + pass) % volBlocks;
        if (!this.Free(block)) continue;
        this.Take(block);
        this.Last = block;
        if (runs.Count > 0 && runs[^1].Item1 + runs[^1].Item2 == block) runs[^1] = (runs[^1].Item1, runs[^1].Item2 + 1);
        else runs.Add((block, 1));
        ++got;
      }
      if (got < count) throw new NotSupportedException("Tux3: the volume has no room for the edit.");
      this._cursor = this.Last;
      return runs;
    }

    public ulong One() => this.Runs(1)[0].Start;
  }

  /// <summary>Writes the edit as one delta: new blocks first, then the log, the superblock last.</summary>
  internal void Commit() {
    if (this._changed.Count + this._deleted.Count + this._created.Count + this._dirtyDirs.Count + this._content.Count == 0) return;
    var records = new List<byte[]> { new[] { LogDelta } };
    var writes = new Dictionary<ulong, byte[]>();
    var allocator = new Allocator(this.AllocationMap(), this._volBlocks, BinaryPrimitives.ReadUInt64BigEndian(this._super.AsSpan(0x40)));

    // The bodies the edit leaves behind.
    foreach (var root in this._releasedRoots) this.FreeTree(root, records);

    // Directory bodies, then file and symlink bodies, each in new blocks.
    foreach (var dir in this._dirtyDirs) {
      var entries = this.Directory(dir);
      var root = this.RootOf(dir);
      if (root != 0 && !this._created.Contains(dir)) this.FreeTree(root, records);
      this._content[dir] = Tux3Writer.EncodeDirectory([.. entries.Select(static e => (e.Name, e.Inum, e.Type))], this._blockSize);
      Set(this.Attrs(dir), 4, null);
      var size = new byte[16];
      BinaryPrimitives.WriteInt64BigEndian(size, BinaryPrimitives.ReadInt64BigEndian(Get(this.Attrs(dir), 1)!));
      BinaryPrimitives.WriteInt64BigEndian(size.AsSpan(8), this._content[dir].LongLength);
      Set(this.Attrs(dir), 1, size);
      this._changed.Add(dir);
    }
    foreach (var (inum, data) in this._content) {
      if (data.Length == 0) continue;
      var count = (ulong)((data.LongLength + this._blockSize - 1) / this._blockSize);
      var runs = allocator.Runs(count);
      ulong logical = 0;
      var extents = new List<(ulong Logical, ulong Physical)>();
      foreach (var (start, length) in runs) {
        records.Add(Tux3Writer.CountRecord(LogBalloc, start, length));
        for (ulong i = 0; i < length; ++i) {
          var block = new byte[this._blockSize];
          var at = (long)(logical + i) * this._blockSize;
          data.AsSpan((int)at, (int)Math.Min(this._blockSize, data.LongLength - at)).CopyTo(block);
          writes[start + i] = block;
        }
        extents.Add((logical, start));
        logical += length;
      }
      ulong root;
      if (runs.Count == 1 && count <= MaxDirectBlocks) root = 1UL << 63 | count << 48 | runs[0].Start;
      else {
        if (extents.Count + 1 > (this._blockSize - 8) / 16) throw new NotSupportedException("Tux3: the free space is too fragmented for one data leaf.");
        var leaf = new byte[this._blockSize];
        BinaryPrimitives.WriteUInt16BigEndian(leaf, 0xDA7A);
        BinaryPrimitives.WriteUInt16BigEndian(leaf.AsSpan(2), (ushort)(extents.Count + 1));
        for (var i = 0; i < extents.Count; ++i) {
          BinaryPrimitives.WriteUInt64BigEndian(leaf.AsSpan(8 + 16 * i), extents[i].Logical);
          BinaryPrimitives.WriteUInt64BigEndian(leaf.AsSpan(16 + 16 * i), extents[i].Physical);
        }
        BinaryPrimitives.WriteUInt64BigEndian(leaf.AsSpan(8 + 16 * extents.Count), count);
        var leafBlock = allocator.One();
        records.Add(Tux3Writer.CountRecord(LogBalloc, leafBlock, 1));
        writes[leafBlock] = leaf;
        root = 1UL << 48 | leafBlock;
      }
      Set(this.Attrs(inum), 4, U64(root));
      this._changed.Add(inum);
    }

    var iroot = this.CommitInodeTree(allocator, records, writes);

    // The log: as many blocks as the records take, chained after the existing ones.
    var logBlocks = new List<ulong>();
    var previous = BinaryPrimitives.ReadUInt64BigEndian(this._super.AsSpan(0x58));
    var log = Tux3Writer.NewLog(previous, this._blockSize);
    var used = 0;
    void Close() {
      BinaryPrimitives.WriteUInt16BigEndian(log.AsSpan(2), (ushort)used);
      var block = allocator.One();
      BinaryPrimitives.WriteUInt64BigEndian(log.AsSpan(8), previous);
      writes[block] = log;
      logBlocks.Add(block);
      previous = block;
    }
    foreach (var record in records) {
      if (16 + used + record.Length > this._blockSize) {
        Close();
        log = Tux3Writer.NewLog(previous, this._blockSize);
        used = 0;
      }
      record.CopyTo(log.AsSpan(16 + used));
      used += record.Length;
    }
    Close();

    var super = this._super.ToArray();
    BinaryPrimitives.WriteUInt64BigEndian(super.AsSpan(0x28), iroot);
    var usedInodes = BinaryPrimitives.ReadUInt64BigEndian(super.AsSpan(0x38));
    BinaryPrimitives.WriteUInt64BigEndian(super.AsSpan(0x38), usedInodes + (ulong)this._created.Count - (ulong)this._deleted.Count(static i => i >= FirstNormalInum));
    BinaryPrimitives.WriteUInt64BigEndian(super.AsSpan(0x40), (allocator.Last + 1) % this._volBlocks);
    BinaryPrimitives.WriteUInt64BigEndian(super.AsSpan(0x58), previous);
    BinaryPrimitives.WriteUInt32BigEndian(super.AsSpan(0x60), BinaryPrimitives.ReadUInt32BigEndian(super.AsSpan(0x60)) + (uint)logBlocks.Count);

    foreach (var (block, bytes) in writes.OrderBy(static w => w.Key)) {
      this._image.Position = checked((long)block * this._blockSize);
      this._image.Write(bytes);
    }
    this._image.Flush();
    this._image.Position = SuperblockOffset;
    this._image.Write(super);
    this._image.Flush();
  }

  /// <summary>Logs the release of a data tree: its runs, its leaves and its index nodes.</summary>
  private void FreeTree(ulong root, List<byte[]> records) {
    if ((root >> 63) != 0) {
      records.Add(Tux3Writer.CountRecord(LogBfree, root & 0xFFFF_FFFF_FFFF, (root >> 48) & 0x7FFF));
      return;
    }
    foreach (var (_, physical, count) in this._tree.Extents(root))
      if (physical != 0) records.Add(Tux3Writer.CountRecord(LogBfree, physical, count));
    var nodes = new HashSet<ulong>();
    foreach (var (leaf, path) in this._tree.LeafPaths(root)) {
      records.Add(BlockRecord(LogLeafFree, leaf));
      foreach (var (node, _) in path) nodes.Add(node);
    }
    foreach (var node in nodes) records.Add(BlockRecord(LogBnodeFree, node));
  }

  private static byte[] BlockRecord(byte code, ulong block) {
    var record = new byte[7];
    record[0] = code;
    Tux3Writer.Put48(record.AsSpan(1), block);
    return record;
  }

  private static byte[] PairRecord(byte code, ulong first, ulong second) {
    var record = new byte[13];
    record[0] = code;
    Tux3Writer.Put48(record.AsSpan(1), first);
    Tux3Writer.Put48(record.AsSpan(7), second);
    return record;
  }

  private static byte[] TripleRecord(byte code, ulong first, ulong second, ulong third) {
    var record = new byte[19];
    record[0] = code;
    Tux3Writer.Put48(record.AsSpan(1), first);
    Tux3Writer.Put48(record.AsSpan(7), second);
    Tux3Writer.Put48(record.AsSpan(13), third);
    return record;
  }

  /// <summary>
  /// Writes every inode leaf the edit changes to a new block and logs the redirects: the index
  /// nodes above them (root first), each leaf, and the leaves a full leaf splits into.
  /// </summary>
  private ulong CommitInodeTree(Allocator allocator, List<byte[]> records, Dictionary<ulong, byte[]> writes) {
    var iroot = BinaryPrimitives.ReadUInt64BigEndian(this._super.AsSpan(0x28));
    var depth = (int)((iroot >> 48) & 0x7FFF);
    var leaves = this._tree.InodeLeaves;
    if (leaves.Count == 0) throw new InvalidDataException("Tux3: the inode tree has no leaves.");
    var touched = new HashSet<ulong>(this._changed.Concat(this._deleted).Concat(this._created));
    var final = new SortedDictionary<ulong, byte[]>();
    foreach (var (inum, raw) in this._tree.RawInodes)
      if (!this._deleted.Contains(inum)) final[inum] = raw;
    foreach (var inum in this._changed.Concat(this._created)) final[inum] = Encode(this.Attrs(inum));

    var changedLeaves = new List<(int Index, List<(ulong Base, byte[] Leaf)> Parts)>();
    for (var i = 0; i < leaves.Count; ++i) {
      var low = leaves[i].Base;
      var high = i + 1 < leaves.Count ? leaves[i + 1].Base : ulong.MaxValue;
      if (!touched.Any(inum => inum >= low && inum < high)) continue;
      var inodes = final.Where(p => p.Key >= low && p.Key < high).Select(static p => (p.Key, p.Value)).ToList();
      var parts = new List<(ulong, byte[])>();
      var first = 0;
      var partBase = low;
      while (true) {
        var take = inodes.Count - first;
        byte[]? leaf;
        while ((leaf = Tux3Writer.EncodeInodeLeaf(partBase, inodes.GetRange(first, take), this._blockSize)) is null) --take;
        if (take == 0 && first < inodes.Count) throw new InvalidDataException("Tux3: an inode's attributes do not fit a leaf.");
        parts.Add((partBase, leaf));
        first += take;
        if (first >= inodes.Count) break;
        partBase = inodes[first].Key;
      }
      changedLeaves.Add((i, parts));
    }
    if (changedLeaves.Count == 0) return iroot;

    if (depth == 1) {
      var (_, parts) = changedLeaves[0];
      var newLeaf = allocator.One();
      records.Add(PairRecord(LogLeafRedirect, leaves[0].Block, newLeaf));
      writes[newLeaf] = parts[0].Leaf;
      if (parts.Count == 1) return 1UL << 48 | newLeaf;
      var extra = new List<ulong>();
      foreach (var (_, leaf) in parts.Skip(1)) {
        var block = allocator.One();
        records.Add(Tux3Writer.CountRecord(LogBalloc, block, 1));
        writes[block] = leaf;
        extra.Add(block);
      }
      if (parts.Count > this._tree.MaxCount) throw new NotSupportedException("Tux3: the inode tree would need more than one index level.");
      var rootBlock = allocator.One();
      var record = new byte[26];
      record[0] = LogBnodeRoot;
      record[1] = 2;
      Tux3Writer.Put48(record.AsSpan(2), rootBlock);
      Tux3Writer.Put48(record.AsSpan(8), newLeaf);
      Tux3Writer.Put48(record.AsSpan(14), extra[0]);
      Tux3Writer.Put48(record.AsSpan(20), parts[1].Base);
      records.Add(record);
      for (var i = 1; i < extra.Count; ++i) records.Add(TripleRecord(LogBnodeAdd, rootBlock, extra[i], parts[i + 1].Base));
      return 2UL << 48 | rootBlock;
    }

    // Index nodes above the changed leaves, root first, each redirected once.
    var redirected = new Dictionary<ulong, ulong>();
    var added = new Dictionary<ulong, int>();
    foreach (var (index, _) in changedLeaves) {
      var path = leaves[index].Path;
      for (var level = 0; level < path.Count; ++level) {
        var node = path[level].Node;
        if (redirected.ContainsKey(node)) continue;
        var block = allocator.One();
        records.Add(PairRecord(LogBnodeRedirect, node, block));
        redirected[node] = block;
        if (level == 0) iroot = (ulong)depth << 48 | block;
        else {
          var (parent, entry) = path[level - 1];
          records.Add(TripleRecord(LogBnodeUpdate, redirected[parent], block, Tux3FileTree.Key(this._tree.Bnode(parent), entry)));
        }
      }
    }
    foreach (var (index, parts) in changedLeaves) {
      var (parent, entry) = leaves[index].Path[^1];
      var newLeaf = allocator.One();
      records.Add(PairRecord(LogLeafRedirect, leaves[index].Block, newLeaf));
      writes[newLeaf] = parts[0].Leaf;
      records.Add(TripleRecord(LogBnodeUpdate, redirected[parent], newLeaf, Tux3FileTree.Key(this._tree.Bnode(parent), entry)));
      foreach (var (partBase, leaf) in parts.Skip(1)) {
        var count = Tux3FileTree.Count(this._tree.Bnode(parent)) + added.GetValueOrDefault(parent);
        if (count >= this._tree.MaxCount) throw new NotSupportedException("Tux3: an index node is full; splitting it is not implemented.");
        added[parent] = added.GetValueOrDefault(parent) + 1;
        var block = allocator.One();
        records.Add(Tux3Writer.CountRecord(LogBalloc, block, 1));
        writes[block] = leaf;
        records.Add(TripleRecord(LogBnodeAdd, redirected[parent], block, partBase));
      }
    }
    return iroot;
  }
}
