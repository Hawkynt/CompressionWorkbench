using System.Buffers.Binary;
using System.Text;

namespace FileSystem.ReiserFs;

/// <summary>What an item of the tree holds.</summary>
internal enum ReiserItemType { StatData = 0, Indirect = 1, Direct = 2, Folder = 3, Unknown = 15 }

/// <summary>Sorts the items of a volume: first what belongs to one object, then by its place in the object.</summary>
internal readonly record struct ReiserKey(uint DirId, uint ObjectId, ulong Offset, ReiserItemType Type) : IComparable<ReiserKey> {
  public const int Size = 16;

  private const uint IndirectV1 = 0xFFFFFFFE;
  private const uint DirectV1 = 0xFFFFFFFF;
  private const uint FolderV1 = 500;

  /// <summary>Reads a key. Only items say which of both formats theirs has; in inner nodes it follows from the type.</summary>
  public static ReiserKey Parse(ReadOnlySpan<byte> key, int? version = null) {
    var dir = BinaryPrimitives.ReadUInt32LittleEndian(key);
    var id = BinaryPrimitives.ReadUInt32LittleEndian(key[4..]);
    var packed = BinaryPrimitives.ReadUInt64LittleEndian(key[8..]);
    if ((version ?? ((packed >> 60) is 0 or 15 ? 0 : 1)) != 0)
      return new(dir, id, packed & 0x0FFF_FFFF_FFFF_FFFF, packed >> 60 <= 3 ? (ReiserItemType)(packed >> 60) : ReiserItemType.Unknown);
    return new(dir, id, (uint)packed, (uint)(packed >> 32) switch {
      0 => ReiserItemType.StatData,
      IndirectV1 => ReiserItemType.Indirect,
      DirectV1 => ReiserItemType.Direct,
      FolderV1 => ReiserItemType.Folder,
      _ => ReiserItemType.Unknown,
    });
  }

  public void Write(Span<byte> key, int version) {
    BinaryPrimitives.WriteUInt32LittleEndian(key, this.DirId);
    BinaryPrimitives.WriteUInt32LittleEndian(key[4..], this.ObjectId);
    BinaryPrimitives.WriteUInt64LittleEndian(key[8..], version != 0
      ? (ulong)this.Type << 60 | this.Offset
      : (ulong)(this.Type switch { ReiserItemType.Indirect => IndirectV1, ReiserItemType.Direct => DirectV1, ReiserItemType.Folder => FolderV1, _ => 0u }) << 32 | (uint)this.Offset);
  }

  public int CompareTo(ReiserKey other) {
    var order = this.DirId.CompareTo(other.DirId);
    if (order == 0) order = this.ObjectId.CompareTo(other.ObjectId);
    if (order == 0) order = this.Offset.CompareTo(other.Offset);
    return order != 0 ? order : this.Type.CompareTo(other.Type);
  }
}

/// <summary>Owner, rights, size and times of an object, in the layout of either format.</summary>
internal readonly record struct ReiserStat(int Mode, uint Links, long Size, uint Uid, uint Gid, uint ModifyTime, uint Blocks) {
  public const int SizeV1 = 32;
  public const int SizeV2 = 44;
  public const int FolderMode = 0x41ED;
  public const int FileMode = 0x81A4;

  public int Kind => this.Mode & 0xF000;
  public bool IsFolder => this.Kind == 0x4000;

  public static ReiserStat Parse(ReadOnlySpan<byte> body) {
    var mode = BinaryPrimitives.ReadUInt16LittleEndian(body);
    return body.Length == SizeV1
      ? new(mode, BinaryPrimitives.ReadUInt16LittleEndian(body[2..]), BinaryPrimitives.ReadUInt32LittleEndian(body[8..]),
        BinaryPrimitives.ReadUInt16LittleEndian(body[4..]), BinaryPrimitives.ReadUInt16LittleEndian(body[6..]),
        BinaryPrimitives.ReadUInt32LittleEndian(body[16..]), BinaryPrimitives.ReadUInt32LittleEndian(body[24..]))
      : new(mode, BinaryPrimitives.ReadUInt32LittleEndian(body[4..]), BinaryPrimitives.ReadInt64LittleEndian(body[8..]),
        BinaryPrimitives.ReadUInt32LittleEndian(body[16..]), BinaryPrimitives.ReadUInt32LittleEndian(body[20..]),
        BinaryPrimitives.ReadUInt32LittleEndian(body[28..]), BinaryPrimitives.ReadUInt32LittleEndian(body[36..]));
  }

  /// <summary>Changes what an edit changes, and leaves the rest of the record as it is.</summary>
  public static void Update(Span<byte> body, uint links, long size, uint blocks, uint time) {
    if (body.Length == SizeV1) {
      BinaryPrimitives.WriteUInt16LittleEndian(body[2..], checked((ushort)links));
      BinaryPrimitives.WriteUInt32LittleEndian(body[8..], checked((uint)size));
      BinaryPrimitives.WriteUInt32LittleEndian(body[16..], time);
      BinaryPrimitives.WriteUInt32LittleEndian(body[20..], time);
      BinaryPrimitives.WriteUInt32LittleEndian(body[24..], blocks);
    } else {
      BinaryPrimitives.WriteUInt32LittleEndian(body[4..], links);
      BinaryPrimitives.WriteInt64LittleEndian(body[8..], size);
      BinaryPrimitives.WriteUInt32LittleEndian(body[28..], time);
      BinaryPrimitives.WriteUInt32LittleEndian(body[32..], time);
      BinaryPrimitives.WriteUInt32LittleEndian(body[36..], blocks);
    }
  }
}

/// <summary>Offsets and numbers that are the same on every volume.</summary>
internal static class ReiserFsFormat {
  public const int SuperblockOffset = 64 * 1024;
  public const int SuperblockSizeV1 = 76;
  public const int SuperblockSizeV2 = 204;
  public const int NodeHeadSize = 24;
  public const int ItemHeadSize = 24;
  public const int ChildSize = 8;
  public const int EntryHeadSize = 16;
  public const int MaxNameLength = 255;
  /// <summary>A volume whose tree is one leaf has the height 2.</summary>
  public const int MaxTreeHeight = 6;

  public const uint RootDirId = 1;
  public const uint RootObjectId = 2;
  /// <summary>Marks files that were deleted while still open, or are being cut; their items name the folder part of the key.</summary>
  public const uint SavedLinkDirId = 0xFFFFFFFF;
  /// <summary>With <see cref="RootDirId"/>, the object that owns the bad blocks given to <c>mkreiserfs -B</c>.</summary>
  public const uint BadBlocksObjectId = 0xFFFFFFFF;
  /// <summary>The folder Linux keeps extended attributes in, and does not show.</summary>
  public const string AttributeFolder = ".reiserfs_priv";

  public const ushort EntryVisible = 4;

  // ── hashes of names ─────────────────────────────────────────────────────

  public const uint TeaHash = 1;
  public const uint RupasovHash = 2;
  public const uint R5Hash = 3;

  /// <summary>Where a name belongs in its folder. The seven bits below are for names with the same hash.</summary>
  public static uint HashOf(ReadOnlySpan<byte> name, uint function) {
    var hash = (function switch { TeaHash => Tea(name), RupasovHash => Rupasov(name), _ => R5(name) }) & 0x7FFFFF80;
    return hash == 0 ? 128 : hash;
  }

  // Each of the three takes the bytes of a name as signed.
  private static uint R5(ReadOnlySpan<byte> name) {
    var hash = 0;
    foreach (sbyte c in name) hash = unchecked((hash + (c << 4) + (c >> 4)) * 11);
    return unchecked((uint)hash);
  }

  /// <summary>The name as a decimal number, and the sum of the places from 40 up to 255 that it does not reach.</summary>
  private static uint Rupasov(ReadOnlySpan<byte> name) {
    var hash = 0;
    foreach (sbyte c in name) hash = unchecked(hash * 10 + (c - '0'));
    for (var i = Math.Max(name.Length, 40); i < 256; ++i) hash = unchecked(hash + i);
    return unchecked((uint)hash << 7);
  }

  /// <summary>The block cipher TEA with the name as its key (Davies-Meyer): 6 rounds for each 16 bytes, 10 for the rest.</summary>
  private static uint Tea(ReadOnlySpan<byte> name) {
    uint h0 = 0x9464A485, h1 = 0x542E1A94;
    var pad = (uint)name.Length * 0x01010101;
    Span<uint> key = stackalloc uint[4];
    for (; name.Length >= 16; name = name[16..]) {
      for (var i = 0; i < 4; ++i) key[i] = Word(name[(i * 4)..]);
      Mix(key, 6, ref h0, ref h1);
    }

    key.Fill(pad);
    var whole = name.Length / 4;
    for (var i = 0; i < whole; ++i) key[i] = Word(name[(i * 4)..]);
    foreach (var c in name[(whole * 4)..]) key[whole] = key[whole] << 8 | Extend(c);
    Mix(key, 10, ref h0, ref h1);
    return h0 ^ h1;

    static uint Word(ReadOnlySpan<byte> bytes)
      => Extend(bytes[0]) | Extend(bytes[1]) << 8 | Extend(bytes[2]) << 16 | Extend(bytes[3]) << 24;

    static uint Extend(byte value) => unchecked((uint)(sbyte)value);

    static void Mix(ReadOnlySpan<uint> key, int rounds, ref uint h0, ref uint h1) {
      unchecked {
        uint sum = 0, b0 = h0, b1 = h1;
        for (var i = 0; i < rounds; ++i) {
          sum += 0x9E3779B9;
          b0 += ((b1 << 4) + key[0]) ^ (b1 + sum) ^ ((b1 >> 5) + key[1]);
          b1 += ((b0 << 4) + key[2]) ^ (b0 + sum) ^ ((b0 >> 5) + key[3]);
        }
        h0 += b0;
        h1 += b1;
      }
    }
  }

  // ── names ───────────────────────────────────────────────────────────────

  private static readonly UTF8Encoding Strict = new(false, throwOnInvalidBytes: true);

  /// <summary>The volume does not say how its names are encoded: UTF-8 if they are valid as that, else one character for each byte.</summary>
  public static string DecodeName(ReadOnlySpan<byte> name) {
    try {
      return Strict.GetString(name);
    } catch (DecoderFallbackException) {
      return Encoding.Latin1.GetString(name);
    }
  }
}
