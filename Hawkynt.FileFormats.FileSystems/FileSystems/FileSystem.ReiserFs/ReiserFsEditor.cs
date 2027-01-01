using System.Buffers.Binary;
using System.Text;

namespace FileSystem.ReiserFs;

/// <summary>
/// Adds and removes files where the volume lies, in either format and with any hash and block size.
/// Only the leaves that change are written, and the inner nodes above them; links, devices, owners,
/// times and attributes of everything else stay. Nothing is written before <see cref="Commit"/>.
/// </summary>
internal sealed class ReiserFsEditor {
  private sealed class Leaf(long block) {
    public long Block { get; set; } = block;
    public List<Item> Items { get; } = [];
    public bool Changed { get; set; }
    public int Used => this.Items.Sum(i => i.Body.Length + ReiserFsFormat.ItemHeadSize);
  }

  private sealed record Item(ReiserKey Key, int Version, int Count, byte[] Body);

  /// <summary>A name in a folder: <see cref="Offset"/> is its hash and the number among names with the same one, <see cref="Space"/> its length with padding.</summary>
  private sealed record Name(uint Offset, uint DirId, uint ObjectId, ushort State, byte[] Bytes, int Space);

  private readonly Stream _image;
  private readonly int _blockSize;
  private readonly bool _isOldFormat;
  private readonly uint _hash;
  private readonly List<Leaf> _leaves = [];
  private readonly List<long> _innerBlocks = [];
  private readonly Dictionary<long, byte[]> _maps = [];
  private readonly HashSet<long> _freed = [];
  private readonly List<(long Block, byte[] Content, int At)> _content = [];
  private readonly Dictionary<long, byte[]> _blocks = [];
  private readonly byte[] _super;
  private readonly uint _now = (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
  private readonly long _tailLength;
  private long _blockCount;
  private long _freeBlocks;
  private long _nextFree;
  private bool _changed;

  private int Payload => this._blockSize - ReiserFsFormat.NodeHeadSize;
  private int BlocksPerMap => this._blockSize * 8;
  private int Version => this._isOldFormat ? 0 : 1;
  private int StatSize => this._isOldFormat ? ReiserStat.SizeV1 : ReiserStat.SizeV2;
  /// <summary>Longer files get blocks of their own; what fits lies in the tree.</summary>
  private int LongestDirect => Math.Min(1024, this.Payload / 3);

  private ReiserFsEditor(Stream image, ReiserFsVolume volume) {
    this._image = image;
    this._blockSize = volume.BlockSize;
    this._isOldFormat = volume.IsOldFormat;
    this._hash = volume.HashFunction;
    this._blockCount = volume.BlockCount;
    this._freeBlocks = volume.FreeBlocks;
    this._tailLength = image.Length - volume.VolumeLength;
    this._super = volume.ReadBlock(ReiserFsFormat.SuperblockOffset / this._blockSize);
    for (var i = 0L; i * this.BlocksPerMap < volume.BlockCount; ++i) this._maps.Add(volume.MapBlock(i), volume.ReadBlock(volume.MapBlock(i)));
    foreach (var (block, level, items) in volume.Nodes) {
      if (level > 1) {
        this._innerBlocks.Add(block);
        continue;
      }
      var leaf = new Leaf(block);
      leaf.Items.AddRange(items.Select(i => new Item(i.Key, i.Version, i.Count, volume.ReadBody(i))));
      this._leaves.Add(leaf);
    }
  }

  /// <summary>Makes the changes of <paramref name="change"/>, or none of them if one fails.</summary>
  /// <exception cref="NotSupportedException">The volume is damaged, or was not unmounted.</exception>
  public static void Edit(Stream image, Action<ReiserFsEditor> change) {
    ArgumentNullException.ThrowIfNull(image);
    ReiserFsEditor editor;
    using (var volume = new ReiserFsVolume(image)) {
      ReiserFsOperations.RequireChangeable(volume);
      if (volume.HashFunction == 0) throw new NotSupportedException("ReiserFS: the volume was left unchanged: it does not say how its names are sorted.");
      editor = new ReiserFsEditor(image, volume);
    }
    change(editor);
    if (editor._changed) editor.Commit();
  }

  // ── changes ─────────────────────────────────────────────────────────────

  /// <summary>Adds a file with the folders it needs. One that has the same name already loses that name.</summary>
  public void Add(string path, byte[] content) {
    var (folder, name) = this.FindFolder(path, create: true);
    if (this.Find(folder, name) is { } old) {
      if (this.StatOf((old.DirId, old.ObjectId)).IsFolder) throw new NotSupportedException($"ReiserFS: '{path}' is a folder.");
      this.RemoveName(folder, old, path);
    }
    if (this._isOldFormat && content.LongLength > int.MaxValue) throw new NotSupportedException($"ReiserFS: '{path}' is too long for a volume of format 3.5.");

    var id = (folder.ObjectId, ObjectId: this.NewObjectId());
    var direct = content.Length <= this.LongestDirect;
    var blocks = direct ? content.Length == 0 ? 0 : 1 : (content.Length + this._blockSize - 1) / this._blockSize;
    this.Insert(new(new(id.Item1, id.ObjectId, 0, ReiserItemType.StatData), this.Version, 0xFFFF,
      this.NewStat(ReiserStat.FileMode, 1, content.Length, (uint)(blocks * (this._blockSize / 512)), direct && content.Length > 0)));
    if (direct) {
      if (content.Length > 0) this.Insert(new(new(id.Item1, id.ObjectId, 1, ReiserItemType.Direct), this.Version, 0xFFFF, content));
    } else {
      var perItem = (this.Payload - ReiserFsFormat.ItemHeadSize) / 4;
      for (var first = 0; first < blocks; first += perItem) {
        var pointers = new byte[Math.Min(perItem, blocks - first) * 4];
        for (var i = 0; i < pointers.Length / 4; ++i) {
          var block = this.Allocate();
          BinaryPrimitives.WriteUInt32LittleEndian(pointers.AsSpan(i * 4), (uint)block);
          this._content.Add((block, content, (first + i) * this._blockSize));
        }
        // In the old format the item says how much of its last block is not in use.
        var unused = this._isOldFormat && first + perItem >= blocks ? blocks * this._blockSize - content.Length : 0;
        this.Insert(new(new(id.Item1, id.ObjectId, (ulong)((long)first * this._blockSize + 1), ReiserItemType.Indirect), this.Version, unused, pointers));
      }
    }
    this.AddName(folder, name, id, isFolder: false);
  }

  /// <summary>Adds a folder, unless there is one.</summary>
  public void AddFolder(string path) {
    if (Split(path).Count > 0) this.FindFolder($"{path}/.folder", create: true);
  }

  /// <summary>Removes a name. A file goes with its last one, a folder with everything in it.</summary>
  /// <returns>Whether there was such a name.</returns>
  public bool Remove(string path) {
    if (Split(path).Count == 0) return false;
    try {
      var (folder, name) = this.FindFolder(path, create: false);
      if (this.Find(folder, name) is not { } entry) return false;
      this.RemoveName(folder, entry, path);
      return true;
    } catch (DirectoryNotFoundException) {
      return false;
    }
  }

  private static List<string> Split(string path) => [.. path.Replace('\\', '/').Split('/').Where(p => p is not ("" or "." or ".."))];

  private readonly record struct FolderId(uint DirId, uint ObjectId);

  private (FolderId Folder, byte[] Name) FindFolder(string path, bool create) {
    var parts = Split(path);
    if (parts.Count == 0) throw new ArgumentException($"ReiserFS: '{path}' names no file.");
    if (parts[0] == ReiserFsFormat.AttributeFolder) throw new NotSupportedException($"ReiserFS: '{parts[0]}' is where Linux keeps attributes.");
    var folder = new FolderId(ReiserFsFormat.RootDirId, ReiserFsFormat.RootObjectId);
    for (var i = 0; ; ++i) {
      var name = Encoding.UTF8.GetBytes(parts[i]);
      var longest = Math.Min(ReiserFsFormat.MaxNameLength, this._blockSize - ReiserFsFormat.NodeHeadSize - ReiserFsFormat.ItemHeadSize - ReiserFsFormat.EntryHeadSize);
      if (name.Length > longest) throw new NotSupportedException($"ReiserFS: the name '{parts[i]}' is longer than {longest} bytes.");
      if (i == parts.Count - 1) return (folder, name);
      if (this.Find(folder, name) is { } found) {
        if (!this.StatOf((found.DirId, found.ObjectId)).IsFolder) {
          if (create) throw new NotSupportedException($"ReiserFS: '{string.Join('/', parts.Take(i + 1))}' is a file, not a folder.");
          throw new DirectoryNotFoundException();
        }
        folder = new(found.DirId, found.ObjectId);
      } else if (create) folder = this.NewFolder(folder, name);
      else throw new DirectoryNotFoundException();
    }
  }

  private FolderId NewFolder(FolderId parent, byte[] name) {
    var id = (DirId: parent.ObjectId, ObjectId: this.NewObjectId());
    List<Name> own = [this.NewName(1, id.DirId, id.ObjectId, "."u8.ToArray()), this.NewName(2, parent.DirId, parent.ObjectId, ".."u8.ToArray())];
    var body = Pack(own);
    this.Insert(new(new(id.DirId, id.ObjectId, 0, ReiserItemType.StatData), this.Version, 0xFFFF, this.NewStat(ReiserStat.FolderMode, 2, body.Length, 1, false)));
    this.Insert(new(new(id.DirId, id.ObjectId, 1, ReiserItemType.Folder), 0, own.Count, body));
    this.AddName(parent, name, id, isFolder: true);
    return new(id.DirId, id.ObjectId);
  }

  private byte[] NewStat(int mode, uint links, long size, uint blocks, bool startsInTree) {
    var body = new byte[this.StatSize];
    BinaryPrimitives.WriteUInt16LittleEndian(body, (ushort)mode);
    ReiserStat.Update(body, links, size, blocks, this._now);
    if (this._isOldFormat) {
      BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(12), this._now);
      // Where the part of the file begins that lies in the tree.
      BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(28), startsInTree ? 1 : mode == ReiserStat.FileMode ? 0xFFFFFFFF : 0);
    } else {
      BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(24), this._now);
      this._super.AsSpan(ReiserFsFormat.SuperblockOffset % this._blockSize + 76, 4).CopyTo(body.AsSpan(40)); // generation
    }
    return body;
  }

  // ── names ───────────────────────────────────────────────────────────────

  private Name? Find(FolderId folder, byte[] name) {
    var hash = ReiserFsFormat.HashOf(name, this._hash);
    if (this.NamesOf(folder).FirstOrDefault(n => (n.Offset & 0x7FFFFF80) == hash && n.Bytes.AsSpan().SequenceEqual(name)) is { } found) return found;
    // A name in another encoding is listed as the characters it was taken for.
    if (!name.AsSpan().ContainsAnyExceptInRange((byte)0, (byte)0x7F)) return null;
    var text = Encoding.UTF8.GetString(name);
    return this.NamesOf(folder).FirstOrDefault(n => ReiserFsFormat.DecodeName(n.Bytes) == text);
  }

  private IEnumerable<Name> NamesOf(FolderId folder) => this.ItemsOf((folder.DirId, folder.ObjectId)).Where(i => i.Key.Type == ReiserItemType.Folder).SelectMany(Unpack);

  private void AddName(FolderId folder, byte[] name, (uint DirId, uint ObjectId) target, bool isFolder) {
    var hash = ReiserFsFormat.HashOf(name, this._hash);
    var taken = this.NamesOf(folder).Where(n => (n.Offset & 0x7FFFFF80) == hash).Select(n => n.Offset).ToHashSet();
    var offset = hash;
    while (taken.Contains(offset))
      if (++offset - hash > 127) throw new NotSupportedException($"ReiserFS: the folder has no room for another name with the hash of '{Encoding.UTF8.GetString(name)}'.");

    var (leaf, index) = this.Locate(new(folder.DirId, folder.ObjectId, offset, ReiserItemType.Folder), orBefore: true);
    var item = this._leaves[leaf].Items[index];
    var names = Unpack(item);
    names.Insert(names.FindLastIndex(n => n.Offset < offset) + 1, this.NewName(offset, target.DirId, target.ObjectId, name));
    this.ReplaceNames(leaf, index, item, names, out var grown);
    this.ChangeFolder(folder, grown, isFolder ? 1 : 0);
  }

  private void RemoveName(FolderId folder, Name entry, string path) {
    var stat = this.StatOf((entry.DirId, entry.ObjectId));
    var isFolder = stat.IsFolder;
    if (isFolder) {
      var inside = new FolderId(entry.DirId, entry.ObjectId);
      foreach (var child in this.NamesOf(inside).Where(n => n.Offset > 2).ToList()) this.RemoveName(inside, child, $"{path}/{Encoding.UTF8.GetString(child.Bytes)}");
    }
    if (isFolder || stat.Links <= 1) this.RemoveObject((entry.DirId, entry.ObjectId));
    else this.ChangeStat((entry.DirId, entry.ObjectId), s => s with { Links = s.Links - 1 });

    var (leaf, index) = this.Locate(new(folder.DirId, folder.ObjectId, entry.Offset, ReiserItemType.Folder), orBefore: true);
    var item = this._leaves[leaf].Items[index];
    this.ReplaceNames(leaf, index, item, [.. Unpack(item).Where(n => n.Offset != entry.Offset)], out var grown);
    this.ChangeFolder(folder, grown, isFolder ? -1 : 0);
  }

  private void ReplaceNames(int leaf, int index, Item item, List<Name> names, out int grown) {
    var items = this._leaves[leaf].Items;
    if (names.Count == 0) {
      grown = -item.Body.Length;
      items.RemoveAt(index);
      this.Touch(leaf);
      return;
    }
    var body = Pack(names);
    grown = body.Length - item.Body.Length;
    items[index] = item with { Key = item.Key with { Offset = names[0].Offset }, Count = names.Count, Body = body };
    this.Touch(leaf);
  }

  private void ChangeFolder(FolderId folder, int grown, int folders)
    => this.ChangeStat((folder.DirId, folder.ObjectId), s => {
      var size = s.Size + grown;
      // A folder that holds too many others to count them has the link count 1.
      return s with { Size = size, Blocks = (uint)((size + 511) / 512), Links = s.Links == 1 ? 1 : (uint)(s.Links + folders), ModifyTime = this._now };
    });

  private static List<Name> Unpack(Item item) {
    var names = new List<Name>(item.Count);
    var end = item.Body.Length;
    for (var i = 0; i < item.Count; ++i) {
      var head = item.Body.AsSpan(i * ReiserFsFormat.EntryHeadSize);
      var location = BinaryPrimitives.ReadUInt16LittleEndian(head[12..]);
      var bytes = item.Body.AsSpan(location, end - location);
      if (bytes.IndexOf((byte)0) is >= 0 and var zero) bytes = bytes[..zero];
      names.Add(new(BinaryPrimitives.ReadUInt32LittleEndian(head), BinaryPrimitives.ReadUInt32LittleEndian(head[4..]), BinaryPrimitives.ReadUInt32LittleEndian(head[8..]),
        BinaryPrimitives.ReadUInt16LittleEndian(head[14..]), bytes.ToArray(), end - location));
      end = location;
    }
    return names;
  }

  /// <summary>New names take a multiple of 8 bytes, except in the old format. Those of a volume that was converted may have either length.</summary>
  private Name NewName(uint offset, uint dirId, uint objectId, byte[] bytes)
    => new(offset, dirId, objectId, ReiserFsFormat.EntryVisible, bytes, this._isOldFormat ? bytes.Length : (bytes.Length + 7) & ~7);

  private static byte[] Pack(List<Name> names) {
    var body = new byte[names.Sum(n => ReiserFsFormat.EntryHeadSize + n.Space)];
    var end = body.Length;
    for (var i = 0; i < names.Count; ++i) {
      end -= names[i].Space;
      names[i].Bytes.CopyTo(body.AsSpan(end));
      var head = body.AsSpan(i * ReiserFsFormat.EntryHeadSize);
      BinaryPrimitives.WriteUInt32LittleEndian(head, names[i].Offset);
      BinaryPrimitives.WriteUInt32LittleEndian(head[4..], names[i].DirId);
      BinaryPrimitives.WriteUInt32LittleEndian(head[8..], names[i].ObjectId);
      BinaryPrimitives.WriteUInt16LittleEndian(head[12..], (ushort)end);
      BinaryPrimitives.WriteUInt16LittleEndian(head[14..], names[i].State);
    }
    return body;
  }

  // ── objects ─────────────────────────────────────────────────────────────

  private ReiserStat StatOf((uint DirId, uint ObjectId) id) {
    var (leaf, index) = this.Locate(new(id.DirId, id.ObjectId, 0, ReiserItemType.StatData), orBefore: false);
    return ReiserStat.Parse(this._leaves[leaf].Items[index].Body);
  }

  private void ChangeStat((uint DirId, uint ObjectId) id, Func<ReiserStat, ReiserStat> change) {
    var (leaf, index) = this.Locate(new(id.DirId, id.ObjectId, 0, ReiserItemType.StatData), orBefore: false);
    var item = this._leaves[leaf].Items[index];
    var body = (byte[])item.Body.Clone();
    var stat = change(ReiserStat.Parse(body));
    // A device has its number where the old format counts blocks; only folders get another count here.
    ReiserStat.Update(body, stat.Links, stat.Size, stat.Blocks, stat.ModifyTime);
    this._leaves[leaf].Items[index] = item with { Body = body };
    this._leaves[leaf].Changed = this._changed = true;
  }

  private IEnumerable<Item> ItemsOf((uint DirId, uint ObjectId) id) {
    var (leaf, index) = this.Locate(new(id.DirId, id.ObjectId, 0, ReiserItemType.StatData), orBefore: true);
    for (; leaf < this._leaves.Count; ++leaf, index = 0)
      for (; index < this._leaves[leaf].Items.Count; ++index) {
        var item = this._leaves[leaf].Items[index];
        if ((item.Key.DirId, item.Key.ObjectId) == id) yield return item;
        else if (item.Key.CompareTo(new(id.DirId, id.ObjectId, ulong.MaxValue, ReiserItemType.Unknown)) > 0) yield break;
      }
  }

  private void RemoveObject((uint DirId, uint ObjectId) id) {
    var generation = this._isOldFormat || this.ItemsOf(id).First().Body is not { Length: ReiserStat.SizeV2 } stat ? id.DirId : BinaryPrimitives.ReadUInt32LittleEndian(stat.AsSpan(40));
    foreach (var item in this.ItemsOf(id).Where(i => i.Key.Type == ReiserItemType.Indirect))
      for (var i = 0; i + 4 <= item.Body.Length; i += 4)
        if (BinaryPrimitives.ReadUInt32LittleEndian(item.Body.AsSpan(i)) is not 0 and var block) this.Release(block);
    for (var (leaf, _) = this.Locate(new(id.DirId, id.ObjectId, 0, ReiserItemType.StatData), orBefore: true); leaf < this._leaves.Count; ++leaf) {
      var items = this._leaves[leaf].Items;
      if (items.Count > 0 && items[0].Key.CompareTo(new(id.DirId, id.ObjectId, ulong.MaxValue, ReiserItemType.Unknown)) > 0) break;
      if (items.RemoveAll(i => (i.Key.DirId, i.Key.ObjectId) == id) > 0) this._leaves[leaf].Changed = this._changed = true;
    }
    this._leaves.RemoveAll(l => l.Items.Count == 0 && this.ReleaseNode(l.Block));
    this.RemoveAttributes($"{id.ObjectId:X}.{generation:X}");
  }

  /// <summary>Linux keeps the attributes of an object in a hidden folder that is named after its numbers.</summary>
  private void RemoveAttributes(string name) {
    var root = new FolderId(ReiserFsFormat.RootDirId, ReiserFsFormat.RootObjectId);
    if (this.Find(root, Encoding.UTF8.GetBytes(ReiserFsFormat.AttributeFolder)) is not { } hidden) return;
    if (this.Find(new(hidden.DirId, hidden.ObjectId), "xattrs"u8.ToArray()) is not { } all) return;
    var folder = new FolderId(all.DirId, all.ObjectId);
    if (this.Find(folder, Encoding.UTF8.GetBytes(name)) is { } own) this.RemoveName(folder, own, name);
  }

  /// <summary>
  /// The list of numbers holds, in turn, the first one in use and the first one free again. Linux
  /// takes the first free one, which always stands at the second place.
  /// </summary>
  private uint NewObjectId() {
    var super = this._super.AsSpan(ReiserFsFormat.SuperblockOffset % this._blockSize);
    var count = BinaryPrimitives.ReadUInt16LittleEndian(super[48..]);
    var list = super[(this._isOldFormat ? ReiserFsFormat.SuperblockSizeV1 : ReiserFsFormat.SuperblockSizeV2)..];
    if (count < 2 || count % 2 != 0 || count * 4 > list.Length) throw new NotSupportedException("ReiserFS: the volume was left unchanged: its list of object numbers cannot be read.");
    var id = BinaryPrimitives.ReadUInt32LittleEndian(list[4..]);
    BinaryPrimitives.WriteUInt32LittleEndian(list[4..], id + 1);
    if (count > 2 && BinaryPrimitives.ReadUInt32LittleEndian(list[8..]) == id + 1) {
      list[12..(count * 4)].CopyTo(list[4..]);
      list.Slice((count - 2) * 4, 8).Clear();
      BinaryPrimitives.WriteUInt16LittleEndian(super[48..], (ushort)(count - 2));
    }
    return id;
  }

  // ── leaves ──────────────────────────────────────────────────────────────

  /// <summary>Finds the item with a key, or the last one before it.</summary>
  private (int Leaf, int Index) Locate(ReiserKey key, bool orBefore) {
    var (low, high) = (0, this._leaves.Count - 1);
    while (low < high) {
      var middle = (low + high + 1) / 2;
      if (this._leaves[middle].Items[0].Key.CompareTo(key) <= 0) low = middle;
      else high = middle - 1;
    }
    var index = this._leaves[low].Items.FindLastIndex(i => i.Key.CompareTo(key) <= 0);
    if (!orBefore && (index < 0 || this._leaves[low].Items[index].Key != key)) throw new InvalidDataException($"ReiserFS: object {key.ObjectId} is missing.");
    return (low, orBefore ? Math.Max(index, 0) : index);
  }

  private void Insert(Item item) {
    var (leaf, _) = this.Locate(item.Key, orBefore: true);
    var items = this._leaves[leaf].Items;
    items.Insert(items.FindLastIndex(i => i.Key.CompareTo(item.Key) < 0) + 1, item);
    this.Touch(leaf);
  }

  /// <summary>
  /// Splits a leaf that has become too full. The names of a folder may be split between two of them,
  /// never inside one; the same goes for the pointers of a file, which are made to fill a leaf.
  /// </summary>
  private void Touch(int index) {
    var leaf = this._leaves[index];
    leaf.Changed = this._changed = true;
    if (leaf.Items.Count == 0) {
      this.ReleaseNode(leaf.Block);
      this._leaves.RemoveAt(index);
      return;
    }
    if (leaf.Used <= this.Payload) return;

    var waiting = new Stack<Item>(leaf.Items.AsEnumerable().Reverse());
    leaf.Items.Clear();
    var used = 0;
    while (waiting.TryPop(out var item)) {
      var room = this.Payload - used - ReiserFsFormat.ItemHeadSize;
      if (item.Body.Length > room) {
        if (item.Key.Type == ReiserItemType.Folder) {
          var names = Unpack(item);
          var (count, size) = (0, 0);
          while (size + ReiserFsFormat.EntryHeadSize + names[count].Space is var next && next <= room) (size, count) = (next, count + 1);
          // The two names every folder has stay together.
          if (count > (names[0].Offset == 1 ? 1 : 0)) {
            leaf.Items.Add(item with { Count = count, Body = Pack(names[..count]) });
            var rest = names[count..];
            item = item with { Key = item.Key with { Offset = rest[0].Offset }, Count = rest.Count, Body = Pack(rest) };
          }
        }
        this._leaves.Insert(++index, leaf = new Leaf(this.Allocate()) { Changed = true });
        waiting.Push(item);
        used = 0;
        continue;
      }
      leaf.Items.Add(item);
      used += item.Body.Length + ReiserFsFormat.ItemHeadSize;
    }
  }

  /// <summary>
  /// Joins changed leaves with their neighbours wherever two fit into one. Linux relies on that: it
  /// stops with a panic when it adds to a last leaf that would fit into the one before it.
  /// </summary>
  private void JoinLeaves() {
    for (var i = 0; i + 1 < this._leaves.Count;) {
      var (left, right) = (this._leaves[i], this._leaves[i + 1]);
      var (last, first) = (left.Items[^1], right.Items[0]);
      var continues = first.Key.Type != ReiserItemType.StatData && (first.Key.DirId, first.Key.ObjectId, first.Key.Type, first.Version) == (last.Key.DirId, last.Key.ObjectId, last.Key.Type, last.Version);
      if (!left.Changed && !right.Changed || left.Used + right.Used - (continues ? ReiserFsFormat.ItemHeadSize : 0) > this.Payload) {
        ++i;
        continue;
      }
      if (continues) {
        left.Items[^1] = first.Key.Type == ReiserItemType.Folder
          ? last with { Count = last.Count + first.Count, Body = Pack([.. Unpack(last), .. Unpack(first)]) }
          : last with { Count = first.Count, Body = [.. last.Body, .. first.Body] };
        right.Items.RemoveAt(0);
      }
      left.Items.AddRange(right.Items);
      left.Changed = true;
      this._leaves.RemoveAt(i + 1);
      this.Release(right.Block);
    }
  }

  // ── space ───────────────────────────────────────────────────────────────

  private (byte[] Map, int Bit) PlaceOf(long block) {
    var index = block / this.BlocksPerMap;
    return (this._maps[index == 0 ? ReiserFsFormat.SuperblockOffset / this._blockSize + 1 : index * this.BlocksPerMap], (int)(block % this.BlocksPerMap));
  }

  /// <summary>Takes the next free block. A full volume grows.</summary>
  private long Allocate() {
    for (; this._nextFree < this._blockCount; ++this._nextFree) {
      var (map, bit) = this.PlaceOf(this._nextFree);
      if (bit % 8 == 0 && map[bit / 8] == 0xFF) {
        this._nextFree += 7;
        continue;
      }
      if ((map[bit / 8] & 1 << bit % 8) == 0) break;
    }
    if (this._nextFree >= this._blockCount) this.Grow();
    var block = this._nextFree++;
    var (own, at) = this.PlaceOf(block);
    own[at / 8] |= (byte)(1 << at % 8);
    --this._freeBlocks;
    this._freed.Remove(block);
    return block;
  }

  private void Grow() {
    if (this._tailLength > 0) throw new NotSupportedException("ReiserFS: the volume was left unchanged: it is full and cannot grow, because something lies behind it.");
    var block = this._blockCount;
    if (block % this.BlocksPerMap == 0) {
      // The first block a new map describes is the map itself.
      var map = new byte[this._blockSize];
      map.AsSpan().Fill(0xFF);
      this._maps.Add(block++, map);
    }
    if (block >= uint.MaxValue) throw new NotSupportedException("ReiserFS: the volume was left unchanged: it cannot have more blocks.");
    this._blockCount = block + 1;
    // Everything behind the end counts as used, so the new block only has to be freed.
    var (own, at) = this.PlaceOf(block);
    own[at / 8] &= (byte)~(1 << at % 8);
    ++this._freeBlocks;
    this._nextFree = block;
  }

  private void Release(long block) {
    var (map, bit) = this.PlaceOf(block);
    map[bit / 8] &= (byte)~(1 << bit % 8);
    ++this._freeBlocks;
    this._freed.Add(block);
    this._nextFree = Math.Min(this._nextFree, block);
  }

  private bool ReleaseNode(long block) {
    this.Release(block);
    return true;
  }

  // ── writing ─────────────────────────────────────────────────────────────

  private void Commit() {
    this.JoinLeaves();
    foreach (var leaf in this._leaves)
      if (leaf.Changed) this._blocks[leaf.Block] = this.Write(leaf);
    var (root, height) = this.WriteInnerNodes();
    foreach (var (block, map) in this._maps) this._blocks[block] = map;
    foreach (var block in this._freed) this._blocks[block] = new byte[this._blockSize];

    var super = this._super.AsSpan(ReiserFsFormat.SuperblockOffset % this._blockSize);
    BinaryPrimitives.WriteUInt32LittleEndian(super, (uint)this._blockCount);
    BinaryPrimitives.WriteUInt32LittleEndian(super[4..], (uint)this._freeBlocks);
    BinaryPrimitives.WriteUInt32LittleEndian(super[8..], (uint)root);
    BinaryPrimitives.WriteUInt16LittleEndian(super[68..], (ushort)height);
    var maps = (this._blockCount + this.BlocksPerMap - 1) / this.BlocksPerMap;
    BinaryPrimitives.WriteUInt16LittleEndian(super[70..], maps > ushort.MaxValue ? (ushort)0 : (ushort)maps);
    this._blocks[ReiserFsFormat.SuperblockOffset / this._blockSize] = this._super;

    if (this._image.Length < this._blockCount * this._blockSize) this._image.SetLength(this._blockCount * this._blockSize);
    var zeros = new byte[this._blockSize];
    foreach (var (block, content, at) in this._content) {
      this._image.Position = block * this._blockSize;
      var length = Math.Min(this._blockSize, content.Length - at);
      this._image.Write(content, at, length);
      this._image.Write(zeros, 0, this._blockSize - length);
    }
    foreach (var (block, bytes) in this._blocks.OrderBy(b => b.Key)) {
      this._image.Position = block * this._blockSize;
      this._image.Write(bytes);
    }
    this._image.Flush();
  }

  private byte[] Write(Leaf leaf) {
    var node = new byte[this._blockSize];
    var end = node.Length;
    for (var i = 0; i < leaf.Items.Count; ++i) {
      var item = leaf.Items[i];
      end -= item.Body.Length;
      item.Body.CopyTo(node.AsSpan(end));
      var head = node.AsSpan(ReiserFsFormat.NodeHeadSize + i * ReiserFsFormat.ItemHeadSize);
      item.Key.Write(head, item.Version);
      BinaryPrimitives.WriteUInt16LittleEndian(head[16..], (ushort)item.Count);
      BinaryPrimitives.WriteUInt16LittleEndian(head[18..], (ushort)item.Body.Length);
      BinaryPrimitives.WriteUInt16LittleEndian(head[20..], (ushort)end);
      BinaryPrimitives.WriteUInt16LittleEndian(head[22..], (ushort)item.Version);
    }
    BinaryPrimitives.WriteUInt16LittleEndian(node, 1);
    BinaryPrimitives.WriteUInt16LittleEndian(node.AsSpan(2), (ushort)leaf.Items.Count);
    BinaryPrimitives.WriteUInt16LittleEndian(node.AsSpan(4), (ushort)(this.Payload - leaf.Used));
    return node;
  }

  /// <summary>Builds the nodes above the leaves anew, in the blocks the old ones had as far as they go.</summary>
  private (long Root, int Height) WriteInnerNodes() {
    var old = new Queue<long>(this._innerBlocks);
    var level = this._leaves.ConvertAll(l => (l.Block, First: l.Items[0], l.Used));
    var height = 2;
    var most = (this.Payload - ReiserFsFormat.ChildSize) / (ReiserKey.Size + ReiserFsFormat.ChildSize) + 1;
    for (; level.Count > 1; ++height) {
      if (height == ReiserFsFormat.MaxTreeHeight) throw new NotSupportedException("ReiserFS: the volume was left unchanged: its tree cannot grow any more.");
      var above = new List<(long, Item, int)>();
      var nodes = (level.Count + most - 1) / most;
      for (var n = 0; n < nodes; ++n) {
        var children = level[(int)((long)level.Count * n / nodes)..(int)((long)level.Count * (n + 1) / nodes)];
        var node = new byte[this._blockSize];
        BinaryPrimitives.WriteUInt16LittleEndian(node, (ushort)height);
        BinaryPrimitives.WriteUInt16LittleEndian(node.AsSpan(2), (ushort)(children.Count - 1));
        var used = (children.Count - 1) * ReiserKey.Size + children.Count * ReiserFsFormat.ChildSize;
        BinaryPrimitives.WriteUInt16LittleEndian(node.AsSpan(4), (ushort)(this.Payload - used));
        for (var i = 0; i < children.Count; ++i) {
          if (i > 0) children[i].First.Key.Write(node.AsSpan(ReiserFsFormat.NodeHeadSize + (i - 1) * ReiserKey.Size), children[i].First.Version);
          var child = node.AsSpan(ReiserFsFormat.NodeHeadSize + (children.Count - 1) * ReiserKey.Size + i * ReiserFsFormat.ChildSize);
          BinaryPrimitives.WriteUInt32LittleEndian(child, (uint)children[i].Block);
          BinaryPrimitives.WriteUInt16LittleEndian(child[4..], (ushort)children[i].Used);
        }
        var block = old.TryDequeue(out var reused) ? reused : this.Allocate();
        this._blocks[block] = node;
        above.Add((block, children[0].First, used));
      }
      level = above;
    }
    while (old.TryDequeue(out var unused)) this.Release(unused);
    return (level[0].Block, height);
  }
}
