using System.Buffers.Binary;
using System.Numerics;
using System.Text;

namespace FileSystem.SysV;

/// <summary>The systems whose volumes share their inodes, folders and pointers.</summary>
internal enum S5Family { SystemV, Xenix, Coherent, V7 }

/// <summary>In which order the bytes of a number lie.</summary>
internal enum S5Order {
  Little,
  Big,

  /// <summary>As the PDP-11 has it: the upper 16 bits first, each half little-endian.</summary>
  Pdp,
}

/// <summary>Where the fields of the superblock are.</summary>
internal enum S5Layout {
  /// <summary>System V with fields one behind the other, as on PC/IX.</summary>
  Packed,

  /// <summary>System V with fields of 32 bits at multiples of four, as on every System V for the 386.</summary>
  Aligned,

  /// <summary>Xenix.</summary>
  Xenix,

  /// <summary>Coherent.</summary>
  Coherent,

  /// <summary>Seventh Edition, which System V comes from.</summary>
  V7,
}

/// <summary>The places of the fields in a superblock, as <c>docs/SYSV-ON-DISK.md</c> lists them. Without a magic number its place is 0.</summary>
internal sealed record S5Fields(int At, int Length, int Size, int FreeCount, int Free, int FreeSlots, int ChunkNumbers,
    int InodeCount, int Inodes, int Time, int FreeBlocks, int FreeInodes, int Label, int Magic) {
  /// <summary>Numbers of free inodes a superblock has room for.</summary>
  public const int InodeSlots = 100;

  public static S5Fields Of(S5Layout layout) => layout switch {
    S5Layout.Packed => new(512, 512, 2, 6, 8, 50, 2, 208, 210, 414, 426, 430, 432, 504),
    S5Layout.Aligned => new(512, 512, 4, 8, 12, 50, 4, 212, 216, 420, 432, 436, 440, 504),
    S5Layout.Coherent => new(512, 512, 2, 6, 8, 64, 2, 264, 266, 470, 474, 478, 484, 0),
    S5Layout.V7 => new(512, 512, 2, 6, 8, 50, 2, 208, 210, 414, 418, 422, 428, 0),
    _ => new(1024, 1024, 2, 6, 8, 100, 2, 408, 410, 614, 618, 622, 632, 1016),
  };
}

/// <summary>Shape of a volume, and where it lies in its image.</summary>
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
  public required S5Order Order { get; init; }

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
  public S5Family Family => this.Layout switch {
    S5Layout.Xenix => S5Family.Xenix,
    S5Layout.Coherent => S5Family.Coherent,
    S5Layout.V7 => S5Family.V7,
    _ => S5Family.SystemV,
  };

  public string Name => NameOf(this.Family);

  /// <summary>Whether <c>s_tfree</c> can be believed. The Seventh Edition never changes it.</summary>
  public bool CountsFreeBlocks => this.Layout != S5Layout.V7;

  /// <summary>Whether inodes count their names, which those of earlier versions of this library on Coherent do not.</summary>
  public bool CountsNames => !(this.IsLegacy && this.Layout == S5Layout.Coherent);

  /// <summary>Bytes of a number in a pointer block. Earlier versions of this library wrote 3 on Coherent, where everybody else has 4.</summary>
  public int PointerSize => this.IsLegacy && this.Layout == S5Layout.Coherent ? 3 : 4;
  public long InodeTable => this.Start + (long)FirstInodeBlock * this.BlockSize;
  public uint InodeCount => (uint)Math.Min(ushort.MaxValue, (this.FirstDataBlock - FirstInodeBlock) * (long)(this.BlockSize / InodeSize));
  public int PointersPerBlock => this.BlockSize / this.PointerSize;
  public long End => this.Start + this.BlockCount * this.BlockSize;
  public long FirstDataByte => this.OffsetOf(this.FirstDataBlock);

  public long OffsetOf(long block) => this.Start + block * this.BlockSize;
  public long InodeOffset(uint number) => this.InodeTable + (number - 1L) * InodeSize;

  public ushort Read16(ReadOnlySpan<byte> bytes) => Read16(this.Order, bytes);
  public uint Read32(ReadOnlySpan<byte> bytes) => Read32(this.Order, bytes);

  public uint Read24(ReadOnlySpan<byte> bytes) => this.Order switch {
    S5Order.Big => (uint)(bytes[0] << 16 | bytes[1] << 8 | bytes[2]),
    S5Order.Pdp => (uint)(bytes[0] << 16 | bytes[2] << 8 | bytes[1]),
    _ => (uint)(bytes[2] << 16 | bytes[1] << 8 | bytes[0]),
  };

  /// <summary>Reads a number of a pointer block.</summary>
  public uint ReadPointer(ReadOnlySpan<byte> bytes) => this.PointerSize == 3 ? this.Read24(bytes) : this.Read32(bytes);

  private static ushort Read16(S5Order order, ReadOnlySpan<byte> bytes)
    => order == S5Order.Big ? BinaryPrimitives.ReadUInt16BigEndian(bytes) : BinaryPrimitives.ReadUInt16LittleEndian(bytes);

  private static uint Read32(S5Order order, ReadOnlySpan<byte> bytes) => order switch {
    S5Order.Big => BinaryPrimitives.ReadUInt32BigEndian(bytes),
    S5Order.Pdp => BitOperations.RotateLeft(BinaryPrimitives.ReadUInt32LittleEndian(bytes), 16),
    _ => BinaryPrimitives.ReadUInt32LittleEndian(bytes),
  };

  public void Write16(Span<byte> bytes, ushort value) {
    if (this.Order == S5Order.Big) BinaryPrimitives.WriteUInt16BigEndian(bytes, value);
    else BinaryPrimitives.WriteUInt16LittleEndian(bytes, value);
  }

  public void Write32(Span<byte> bytes, uint value) {
    if (this.Order == S5Order.Big) BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
    else BinaryPrimitives.WriteUInt32LittleEndian(bytes, this.Order == S5Order.Pdp ? BitOperations.RotateLeft(value, 16) : value);
  }

  public void Write24(Span<byte> bytes, uint value) {
    var (high, middle, low) = ((byte)(value >> 16), (byte)(value >> 8), (byte)value);
    (bytes[0], bytes[1], bytes[2]) = this.Order switch {
      S5Order.Big => (high, middle, low),
      S5Order.Pdp => (high, low, middle),
      _ => (low, middle, high),
    };
  }

  /// <summary>Finds the volume in an image.</summary>
  /// <exception cref="InvalidDataException">There is none, or its superblock makes no sense.</exception>
  /// <exception cref="NotSupportedException">It is of a kind that is not known well enough.</exception>
  public static S5Geometry Parse(Stream image, S5Family family) {
    ArgumentNullException.ThrowIfNull(image);
    if (family is S5Family.Coherent or S5Family.V7) return ParseWithoutMagic(image, family);
    var xenix = family == S5Family.Xenix;
    var bytes = new byte[2048];
    foreach (var start in xenix ? Starts.AsSpan(0, 1) : Starts) {
      if (image.Length < start + bytes.Length) break;
      image.Position = start;
      image.ReadExactly(bytes);
      var magic = bytes.AsSpan(xenix ? 1024 + 1016 : 512 + 504);
      foreach (var order in (ReadOnlySpan<S5Order>)[S5Order.Little, S5Order.Big])
        if (Read32(order, magic) == (xenix ? XenixMagic : SystemVMagic)) return Parse(bytes, image.Length, start, xenix, order);
    }
    throw new InvalidDataException(xenix ? "Xenix: there is no Xenix volume in the image." : "SysV: there is no System V volume in the image.");
  }

  // ── Coherent and the Seventh Edition ────────────────────────────────────

  /// <summary>Finds a volume that has no magic number by what its superblock and its root folder say.</summary>
  private static S5Geometry ParseWithoutMagic(Stream image, S5Family family) {
    var bytes = new byte[FirstInodeBlock * 512 + RootInode * InodeSize];
    if (image.Length < bytes.Length) throw new InvalidDataException($"{NameOf(family)}: the image is too small for a volume.");
    image.Position = 0;
    image.ReadExactly(bytes);
    if (family == S5Family.Coherent) return ParseWithoutMagic(bytes, image.Length, family, S5Order.Pdp, out var wrong) ?? throw new InvalidDataException(wrong);

    // The port to the 8086 has its numbers little-endian. Small ones may make sense in both
    // orders, so that one in which the volume fits into the image is preferred.
    var pdp = ParseWithoutMagic(bytes, image.Length, family, S5Order.Pdp, out var reason);
    if (pdp is { Damage: null }) return pdp;
    return ParseWithoutMagic(bytes, image.Length, family, S5Order.Little, out _) is { } little && (pdp == null || little.Damage == null) ? little
      : pdp ?? throw new InvalidDataException(reason);
  }

  private static S5Geometry? ParseWithoutMagic(byte[] bytes, long imageLength, S5Family family, S5Order order, out string? reason) {
    var (name, fields) = (NameOf(family), S5Fields.Of(family == S5Family.Coherent ? S5Layout.Coherent : S5Layout.V7));
    var superblock = bytes.AsSpan(fields.At, fields.Length);
    // Until 2026 this library wrote a second superblock over the boot block, and no time into either.
    var legacy = family == S5Family.Coherent && bytes.AsSpan(fields.Label, 12).SequenceEqual(CoherentLabel) && Read32(order, superblock[fields.Time..]) == 0;
    var room = Math.Min(imageLength / 512, MaxBlocks);
    var (first, blocks) = (Read16(order, superblock), legacy ? room : Read32(order, superblock[fields.Size..]));
    var (listed, inodes) = (Read16(order, superblock[fields.FreeCount..]), Read16(order, superblock[fields.InodeCount..]));
    var root = bytes.AsSpan((int)FirstInodeBlock * 512 + InodeSize, InodeSize);
    var rootSize = Read32(order, root[8..]);
    reason = blocks is 0 or > MaxBlocks ? $"it has {blocks:N0} blocks"
      : first <= FirstInodeBlock || first >= blocks || first >= room ? $"the first block for files is {first} of {Math.Min(blocks, room):N0}"
      : listed > fields.FreeSlots ? $"it lists {listed} free blocks"
      : inodes > S5Fields.InodeSlots ? $"it lists {inodes} free inodes"
      : Read16(order, root) >> 12 != 4 ? "the root inode is not a folder"
      : rootSize is 0 || rootSize % EntrySize != 0 || rootSize > ushort.MaxValue * EntrySize ? $"the root folder has {rootSize:N0} bytes"
      : null;
    if (reason != null) {
      reason = $"{name}: there is no volume in the image, or its superblock is damaged: {reason}.";
      return null;
    }
    return new S5Geometry {
      Layout = family == S5Family.Coherent ? S5Layout.Coherent : S5Layout.V7,
      Order = order,
      Start = 0,
      BlockSize = 512,
      FirstDataBlock = first,
      BlockCount = blocks,
      IsLegacy = legacy,
      Damage = blocks > room ? $"the image ends after {room:N0} of {blocks:N0} blocks" : null,
    };
  }

  // ── System V and Xenix ──────────────────────────────────────────────────

  private static S5Geometry Parse(byte[] bytes, long imageLength, long start, bool xenix, S5Order order) {
    var superblock = bytes.AsSpan(xenix ? 1024 : 512, xenix ? 1024 : 512);
    uint U32(ReadOnlySpan<byte> from, int at) => Read32(order, from[at..]);
    ushort U16(ReadOnlySpan<byte> from, int at) => Read16(order, from[at..]);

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
      : superblock.Slice(446, 6).SequenceEqual("v1    "u8) && U32(superblock, 500) == 0 && order == S5Order.Little;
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
      Order = order,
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
    Layout = LayoutOfNew(this.Family),
    Order = this.Order,
    Start = this.Start,
    BlockSize = this.BlockSize,
    FirstDataBlock = this.FirstDataBlock,
    BlockCount = this.BlockCount,
  };

  /// <summary>Where the superblock of a new volume has its fields.</summary>
  public static S5Layout LayoutOfNew(S5Family family) => family switch {
    S5Family.Xenix => S5Layout.Xenix,
    S5Family.Coherent => S5Layout.Coherent,
    S5Family.V7 => S5Layout.V7,
    _ => S5Layout.Aligned,
  };

  /// <summary>What the format is called in messages.</summary>
  public static string NameOf(S5Family family) => family switch {
    S5Family.Xenix => "Xenix",
    S5Family.Coherent => "Coherent",
    S5Family.V7 => "UnixV7",
    _ => "SysV",
  };

  /// <summary>The names Coherent's <c>mkfs</c> gives a volume and its pack. Linux knows a volume by them.</summary>
  public static ReadOnlySpan<byte> CoherentLabel => "nonamenopack"u8;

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
