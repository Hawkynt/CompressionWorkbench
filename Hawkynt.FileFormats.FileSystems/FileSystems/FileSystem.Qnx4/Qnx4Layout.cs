#pragma warning disable CS1591
namespace FileSystem.Qnx4;

/// <summary>
/// Where the fields of a QNX4 volume are, and how its block numbers are counted. The layout and
/// its evidence are in <c>docs/QNX4-ON-DISK.md</c>.
/// </summary>
/// <remarks>
/// Numbers of blocks on disk count from 1. In this code a block counts from 0, as the image does;
/// <see cref="ExtentValueFor"/> gives the number to store.
/// </remarks>
internal static class Qnx4Layout {

  internal const int BlockSize = 512;
  internal const int InodeSize = 64;
  internal const int InodesPerBlock = BlockSize / InodeSize;   // 8

  /// <summary>The block holding the four inode entries that describe the volume.</summary>
  internal const uint SuperBlock = 1;

  /// <summary>The name the driver insists on finding in the root directory.</summary>
  internal const string BitmapName = ".bitmap";

  internal const string InodesName = ".inodes";

  // ── inode entry field offsets ──────────────────────────────────────────
  internal const int InName = 0x00;
  internal const int NameBytes = 16;
  internal const int InSize = 0x10;
  internal const int InExtentBlock = 0x14;
  internal const int InExtentSize = 0x18;
  internal const int InXblk = 0x1C;
  internal const int InFtime = 0x20;
  internal const int InMtime = 0x24;
  internal const int InAtime = 0x28;
  internal const int InCtime = 0x2C;
  internal const int InNumExtents = 0x30;
  internal const int InMode = 0x32;
  internal const int InUid = 0x34;
  internal const int InGid = 0x36;
  internal const int InNlink = 0x38;
  internal const int InType = 0x3E;
  internal const int InStatus = 0x3F;

  // ── link record ────────────────────────────────────────────────────────
  internal const int LinkNameBytes = 48;
  internal const int LinkBlock = 0x30;
  internal const int LinkIndex = 0x34;
  internal const int LinkLongName = 0x35;
  internal const int LinkHiddenStatus = 0x36;

  // ── extent block ───────────────────────────────────────────────────────
  internal const int ExtentsPerBlock = 60;
  internal const int XNext = 0;
  internal const int XPrevious = 4;
  internal const int XCount = 8;
  internal const int XBlocks = 12;
  internal const int XExtents = 16;
  internal const int XSignature = 496;
  internal const int XFirstExtent = 504;
  internal static ReadOnlySpan<byte> ExtentSignature => "IamXblk\0"u8;

  // ── .longfilenames ─────────────────────────────────────────────────────
  internal const string LongNamesName = ".longfilenames";
  internal const int LongNameIndex = 4;
  internal const int LongNameStatus = 5;
  internal const int LongNameAt = 6;
  internal const int LongNameBytes = BlockSize - LongNameAt - 1;
  internal const int LongNamePrefix = 38;

  /// <summary>Bytes 0 to 19 of <c>.inodes</c>: its mark, and the 16 blocks it is made with.</summary>
  internal static ReadOnlySpan<byte> InodeFileMark => "IamTHE.inodeFILE\0\0\x10\0"u8;

  /// <summary>What stands in the record <c>.</c> of every folder, its name included, for the blocks it is made with.</summary>
  internal static byte[] SelfName(uint blocks) => [.. ".\0I\x03QNX\0"u8, (byte)Math.Min(blocks, byte.MaxValue)];

  internal const string BootName = ".boot";
  internal const string AlternateBootName = ".altboot";
  internal const string LostFoundName = "lost+found";

  // ── status bits ────────────────────────────────────────────────────────
  internal const byte FileUsed = 0x01;
  internal const byte FileModified = 0x02;
  internal const byte FileBusy = 0x04;
  internal const byte FileLink = 0x08;
  internal const byte FileInode = 0x10;
  internal const byte FileClean = 0x20;

  internal const ushort FileMode = 0x81A4;
  internal const ushort FolderMode = 0x41ED;

  /// <summary>Where a record of the superblock is, and every other one that a link record names.</summary>
  internal static long RecordAt(uint blockNumber, int index) => ByteOffsetOf(blockNumber) + index * InodeSize;

  internal const long RootAt = SuperBlock * BlockSize;
  internal const long InodeFileAt = RootAt + InodeSize;
  internal const int LostFoundIndex = 4;

  /// <summary>What is left of a removed name. QNX takes a record of nothing but zeros for the end of the folder.</summary>
  internal static byte[] RemovedRecord() => [(byte)'x', .. new byte[InodeSize - 1]];

  /// <summary>
  /// What an extent's block number becomes on disk. QNX4 counts these from
  /// one, so the block a value names sits one lower.
  /// </summary>
  internal static long ByteOffsetOf(uint extentBlock) => (extentBlock - 1L) * BlockSize;

  /// <summary>What to store in an extent for a given block on disk.</summary>
  internal static uint ExtentValueFor(long deviceBlock) => (uint)(deviceBlock + 1);
}
