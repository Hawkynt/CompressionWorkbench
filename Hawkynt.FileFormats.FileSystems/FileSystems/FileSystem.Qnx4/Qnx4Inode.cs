using System.Buffers.Binary;
using static FileSystem.Qnx4.Qnx4Layout;

namespace FileSystem.Qnx4;

internal enum Qnx4Kind { Unknown = 0, Pipe = 1, CharacterDevice = 2, Folder = 4, BlockDevice = 6, File = 8, Link = 10, Socket = 12 }

/// <summary>Blocks that lie one behind the other, counted from 0.</summary>
internal readonly record struct Qnx4Run(uint Block, uint Count) {
  public uint End => this.Block + this.Count;
}

/// <summary>An inode record and its place on the volume, which is also its identity.</summary>
internal sealed class Qnx4Inode(long at, byte[] bytes) {
  public long At { get; set; } = at;
  public byte[] Bytes { get; } = bytes;

  public uint Size { get => this.Get32(InSize); set => this.Set32(InSize, value); }
  public uint ExtentBlock { get => this.Get32(InXblk); set => this.Set32(InXblk, value); }
  public ushort Extents { get => this.Get16(InNumExtents); set => this.Set16(InNumExtents, value); }
  public ushort Mode { get => this.Get16(InMode); set => this.Set16(InMode, value); }
  public ushort Owner => this.Get16(InUid);
  public ushort Group => this.Get16(InGid);
  public ushort Names { get => this.Get16(InNlink); set => this.Set16(InNlink, value); }
  public byte Status { get => this.Bytes[InStatus]; set => this.Bytes[InStatus] = value; }
  public uint CreateTime => this.Get32(InFtime);
  public uint ModifyTime => this.Get32(InMtime);
  public uint AccessTime => this.Get32(InAtime);
  public uint ChangeTime => this.Get32(InCtime);
  public Qnx4Kind Kind => (Qnx4Kind)(this.Mode >> 12);

  /// <summary>The numbers of the first extent as they are on disk.</summary>
  public (uint Number, uint Count) FirstExtent {
    get => (this.Get32(InExtentBlock), this.Get32(InExtentSize));
    set {
      this.Set32(InExtentBlock, value.Number);
      this.Set32(InExtentSize, value.Count);
    }
  }

  public static Qnx4Inode Create(ushort mode, byte status, uint time) {
    var inode = new Qnx4Inode(-1, new byte[InodeSize]) { Mode = mode, Status = status, Names = 1 };
    inode.Set32(InFtime, time);
    inode.Set32(InAtime, time);
    inode.Touch(time, content: true);
    return inode;
  }

  public void Touch(uint time, bool content) {
    if (content) this.Set32(InMtime, time);
    this.Set32(InCtime, time);
  }

  private ushort Get16(int at) => BinaryPrimitives.ReadUInt16LittleEndian(this.Bytes.AsSpan(at));
  private uint Get32(int at) => BinaryPrimitives.ReadUInt32LittleEndian(this.Bytes.AsSpan(at));
  private void Set16(int at, ushort value) => BinaryPrimitives.WriteUInt16LittleEndian(this.Bytes.AsSpan(at), value);
  private void Set32(int at, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(this.Bytes.AsSpan(at), value);
}

/// <summary>Reads and writes the extents of a file: one in its inode, the others in a chain of extent blocks.</summary>
internal static class Qnx4Extents {
  /// <param name="inode">The inode of the file.</param>
  /// <param name="blocks">How many blocks can be read; what names one behind them is damaged.</param>
  /// <param name="read">Reads bytes of the volume.</param>
  public static (List<Qnx4Run> Runs, List<uint> Chain, string? Problem) Read(Qnx4Inode inode, uint blocks, Func<long, int, byte[]> read) {
    var runs = new List<Qnx4Run>();
    var chain = new List<uint>();
    if (inode.Extents == 0) return (runs, chain, null);

    string? Take(uint number, uint count) {
      if (count == 0) return "an extent has no blocks";
      if (number <= SuperBlock + 1 || number - 1 >= blocks || count > blocks - (number - 1)) return $"block {number} with {count} blocks lies outside the volume";
      runs.Add(new Qnx4Run(number - 1, count));
      return null;
    }

    var first = inode.FirstExtent;
    if (Take(first.Number, first.Count) is { } wrong) return (runs, chain, wrong);
    var seen = new HashSet<uint>();
    for (var (number, previous, left) = (inode.ExtentBlock, 0u, inode.Extents - 1); left > 0;) {
      if (number <= SuperBlock + 1 || number - 1 >= blocks) return (runs, chain, $"extent block {number} lies outside the volume");
      if (!seen.Add(number)) return (runs, chain, "its extent blocks form a circle");
      var block = read(ByteOffsetOf(number), BlockSize);
      uint At(int at) => BinaryPrimitives.ReadUInt32LittleEndian(block.AsSpan(at));
      if (!block.AsSpan(XSignature, 7).SequenceEqual(ExtentSignature[..7])) return (runs, chain, $"block {number} is no extent block");
      chain.Add(number - 1);
      var count = block[XCount];
      if (count is 0 or > ExtentsPerBlock || count > left) return (runs, chain, $"extent block {number} has {count} extents, where {left} are left");
      if (At(XPrevious) != previous) return (runs, chain, $"extent block {number} does not follow the one before");
      if (previous == 0 && (At(XFirstExtent), At(XFirstExtent + 4)) != first) return (runs, chain, $"extent block {number} belongs to another file");
      var sum = 0L;
      for (var i = 0; i < count; ++i) {
        var at = XExtents + i * 8;
        if (Take(At(at), At(at + 4)) is { } problem) return (runs, chain, problem);
        sum += At(at + 4);
      }
      if (sum != At(XBlocks)) return (runs, chain, $"extent block {number} counts {At(XBlocks)} blocks, its extents have {sum}");
      left -= count;
      (previous, number) = (number, At(XNext));
    }
    return (runs, chain, null);
  }

  /// <summary>How many extent blocks a file of that many extents needs.</summary>
  public static int ChainLength(int runs) => runs <= 1 ? 0 : (runs - 2) / ExtentsPerBlock + 1;

  /// <summary>Joins runs that follow each other on the volume too.</summary>
  public static List<Qnx4Run> Joined(IEnumerable<Qnx4Run> runs) {
    var result = new List<Qnx4Run>();
    foreach (var run in runs)
      if (result is [.., var last] && last.End == run.Block) result[^1] = last with { Count = last.Count + run.Count };
      else result.Add(run);
    return result;
  }

  /// <summary>Puts extents into an inode and its extent blocks. The inode itself is not written.</summary>
  /// <param name="inode">The inode of the file.</param>
  /// <param name="runs">The extents, joined.</param>
  /// <param name="chain">At least <see cref="ChainLength"/> extent blocks; further ones are not used.</param>
  /// <param name="write">Writes bytes of the volume.</param>
  public static void Write(Qnx4Inode inode, IReadOnlyList<Qnx4Run> runs, IReadOnlyList<uint> chain, Action<long, byte[]> write) {
    if (runs.Count > ushort.MaxValue) throw new IOException("QNX4: the free space lies in too many pieces for this file.");
    var first = inode.FirstExtent = runs.Count == 0 ? (0, 0) : (ExtentValueFor(runs[0].Block), runs[0].Count);
    inode.Extents = (ushort)runs.Count;
    var needed = ChainLength(runs.Count);
    inode.ExtentBlock = needed == 0 ? 0 : ExtentValueFor(chain[0]);
    for (var i = 0; i < needed; ++i) {
      var block = new byte[BlockSize];
      void Put(int at, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(block.AsSpan(at), value);
      if (i + 1 < needed) Put(XNext, ExtentValueFor(chain[i + 1]));
      if (i > 0) Put(XPrevious, ExtentValueFor(chain[i - 1]));
      var start = 1 + i * ExtentsPerBlock;
      var count = Math.Min(ExtentsPerBlock, runs.Count - start);
      block[XCount] = (byte)count;
      var sum = 0u;
      for (var k = 0; k < count; ++k) {
        var run = runs[start + k];
        Put(XExtents + k * 8, ExtentValueFor(run.Block));
        Put(XExtents + k * 8 + 4, run.Count);
        sum += run.Count;
      }
      Put(XBlocks, sum);
      ExtentSignature.CopyTo(block.AsSpan(XSignature));
      if (i == 0) {
        Put(XFirstExtent, first.Number);
        Put(XFirstExtent + 4, first.Count);
      }
      write((long)chain[i] * BlockSize, block);
    }
  }
}
