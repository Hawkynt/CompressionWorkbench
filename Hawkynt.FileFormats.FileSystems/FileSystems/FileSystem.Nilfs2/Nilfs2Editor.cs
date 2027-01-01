using System.Buffers.Binary;
using System.Text;

namespace FileSystem.Nilfs2;

/// <summary>
/// Adds and removes files of a NILFS2 volume of any maker. Other names of the same file, links,
/// owners, times, earlier checkpoints and snapshots stay as they are.
/// </summary>
internal sealed class Nilfs2Editor {
  private const ushort FolderMode = 0x41ED, FileMode = 0x81A4;
  private const byte FileType = 1, FolderType = 2;
  private const int EntryHeader = 12, LongestName = 255, MostLinks = 32000;

  /// <summary>A folder, and where in it each name stands.</summary>
  private sealed class Folder {
    public required ulong Number;
    public required Nilfs2MappedFile File;
    public readonly Dictionary<string, (ulong Inode, long Block, int At)> Names = new(StringComparer.Ordinal);
    public long Blocks;
    public long FirstWithRoom;
  }

  private readonly Nilfs2Transaction _transaction;
  private readonly Dictionary<ulong, Folder> _folders = [];
  private bool _isChanged;

  private int BlockSize => this._transaction.Geometry.BlockSize;

  /// <summary>Continues a volume.</summary>
  public Nilfs2Editor(Nilfs2Volume volume, ulong time) => this._transaction = new(volume, time);

  /// <summary>Starts an empty volume.</summary>
  public Nilfs2Editor(Nilfs2Transaction empty) {
    this._transaction = empty;
    empty.CreateInode(FolderMode, 2, empty.Time, Nilfs2Transaction.RootInode);
    this.StartFolder(Nilfs2Transaction.RootInode, Nilfs2Transaction.RootInode);
    this._isChanged = true;
  }

  /// <summary>Writes what has changed, if anything has.</summary>
  public void Commit(Stream image) {
    if (this._isChanged) this._transaction.Commit(image);
  }

  // ── files ──────────────────────────────────────────────────────────────

  /// <summary>Stores a file under a path, and makes the folders that are missing. The name leaves the file it had.</summary>
  public void Add(string path, long size, Func<Stream> open, ulong? modified = null) {
    var parts = Split(path);
    if (parts.Length == 0) throw new ArgumentException($"'{path}' names no file.", nameof(path));
    var folder = this.OpenFolders(parts.AsSpan(0, parts.Length - 1), path);
    if (folder.Names.TryGetValue(KeyOf(parts[^1]), out var existing)) {
      if (this.IsFolder(existing.Inode)) throw Refused($"'{path}' is a folder");
      this.Unlink(folder, KeyOf(parts[^1]), existing.Inode);
    }
    var number = this._transaction.CreateInode(FileMode, 1, modified ?? this._transaction.Time);
    this._transaction.SetContent(number, path, size, open);
    this.Insert(folder, parts[^1], number, FileType);
  }

  /// <summary>Makes a folder and those above it, as far as they are missing.</summary>
  public void AddFolder(string path, ulong? modified = null) {
    var parts = Split(path);
    var folder = this.OpenFolders(parts, path);
    if (modified is { } time) BinaryPrimitives.WriteUInt64LittleEndian(this._transaction.OpenInode(folder.Number)[24..], time);
  }

  /// <summary>Gives a file other content and keeps its inode, and with it every other name. Returns false if there is no such file.</summary>
  public bool Replace(string path, byte[] data) {
    if (this.Find(path) is not var (_, _, number) || (this.ModeOf(number) & 0xF000) != 0x8000) return false;
    this._transaction.SetContent(number, path, data.Length, () => new MemoryStream(data, writable: false));
    this.Touch(number, modify: true);
    this._isChanged = true;
    return true;
  }

  /// <summary>Takes a name away, and the file with its last one. A folder goes with all it holds.</summary>
  public bool Remove(string path) {
    if (this.Find(path) is not var (folder, name, number)) return false;
    this.RemoveAll(folder, name, number);
    return true;
  }

  private void RemoveAll(Folder folder, string name, ulong number) {
    if (!this.IsFolder(number)) {
      this.Unlink(folder, name, number);
      return;
    }
    var gone = this.OpenFolder(number);
    foreach (var (held, (inode, _, _)) in gone.Names.ToList()) this.RemoveAll(gone, held, inode);
    this.TakeOut(folder, name);
    this.CountLinks(folder.Number, -1);
    this._folders.Remove(number);
    this._transaction.DeleteFile(number);
  }

  private void Unlink(Folder folder, string name, ulong number) {
    this.TakeOut(folder, name);
    if (this.CountLinks(number, -1) == 0) this._transaction.DeleteFile(number);
    else this.Touch(number, modify: false);
  }

  private int CountLinks(ulong number, int change) {
    var links = this._transaction.OpenInode(number)[50..];
    var count = BinaryPrimitives.ReadUInt16LittleEndian(links) + change;
    BinaryPrimitives.WriteUInt16LittleEndian(links, (ushort)count);
    // Every changed inode has its map written, so the blocks it leads to have to be known.
    this._transaction.OpenFile(number);
    return count;
  }

  private int ModeOf(ulong number) => BinaryPrimitives.ReadUInt16LittleEndian(this._transaction.PeekInode(number)[48..]);
  private bool IsFolder(ulong number) => (this.ModeOf(number) & 0xF000) == 0x4000;

  private void Touch(ulong number, bool modify) {
    var inode = this._transaction.OpenInode(number);
    BinaryPrimitives.WriteUInt64LittleEndian(inode[16..], this._transaction.Time);
    BinaryPrimitives.WriteUInt32LittleEndian(inode[32..], 0);
    if (!modify) return;
    BinaryPrimitives.WriteUInt64LittleEndian(inode[24..], this._transaction.Time);
    BinaryPrimitives.WriteUInt32LittleEndian(inode[36..], 0);
  }

  private static NotSupportedException Refused(string why) => new($"NILFS2: the volume was left unchanged: {why}.");

  // ── paths ──────────────────────────────────────────────────────────────

  /// <summary>A name as its bytes stand on the volume, which need not be valid text.</summary>
  private static string KeyOf(string name) => Encoding.Latin1.GetString(Encoding.UTF8.GetBytes(name));
  private static string TextOf(string key) => Encoding.UTF8.GetString(Encoding.Latin1.GetBytes(key));

  private static string[] Split(string path) {
    var parts = path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
    foreach (var part in parts)
      if (part is "." or ".." || part.Contains('\0') || Encoding.UTF8.GetByteCount(part) > LongestName) throw Refused($"'{path}' has a part that cannot be a name");
    return parts;
  }

  private Folder OpenFolders(ReadOnlySpan<string> parts, string path) {
    var folder = this.OpenFolder(Nilfs2Transaction.RootInode);
    foreach (var part in parts) {
      if (folder.Names.TryGetValue(KeyOf(part), out var entry)) {
        if (!this.IsFolder(entry.Inode)) throw Refused($"'{part}' in '{path}' is not a folder");
        folder = this.OpenFolder(entry.Inode);
        continue;
      }
      if (this.CountLinks(folder.Number, 1) > MostLinks) throw Refused($"a folder holds at most {MostLinks - 2:N0} others");
      var number = this._transaction.CreateInode(FolderMode, 2, this._transaction.Time);
      this.Insert(folder, part, number, FolderType);
      folder = this.StartFolder(number, folder.Number);
    }
    return folder;
  }

  /// <summary>Looks a path up as it is written, and else regardless of case if only one name is meant then.</summary>
  private (Folder Folder, string Name, ulong Inode)? Find(string path) {
    (Folder Folder, string Name, ulong Inode)? found = null;
    foreach (var part in path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries)) {
      var number = found?.Inode ?? Nilfs2Transaction.RootInode;
      if (!this.IsFolder(number)) return null;
      var folder = this.OpenFolder(number);
      var key = KeyOf(part);
      if (!folder.Names.ContainsKey(key)) {
        var alike = folder.Names.Keys.Where(k => TextOf(k).Equals(part, StringComparison.OrdinalIgnoreCase)).Take(2).ToList();
        if (alike.Count != 1) return null;
        key = alike[0];
      }
      found = (folder, key, folder.Names[key].Inode);
    }
    return found;
  }

  // ── folders ────────────────────────────────────────────────────────────

  private static int RecordLength(int nameLength) => (nameLength + EntryHeader + 7) & ~7;

  // A record that fills a block of 64 KiB is one too long for its field.
  private static int LengthAt(ReadOnlySpan<byte> block, int at) => BinaryPrimitives.ReadUInt16LittleEndian(block[(at + 8)..]) is var length && length == ushort.MaxValue ? length + 1 : length;
  private static void SetLengthAt(Span<byte> block, int at, int length) => BinaryPrimitives.WriteUInt16LittleEndian(block[(at + 8)..], (ushort)Math.Min(length, ushort.MaxValue));

  private static void WriteEntry(Span<byte> block, int at, ulong inode, ReadOnlySpan<byte> name, byte type, int length) {
    BinaryPrimitives.WriteUInt64LittleEndian(block[at..], inode);
    SetLengthAt(block, at, length);
    block[at + 10] = (byte)name.Length;
    block[at + 11] = type;
    name.CopyTo(block[(at + EntryHeader)..]);
  }

  private Folder StartFolder(ulong number, ulong parent) {
    var folder = new Folder { Number = number, File = this._transaction.OpenFile(number), Blocks = 1 };
    var block = folder.File.Open(0);
    WriteEntry(block, 0, number, "."u8, FolderType, RecordLength(1));
    WriteEntry(block, RecordLength(1), parent, ".."u8, FolderType, this.BlockSize - RecordLength(1));
    BinaryPrimitives.WriteInt64LittleEndian(this._transaction.OpenInode(number)[8..], this.BlockSize);
    this._folders.Add(number, folder);
    return folder;
  }

  private Folder OpenFolder(ulong number) {
    if (this._folders.TryGetValue(number, out var folder)) return folder;
    folder = new() { Number = number, File = this._transaction.OpenFile(number), Blocks = BinaryPrimitives.ReadInt64LittleEndian(this._transaction.PeekInode(number)[8..]) / this.BlockSize };
    for (var i = 0L; i < folder.Blocks; ++i) {
      var block = folder.File.Peek(i) ?? throw Refused("a folder is damaged");
      for (var at = 0; at < block.Length; at += LengthAt(block, at)) {
        var name = Encoding.Latin1.GetString(block, at + EntryHeader, block[at + 10]);
        if (BinaryPrimitives.ReadUInt64LittleEndian(block.AsSpan(at)) is not 0 and var inode && name is not ("." or "..")) folder.Names[name] = (inode, i, at);
      }
    }
    this._folders.Add(number, folder);
    return folder;
  }

  private void Insert(Folder folder, string name, ulong inode, byte type) {
    this._isChanged = true;
    var bytes = Encoding.UTF8.GetBytes(name);
    var needed = RecordLength(bytes.Length);
    void Enter(long number, int at, int length) {
      WriteEntry(folder.File.Open(number), at, inode, bytes, type, length);
      folder.Names.Add(KeyOf(name), (inode, number, at));
      folder.FirstWithRoom = number;
      this.Touch(folder.Number, modify: true);
    }

    for (var number = folder.FirstWithRoom; number < folder.Blocks; ++number) {
      var block = folder.File.Peek(number)!;
      for (var at = 0; at < block.Length; at += LengthAt(block, at)) {
        var length = LengthAt(block, at);
        var taken = BinaryPrimitives.ReadUInt64LittleEndian(block.AsSpan(at)) == 0 ? 0 : RecordLength(block[at + 10]);
        if (length - taken < needed) continue;
        if (taken > 0) SetLengthAt(folder.File.Open(number), at, taken);
        Enter(number, at + taken, length - taken);
        return;
      }
    }
    Enter(folder.Blocks++, 0, this.BlockSize);
    BinaryPrimitives.WriteInt64LittleEndian(this._transaction.OpenInode(folder.Number)[8..], folder.Blocks * this.BlockSize);
  }

  private void TakeOut(Folder folder, string name) {
    this._isChanged = true;
    var (_, number, place) = folder.Names[name];
    folder.Names.Remove(name);
    folder.FirstWithRoom = Math.Min(folder.FirstWithRoom, number);
    var block = folder.File.Open(number);
    var length = LengthAt(block, place);
    var before = -1;
    for (var at = 0; at < place; at += LengthAt(block, at)) before = at;
    block.AsSpan(place, length).Clear();
    if (before >= 0) SetLengthAt(block, before, place - before + length);
    else SetLengthAt(block, place, length);
    this.Touch(folder.Number, modify: true);
  }
}
