using System.Buffers.Binary;
using Compression.Core.Checksums;
using Compression.Core.DiskImage;

namespace FileSystem.Btrfs;

/// <summary>
/// The layer below files: superblock, chunks (logical address to place on the device), checked
/// tree blocks and checked data.
/// </summary>
/// <remarks>
/// <para>As in the kernel, a block whose checksum is wrong is not used; where the volume keeps a
/// second copy, that one is taken instead.</para>
/// <para>The layout is that of <c>https://btrfs.readthedocs.io/en/latest/dev/On-disk-format.html</c>.
/// Messages of the exceptions thrown here are parts of a sentence, for the caller to complete.</para>
/// </remarks>
internal sealed class BtrfsVolume {
  internal const int SuperblockOffset = 0x10000;
  internal const int SuperblockSize = 4096;
  private const int SystemChunksOffset = 0x32B;
  private const int SystemChunksSize = 2048;
  private const int ChecksumField = 32;

  internal const int HeaderSize = 101;
  private const int ItemSize = 25;
  private const int PointerSize = 33;
  private const int MaxLevel = 7;
  private const int CachedNodes = 64;

  internal const byte ChunkItem = 228;
  private const byte ExtentChecksumItem = 128;
  private const ulong ExtentChecksumObject = unchecked((ulong)-10L);

  private const ulong IncompatMetadataUuid = 1UL << 10;
  private const ulong IncompatZoned = 1UL << 12;
  private const ulong IncompatKnown = 0x11FFF; // all up to zoned, and simple quotas

  private const ulong ProfileStriped = 1UL << 3 | 1UL << 6 | 1UL << 7 | 1UL << 8; // RAID 0, 10, 5, 6

  internal readonly record struct Key(ulong ObjectId, byte Type, ulong Offset) : IComparable<Key> {
    public int CompareTo(Key other) {
      var result = this.ObjectId.CompareTo(other.ObjectId);
      if (result == 0) result = this.Type.CompareTo(other.Type);
      return result != 0 ? result : this.Offset.CompareTo(other.Offset);
    }
  }

  /// <param name="Place">Where the first copy of the data lies in the image.</param>
  internal readonly record struct Item(Key Key, byte[] Node, int Start, int Length, long Place) {
    public ReadOnlySpan<byte> Data => this.Node.AsSpan(this.Start, this.Length);
  }

  internal readonly record struct Root(long Logical, int Level, ulong Generation, string Name);

  /// <param name="Places">Where the copies start that are on this device.</param>
  /// <param name="Obstacle">Why the chunk cannot be read, or <see langword="null" />.</param>
  internal sealed record Chunk(long Logical, long Length, long[] Places, string? Obstacle);

  private readonly ImageAccessor _image;
  private readonly List<Chunk> _chunks = [];
  private readonly Dictionary<long, (byte[] Node, long Place)> _nodes = [];
  private readonly Queue<long> _nodeOrder = [];
  private readonly byte[] _treeId;
  private readonly ulong _deviceId;
  private readonly ushort _checksumType;
  private readonly ulong _incompatible;

  public int SectorSize { get; }
  public int NodeSize { get; }
  public long DeviceSize { get; }
  public Root RootTree { get; }

  /// <summary>Set once the root tree has been read; <see langword="null" /> when the volume has no checksums of data.</summary>
  public Root? ChecksumTree { get; set; }

  /// <summary>Whether changes were synced that are not yet in the trees.</summary>
  public bool HasLog { get; }

  public bool IsZoned => (this._incompatible & IncompatZoned) != 0;

  /// <summary>Whether this library wrote the volume. Every other tool declares features here, and so does the kernel once it has mounted one.</summary>
  public bool IsOurs => this._incompatible == 0;

  public IReadOnlyList<Chunk> Chunks => this._chunks;

  /// <summary>Why the trees cannot be read although nothing is damaged, or <see langword="null" />.</summary>
  public string? Unsupported { get; }

  internal static ushort U16(ReadOnlySpan<byte> data, int at) => BinaryPrimitives.ReadUInt16LittleEndian(data[at..]);
  internal static uint U32(ReadOnlySpan<byte> data, int at) => BinaryPrimitives.ReadUInt32LittleEndian(data[at..]);
  internal static ulong U64(ReadOnlySpan<byte> data, int at) => BinaryPrimitives.ReadUInt64LittleEndian(data[at..]);
  internal static long I64(ReadOnlySpan<byte> data, int at) => BinaryPrimitives.ReadInt64LittleEndian(data[at..]);

  /// <param name="image">The device.</param>
  /// <param name="report">Takes what is damaged but does not keep the rest from being read.</param>
  /// <exception cref="InvalidDataException">There is no Btrfs volume, or its superblock is nonsense.</exception>
  public BtrfsVolume(ImageAccessor image, Action<string> report) {
    this._image = image;
    if (image.Length < SuperblockOffset + SystemChunksOffset + 4)
      throw new InvalidDataException("image too small for superblock");
    var sb = image.Read(SuperblockOffset, SuperblockSize);
    if (!sb.AsSpan(0x40, 8).SequenceEqual("_BHRfS_M"u8))
      throw new InvalidDataException("invalid magic");

    uint sectorSize = U32(sb, 0x90), nodeSize = U32(sb, 0x94);
    if (!IsPowerOfTwo(sectorSize) || !IsPowerOfTwo(nodeSize) || sectorSize is < 512 or > 65536 || nodeSize is < 4096 or > 65536)
      throw new InvalidDataException("the superblock describes an impossible volume");
    this.SectorSize = (int)sectorSize;
    this.NodeSize = (int)nodeSize;
    this._incompatible = U64(sb, 0xBC);
    this._checksumType = U16(sb, 0xC4);
    this._deviceId = U64(sb, 0xC9);
    this.DeviceSize = I64(sb, 0xC9 + 8);
    this.HasLog = U64(sb, 0x60) != 0;
    this._treeId = sb.AsSpan((this._incompatible & IncompatMetadataUuid) != 0 ? 0x23B : 0x20, 16).ToArray();
    this.RootTree = new Root(I64(sb, 0x50), sb[0xC6], U64(sb, 0x48), "the root tree");
    var chunkTree = new Root(I64(sb, 0x58), sb[0xC7], U64(sb, 0xA4), "the chunk tree");

    if (this._checksumType > 3) {
      this.Unsupported = $"the volume has checksums of a kind this reader does not know ({this._checksumType})";
      return;
    }
    if (!this.ChecksumMatches(sb.AsSpan(ChecksumField), sb)) report("the checksum of the superblock is wrong");
    if ((this._incompatible & ~IncompatKnown) is var unknown and not 0) {
      this.Unsupported = $"the volume uses features this reader does not know (0x{unknown:X})";
      return;
    }
    if (image.Length < this.DeviceSize) report($"it ends after {image.Length} of its {this.DeviceSize} bytes");

    var systemChunks = sb.AsSpan(SystemChunksOffset, (int)Math.Min(U32(sb, 0xA0), SystemChunksSize));
    while (systemChunks.Length >= 17 + 48) {
      var logical = I64(systemChunks, 9);
      var length = 48 + U16(systemChunks, 17 + 44) * 32;
      if (systemChunks[8] != ChunkItem || systemChunks.Length < 17 + length) {
        report("the list of system chunks is damaged");
        break;
      }
      this.AddChunk(logical, systemChunks.Slice(17, length), report);
      systemChunks = systemChunks[(17 + length)..];
    }

    try {
      foreach (var item in this.Items(chunkTree, default, LastKey, ex => ReportOrThrow(ex, report)))
        if (item.Key.Type == ChunkItem) this.AddChunk((long)item.Key.Offset, item.Data, report);
    } catch (NotSupportedException ex) {
      this.Unsupported = ex.Message;
    }
  }

  internal static readonly Key LastKey = new(ulong.MaxValue, byte.MaxValue, ulong.MaxValue);

  internal static void ReportOrThrow(Exception ex, Action<string> report) {
    if (ex is not InvalidDataException) throw ex;
    report(ex.Message);
  }

  private static bool IsPowerOfTwo(uint value) => (value & (value - 1)) == 0;

  // ── Chunks ──────────────────────────────────────────────────────────────

  private void AddChunk(long logical, ReadOnlySpan<byte> item, Action<string> report) {
    if (this._chunks.Exists(c => c.Logical == logical)) return; // the system chunks are listed twice
    var stripes = item.Length < 48 ? 0 : U16(item, 44);
    var length = stripes == 0 ? 0 : I64(item, 0);
    if (length <= 0 || item.Length < 48 + stripes * 32 || logical < 0 || logical > long.MaxValue - length) {
      report($"the chunk at {logical} is damaged");
      return;
    }

    var places = new List<long>();
    for (var i = 0; i < stripes; ++i)
      if (U64(item, 48 + i * 32) == this._deviceId) {
        var place = I64(item, 48 + i * 32 + 8);
        if (place < 0 || place > long.MaxValue - length) report($"the chunk at {logical} is damaged");
        else places.Add(place);
      }
    var obstacle = stripes > 1 && (U64(item, 24) & ProfileStriped) != 0 ? "is spread over several devices"
      : places.Count == 0 ? "is on another device"
      : null;
    this._chunks.Add(new Chunk(logical, length, [.. places], obstacle));
  }

  /// <summary>Where the copies of a range start in the image.</summary>
  /// <exception cref="InvalidDataException">No chunk has the range.</exception>
  /// <exception cref="NotSupportedException">It is not on this device.</exception>
  public long[] PlacesOf(long logical, long length) {
    var chunk = this._chunks.Find(c => logical >= c.Logical && logical - c.Logical < c.Length)
      ?? throw new InvalidDataException($"address {logical} is in no chunk");
    if (length < 0 || length > chunk.Length - (logical - chunk.Logical)) throw new InvalidDataException($"address {logical} runs out of its chunk");
    if (chunk.Obstacle is { } obstacle) throw new NotSupportedException($"address {logical} {obstacle} of the volume");
    return Array.ConvertAll(chunk.Places, p => p + (logical - chunk.Logical));
  }

  // ── Trees ───────────────────────────────────────────────────────────────

  private int ChecksumSize => this._checksumType switch { 0 => 4, 1 => 8, _ => 32 };

  private bool ChecksumMatches(ReadOnlySpan<byte> data, ReadOnlySpan<byte> expected) {
    Span<byte> actual = stackalloc byte[32];
    switch (this._checksumType) {
      case 0: BinaryPrimitives.WriteUInt32LittleEndian(actual, Crc32.Compute(data, Crc32.Castagnoli)); break;
      case 1: BinaryPrimitives.WriteUInt64LittleEndian(actual, XxHash64.Compute(data)); break;
      case 2: Sha256.Compute(data).CopyTo(actual); break;
      default: Blake2b.Compute(data, 32).CopyTo(actual); break;
    }
    var size = this.ChecksumSize;
    return actual[..size].SequenceEqual(expected[..size]);
  }

  private (byte[] Node, long Place) ReadNode(long logical, int level, ulong generation, string tree) {
    if (!this._nodes.TryGetValue(logical, out var found)) {
      string? problem = null;
      foreach (var place in this.PlacesOf(logical, this.NodeSize)) {
        if (place + this.NodeSize > this._image.Length) {
          problem ??= "lies past the end of the image";
          continue;
        }
        var node = this._image.Read(place, this.NodeSize);
        if (!this.ChecksumMatches(node.AsSpan(ChecksumField), node)) problem ??= "has a wrong checksum";
        else if (I64(node, 48) != logical || !node.AsSpan(32, 16).SequenceEqual(this._treeId)) problem ??= "belongs elsewhere";
        else {
          found = (node, place);
          break;
        }
      }
      if (found.Node == null) throw new InvalidDataException($"block {logical} of {tree} {problem}");
      this._nodes[logical] = found;
      this._nodeOrder.Enqueue(logical);
      if (this._nodeOrder.Count > CachedNodes) this._nodes.Remove(this._nodeOrder.Dequeue());
    }

    if (found.Node[100] != level || U64(found.Node, 80) != generation)
      throw new InvalidDataException($"block {logical} of {tree} is not the one that was meant");
    if (U32(found.Node, 96) > (this.NodeSize - HeaderSize) / (level == 0 ? ItemSize : PointerSize))
      throw new InvalidDataException($"block {logical} of {tree} is damaged");
    return found;
  }

  private static Key KeyAt(ReadOnlySpan<byte> node, int at) => new(U64(node, at), node[at + 8], U64(node, at + 9));

  /// <summary>The number of keys in a block that are smaller than <paramref name="key" />, or not greater.</summary>
  private static int CountBelow(byte[] node, Key key, bool orEqual) {
    var size = node[100] == 0 ? ItemSize : PointerSize;
    int low = 0, high = (int)U32(node, 96);
    while (low < high) {
      var middle = (low + high) / 2;
      var order = KeyAt(node, HeaderSize + middle * size).CompareTo(key);
      if (order < 0 || orEqual && order == 0) low = middle + 1;
      else high = middle;
    }
    return low;
  }

  /// <summary>The items of a tree from one key to another, both included, in order.</summary>
  /// <param name="onProblem">Takes the reason a block cannot be read; the walk goes on behind it.
  /// Without it the reason is thrown.</param>
  /// <exception cref="InvalidDataException">A block that may hold such items is damaged.</exception>
  /// <exception cref="NotSupportedException">Such a block is not on this device.</exception>
  public IEnumerable<Item> Items(Root root, Key first, Key last, Action<Exception>? onProblem = null) {
    var open = new Stack<(byte[] Node, long Place, int Next)>();
    // No block is twice in one tree. One that is would make the walk grow without end.
    var seen = new HashSet<long>();
    if (root.Level > MaxLevel) {
      Problem(new InvalidDataException($"{root.Name} has an impossible depth"));
      yield break;
    }
    Open(root.Logical, root.Level, root.Generation);

    while (open.TryPop(out var at)) {
      var count = (int)U32(at.Node, 96);
      if (at.Node[100] != 0) {
        if (at.Next >= count) continue;
        var pointer = HeaderSize + at.Next * PointerSize;
        if (KeyAt(at.Node, pointer).CompareTo(last) > 0) continue;
        open.Push(at with { Next = at.Next + 1 });
        Open(I64(at.Node, pointer + 17), at.Node[100] - 1, U64(at.Node, pointer + 25));
        continue;
      }

      for (var i = at.Next; i < count; ++i) {
        var header = HeaderSize + i * ItemSize;
        var key = KeyAt(at.Node, header);
        if (key.CompareTo(last) > 0) break;
        uint start = U32(at.Node, header + 17), length = U32(at.Node, header + 21);
        if ((ulong)start + length > (ulong)(this.NodeSize - HeaderSize)) {
          Problem(new InvalidDataException($"block {I64(at.Node, 48)} of {root.Name} is damaged"));
          break;
        }
        var begin = HeaderSize + (int)start;
        yield return new Item(key, at.Node, begin, (int)length, at.Place + begin);
      }
    }

    void Open(long logical, int level, ulong generation) {
      try {
        if (!seen.Add(logical)) throw new InvalidDataException($"block {logical} is twice in {root.Name}");
        var (node, place) = this.ReadNode(logical, level, generation, root.Name);
        // The pointer before the first greater one leads to where the key would be.
        var next = level == 0 ? CountBelow(node, first, orEqual: false) : Math.Max(0, CountBelow(node, first, orEqual: true) - 1);
        open.Push((node, place, next));
      } catch (Exception ex) when (ex is InvalidDataException or NotSupportedException) {
        Problem(ex);
      }
    }

    void Problem(Exception ex) {
      if (onProblem == null) throw ex;
      onProblem(ex);
    }
  }

  /// <summary>The last item whose key is not greater than <paramref name="key" />.</summary>
  private Key? Floor(Root root, Key key) {
    var (logical, generation) = (root.Logical, root.Generation);
    for (var level = root.Level; ; --level) {
      var node = this.ReadNode(logical, level, generation, root.Name).Node;
      var index = CountBelow(node, key, orEqual: true) - 1;
      if (index < 0) return null;
      if (level == 0) return KeyAt(node, HeaderSize + index * ItemSize);
      var pointer = HeaderSize + index * PointerSize;
      (logical, generation) = (I64(node, pointer + 17), U64(node, pointer + 25));
    }
  }

  // ── Data ────────────────────────────────────────────────────────────────

  /// <summary>Reads whole sectors of data and checks them.</summary>
  /// <param name="check">Whether they must have checksums.</param>
  /// <exception cref="InvalidDataException">No sound copy is there.</exception>
  /// <exception cref="NotSupportedException">The data is not on this device.</exception>
  public void ReadData(long logical, Span<byte> destination, bool check) {
    var places = this.PlacesOf(logical, destination.Length);
    if (!check) {
      foreach (var place in places)
        if (place + destination.Length <= this._image.Length) {
          this._image.Read(place, destination);
          return;
        }
      throw new InvalidDataException("lies past the end of the image");
    }

    if (logical % this.SectorSize != 0 || destination.Length % this.SectorSize != 0)
      throw new InvalidDataException("does not start or end with a sector");
    var sums = this.ReadChecksums(logical, destination.Length / this.SectorSize);
    var size = this.ChecksumSize;
    if (places[0] + destination.Length <= this._image.Length) this._image.Read(places[0], destination);
    for (var i = 0; i < destination.Length / this.SectorSize; ++i) {
      var sector = destination.Slice(i * this.SectorSize, this.SectorSize);
      var sound = false;
      string? problem = null;
      for (var copy = 0; copy < places.Length && !sound; ++copy) {
        var place = places[copy] + i * this.SectorSize;
        if (place + this.SectorSize > this._image.Length) {
          problem ??= "lies past the end of the image";
          continue;
        }
        if (copy > 0 || places[0] + destination.Length > this._image.Length) this._image.Read(place, sector);
        sound = this.ChecksumMatches(sector, sums.AsSpan(i * size));
        if (!sound) problem ??= "has a wrong checksum";
      }
      if (!sound) throw new InvalidDataException(problem);
    }
  }

  private byte[] ReadChecksums(long logical, int sectors) {
    var size = this.ChecksumSize;
    var sums = new byte[sectors * size];
    var known = 0;
    var end = logical + (long)sectors * this.SectorSize;
    if (this.ChecksumTree is { } tree) {
      var wanted = new Key(ExtentChecksumObject, ExtentChecksumItem, (ulong)logical);
      // An item has the checksums of many sectors: the one that starts before the first may have it.
      foreach (var item in this.Items(tree, this.Floor(tree, wanted) ?? wanted, wanted with { Offset = (ulong)end - 1 })) {
        if (item.Key.ObjectId != ExtentChecksumObject || item.Key.Type != ExtentChecksumItem) continue;
        var start = (long)item.Key.Offset;
        var from = Math.Max(logical, start);
        var count = (int)((Math.Min(end, start + (long)(item.Length / size) * this.SectorSize) - from) / this.SectorSize);
        if (count <= 0) continue;
        item.Data.Slice((int)((from - start) / this.SectorSize) * size, count * size)
          .CopyTo(sums.AsSpan((int)((from - logical) / this.SectorSize) * size));
        known += count;
      }
    }
    return known == sectors ? sums : throw new InvalidDataException("has no checksum");
  }
}
