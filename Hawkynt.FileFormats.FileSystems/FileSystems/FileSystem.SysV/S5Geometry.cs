using System.Buffers.Binary;
using System.Text;

namespace FileSystem.SysV;

/// <summary>Where the fields of the superblock are.</summary>
internal enum S5Layout {
  /// <summary>System V with fields one behind the other, as on PC/IX.</summary>
  Packed,

  /// <summary>System V with fields of 32 bits at multiples of four, as on every System V for the 386.</summary>
  Aligned,

  /// <summary>Xenix.</summary>
  Xenix,
}

/// <summary>The places of the fields in a superblock, as <c>docs/SYSV-ON-DISK.md</c> lists them.</summary>
internal sealed record S5Fields(int At, int Length, int Size, int FreeCount, int Free, int FreeSlots, int ChunkNumbers,
    int InodeCount, int Inodes, int Time, int FreeBlocks, int FreeInodes, int Label, int Magic) {
  /// <summary>Numbers of free inodes a superblock has room for.</summary>
  public const int InodeSlots = 100;

  public static S5Fields Of(S5Layout layout) => layout switch {
    S5Layout.Packed => new(512, 512, 2, 6, 8, 50, 2, 208, 210, 414, 426, 430, 432, 504),
    S5Layout.Aligned => new(512, 512, 4, 8, 12, 50, 4, 212, 216, 420, 432, 436, 440, 504),
    _ => new(1024, 1024, 2, 6, 8, 100, 2, 408, 410, 614, 618, 622, 632, 1016),
  };
}

/// <summary>Shape of a System V or Xenix volume, and where it lies in its image.</summary>
internal sealed class S5Geometry {
  public const uint SystemVMagic = 0xFD187E20;
  public const uint XenixMagic = 0x002B5544;
  public const int InodeSize = 64;
  public const int EntrySize = 16;
  public const int NameLength = 14;
  public const int DirectBlocks = 10;
  public const int PointerSlots = 13;
  public const int PointersAt = 12;
  public const uint FirstInodeBlock = 2;
  public const uint RootInode = 2;

  /// <summary>An inode names blocks in 24 bits.</summary>
  public const long MaxBlocks = 0x1000000;

  /// <summary>Names System V allows for one inode.</summary>
  public const int MaxNames = 1000;

  /// <summary>Seconds until 1980: what is less is no time, which tells the two layouts of System V apart.</summary>
  private const uint Year1980 = 315532800;

  private static readonly int[] Starts = [0, 9 * 1024, 15 * 1024, 18 * 1024];

  public required S5Layout Layout { get; init; }
  public required bool IsBigEndian { get; init; }

  /// <summary>Where in the image the volume starts.</summary>
  public required long Start { get; init; }
  public required int BlockSize { get; init; }
  public required uint FirstDataBlock { get; init; }

  /// <summary>Blocks of the volume. An addition may make it grow.</summary>
  public required long BlockCount { get; set; }

  /// <summary>A volume an earlier version of this library wrote, with a superblock nobody else understands.</summary>
  public bool IsLegacy { get; init; }

  /// <summary>Why the volume is read only, or null.</summary>
  public string? ReadOnly { get; init; }

  /// <summary>What is wrong with the superblock, or null.</summary>
  public string? Damage { get; init; }

  public S5Fields Fields => field ??= S5Fields.Of(this.Layout);
  public string Name => this.Layout == S5Layout.Xenix ? "Xenix" : "SysV";
  public long InodeTable => this.Start + (long)FirstInodeBlock * this.BlockSize;
  public uint InodeCount => (uint)Math.Min(ushort.MaxValue, (this.FirstDataBlock - FirstInodeBlock) * (long)(this.BlockSize / InodeSize));
  public int PointersPerBlock => this.BlockSize / 4;
  public long End => this.Start + this.BlockCount * this.BlockSize;
  public long FirstDataByte => this.OffsetOf(this.FirstDataBlock);

  public long OffsetOf(long block) => this.Start + block * this.BlockSize;
  public long InodeOffset(uint number) => this.InodeTable + (number - 1L) * InodeSize;

  public ushort Read16(ReadOnlySpan<byte> bytes) => this.IsBigEndian ? BinaryPrimitives.ReadUInt16BigEndian(bytes) : BinaryPrimitives.ReadUInt16LittleEndian(bytes);
  public uint Read32(ReadOnlySpan<byte> bytes) => this.IsBigEndian ? BinaryPrimitives.ReadUInt32BigEndian(bytes) : BinaryPrimitives.ReadUInt32LittleEndian(bytes);
  public uint Read24(ReadOnlySpan<byte> bytes) => this.IsBigEndian ? (uint)(bytes[0] << 16 | bytes[1] << 8 | bytes[2]) : (uint)(bytes[2] << 16 | bytes[1] << 8 | bytes[0]);

  public void Write16(Span<byte> bytes, ushort value) {
    if (this.IsBigEndian) BinaryPrimitives.WriteUInt16BigEndian(bytes, value);
    else BinaryPrimitives.WriteUInt16LittleEndian(bytes, value);
  }

  public void Write32(Span<byte> bytes, uint value) {
    if (this.IsBigEndian) BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
    else BinaryPrimitives.WriteUInt32LittleEndian(bytes, value);
  }

  public void Write24(Span<byte> bytes, uint value) {
    (bytes[0], bytes[1], bytes[2]) = this.IsBigEndian
      ? ((byte)(value >> 16), (byte)(value >> 8), (byte)value)
      : ((byte)value, (byte)(value >> 8), (byte)(value >> 16));
  }

  /// <summary>Finds the volume in an image.</summary>
  /// <exception cref="InvalidDataException">There is none, or its superblock makes no sense.</exception>
  /// <exception cref="NotSupportedException">It is of a kind that is not known well enough.</exception>
  public static S5Geometry Parse(Stream image, bool xenix) {
    ArgumentNullException.ThrowIfNull(image);
    var bytes = new byte[2048];
    foreach (var start in xenix ? Starts.AsSpan(0, 1) : Starts) {
      if (image.Length < start + bytes.Length) break;
      image.Position = start;
      image.ReadExactly(bytes);
      var magicAt = xenix ? 1024 + 1016 : 512 + 504;
      var magic = xenix ? XenixMagic : SystemVMagic;
      if (BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(magicAt)) == magic) return Parse(bytes, image.Length, start, xenix, isBigEndian: false);
      if (BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(magicAt)) == magic) return Parse(bytes, image.Length, start, xenix, isBigEndian: true);
    }
    throw new InvalidDataException(xenix ? "Xenix: there is no Xenix volume in the image." : "SysV: there is no System V volume in the image.");
  }

  private static S5Geometry Parse(byte[] bytes, long imageLength, long start, bool xenix, bool isBigEndian) {
    var superblock = bytes.AsSpan(xenix ? 1024 : 512, xenix ? 1024 : 512);
    uint U32(ReadOnlySpan<byte> from, int at) => isBigEndian ? BinaryPrimitives.ReadUInt32BigEndian(from[at..]) : BinaryPrimitives.ReadUInt32LittleEndian(from[at..]);
    ushort U16(ReadOnlySpan<byte> from, int at) => isBigEndian ? BinaryPrimitives.ReadUInt16BigEndian(from[at..]) : BinaryPrimitives.ReadUInt16LittleEndian(from[at..]);

    var name = xenix ? "Xenix" : "SysV";
    var type = U32(superblock, S5Fields.Of(xenix ? S5Layout.Xenix : S5Layout.Aligned).Magic + 4);
    var hasLongNames = !xenix && type is 0x10 or 0x20 or 0x30;
    if (hasLongNames) type >>= 4;
    if (type is < 1 or > 3) throw new InvalidDataException($"{name}: the superblock names an unknown block size ({type}).");
    if (xenix && type != 2) throw new NotSupportedException($"Xenix: volumes with blocks of {256 << (int)type} bytes are not supported.");
    var blockSize = 256 << (int)type;
    var room = (imageLength - start) / blockSize;
    var first = U16(superblock, 0);
    if (first <= FirstInodeBlock || first >= room) throw new InvalidDataException($"{name}: the superblock is damaged: the first block for files is {first} of {room}.");

    var layout = xenix ? S5Layout.Xenix : U32(superblock, 420) >= Year1980 ? S5Layout.Aligned : S5Layout.Packed;
    bool Fits(S5Layout candidate, ReadOnlySpan<byte> from) => U32(from, S5Fields.Of(candidate).Size) is var size && size > first && size <= MaxBlocks;
    var legacy = xenix
      ? U32(superblock, 614) == 0 && U32(superblock, 618) == 0 && superblock[644] == 0
      : superblock.Slice(446, 6).SequenceEqual("v1    "u8) && U32(superblock, 500) == 0 && !isBigEndian;
    // A time that was damaged must not turn one layout into the other.
    if (!xenix && !legacy && !Fits(layout, superblock)) {
      var other = layout == S5Layout.Aligned ? S5Layout.Packed : S5Layout.Aligned;
      if (Fits(other, superblock) && U32(superblock, S5Fields.Of(other).Size) <= room) layout = other;
    }

    long blocks = U32(superblock, S5Fields.Of(layout).Size);
    string? damage = null;
    if (legacy) {
      blocks = Math.Min(room, MaxBlocks);
    } else if (!Fits(layout, superblock)) {
      damage = $"the superblock says it has {blocks:N0} blocks";
      blocks = Math.Min(room, MaxBlocks);
    } else if (blocks > room) {
      damage = $"the image ends after {room:N0} of {blocks:N0} blocks";
    }

    return new S5Geometry {
      Layout = layout,
      IsBigEndian = isBigEndian,
      Start = start,
      BlockSize = blockSize,
      FirstDataBlock = first,
      BlockCount = blocks,
      IsLegacy = legacy,
      Damage = damage,
      ReadOnly = !legacy && !xenix && U16(superblock, S5Fields.Of(layout).FreeCount) == ushort.MaxValue ? "it keeps its free blocks in a way that is not known"
        : hasLongNames ? "it has long names, whose form is not known" : null,
    };
  }

  /// <summary>The shape a volume of an earlier version has once it is changed.</summary>
  public S5Geometry Converted() => !this.IsLegacy ? this : new() {
    Layout = this.Layout == S5Layout.Xenix ? S5Layout.Xenix : S5Layout.Aligned,
    IsBigEndian = this.IsBigEndian,
    Start = this.Start,
    BlockSize = this.BlockSize,
    FirstDataBlock = this.FirstDataBlock,
    BlockCount = this.BlockCount,
  };

  /// <summary>The state of a volume that was unmounted at a time.</summary>
  public static uint CleanState(S5Layout layout, uint time) => layout == S5Layout.Aligned ? 0x7C269D38 - time : 0xCB096F43;

  /// <summary>A volume name as the superblock holds it.</summary>
  public static byte[] LabelBytes(string label) {
    var field = new byte[6];
    field.AsSpan().Fill((byte)' ');
    var text = Encoding.ASCII.GetBytes(label);
    text.AsSpan(0, Math.Min(text.Length, field.Length)).CopyTo(field);
    return field;
  }
}
