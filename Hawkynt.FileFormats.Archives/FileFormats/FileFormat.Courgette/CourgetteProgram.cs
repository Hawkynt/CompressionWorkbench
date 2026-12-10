using System.Buffers.Binary;

namespace FileFormat.Courgette;

/// <summary>Executable kinds as Courgette numbers them in a patch.</summary>
internal enum CourgetteExecutableType : uint {
  Unknown = 0,
  Win32X86 = 1,
  Elf32X86 = 2,
  Win32X64 = 4,
}

/// <summary>An address referred to by abs32 or rel32 references, with its index in the address table.</summary>
internal sealed class CourgetteLabel(uint rva) {
  public const int NoIndex = -1;
  public uint Rva { get; } = rva;
  public int Index { get; set; } = NoIndex;
  public int Count { get; set; }
}

/// <summary>
/// The sorted, de-duplicated label list for one reference kind. Converted from Chromium's
/// <c>courgette/label_manager.cc</c> (BSD-3-Clause); only the default index assignment the
/// patch-applying side uses is carried over.
/// </summary>
internal sealed class CourgetteLabelManager {
  private readonly List<CourgetteLabel> labels = [];

  public IReadOnlyList<CourgetteLabel> Labels => this.labels;

  /// <summary>Builds one label per distinct target RVA, counting repeats, in RVA order.</summary>
  public void Read(IEnumerable<uint> targetRvas) {
    var rvas = targetRvas.ToArray();
    Array.Sort(rvas);
    for (var i = 0; i < rvas.Length;) {
      var j = i + 1;
      while (j < rvas.Length && rvas[j] == rvas[i])
        ++j;
      this.labels.Add(new(rvas[i]) { Count = j - i });
      i = j;
    }
  }

  public CourgetteLabel? Find(uint rva) {
    int lo = 0, hi = this.labels.Count;
    while (lo < hi) {
      var mid = (lo + hi) >>> 1;
      if (this.labels[mid].Rva < rva)
        lo = mid + 1;
      else
        hi = mid;
    }
    return lo < this.labels.Count && this.labels[lo].Rva == rva ? this.labels[lo] : null;
  }

  public void DefaultAssignIndexes() {
    var index = 0;
    foreach (var label in this.labels)
      label.Index = index++;
  }

  public static int GetLabelIndexBound(IReadOnlyList<CourgetteLabel> labels) {
    var max = -1;
    foreach (var label in labels)
      if (label.Index != CourgetteLabel.NoIndex)
        max = Math.Max(max, label.Index);
    return max + 1;
  }
}

/// <summary>Receives the instruction stream a disassembler generates.</summary>
internal interface ICourgetteInstructionReceptor {
  bool EmitPeRelocs();
  bool EmitElfRelocation();
  bool EmitOrigin(uint rva);
  bool EmitMultipleBytes(ReadOnlySpan<byte> bytes);
  bool EmitSingleByte(byte value);
  bool EmitRel32(CourgetteLabel label);
  bool EmitAbs32(CourgetteLabel label);
  bool EmitAbs64(CourgetteLabel label);
}

/// <summary>The labels of one executable (Chromium's <c>AssemblyProgram</c>, apply-side subset).</summary>
internal sealed class CourgetteAssemblyProgram(CourgetteExecutableType kind, ulong imageBase) {
  public CourgetteExecutableType Kind { get; } = kind;
  public ulong ImageBase { get; } = imageBase;
  public CourgetteLabelManager Abs32 { get; } = new();
  public CourgetteLabelManager Rel32 { get; } = new();

  public CourgetteLabel? FindAbs32Label(uint rva) => this.Abs32.Find(rva);
  public CourgetteLabel? FindRel32Label(uint rva) => this.Rel32.Find(rva);
}

/// <summary>
/// The intermediate form a patch's element transformations work on: a list of ops plus the
/// operand arrays, serialised into eight streams of a stream set. Converted from Chromium's
/// <c>courgette/encoded_program.cc</c> (BSD-3-Clause).
/// </summary>
internal sealed class CourgetteEncodedProgram {
  private const int StreamMisc = 0;
  private const int StreamOps = 1;
  private const int StreamBytes = 2;
  private const int StreamAbs32Indexes = 3;
  private const int StreamRel32Indexes = 4;
  private const int StreamAbs32Addresses = 5;
  private const int StreamRel32Addresses = 6;
  private const int StreamCopyCounts = 7;
  private const int StreamOriginAddresses = StreamMisc;
  private const int StreamLimit = 9;

  private const uint UnassignedRva = 0xFFFFFFFF;

  internal enum Op : uint {
    Origin = 0,
    Copy = 1,
    Copy1 = 2,
    Rel32 = 3,
    Abs32 = 4,
    MakePeRelocationTable = 5,
    MakeElfRelocationTable = 6,
    MakePe64RelocationTable = 8,
    Abs64 = 9,
  }

  private ulong imageBase;
  private List<uint> abs32Rva = [];
  private List<uint> rel32Rva = [];
  private List<uint> origins = [];
  private List<uint> ops = [];
  private List<uint> copyCounts = [];
  private List<byte> copyBytes = [];
  private List<uint> abs32Ix = [];
  private List<uint> rel32Ix = [];
  private readonly List<uint> abs32Relocs = [];

  public void ImportLabels(CourgetteAssemblyProgram program) {
    this.imageBase = program.ImageBase;
    this.abs32Rva = RvasToList(program.Abs32.Labels);
    this.rel32Rva = RvasToList(program.Rel32.Labels);
  }

  private static List<uint> RvasToList(IReadOnlyList<CourgetteLabel> labels) {
    var bound = CourgetteLabelManager.GetLabelIndexBound(labels);
    var rvas = Enumerable.Repeat(UnassignedRva, bound).ToList();
    foreach (var label in labels)
      rvas[label.Index] = label.Rva;
    // Fill unassigned slots with the previous assigned RVA.
    uint previous = 0;
    for (var i = 0; i < rvas.Count; ++i) {
      if (rvas[i] == UnassignedRva)
        rvas[i] = previous;
      else
        previous = rvas[i];
    }
    return rvas;
  }

  /// <summary>The receptor that records a disassembly as ops.</summary>
  public ICourgetteInstructionReceptor CreateReceptor(CourgetteExecutableType kind) => new StoreReceptor(this, kind);

  private sealed class StoreReceptor(CourgetteEncodedProgram encoded, CourgetteExecutableType kind) : ICourgetteInstructionReceptor {
    public bool EmitPeRelocs() {
      encoded.ops.Add((uint)(kind == CourgetteExecutableType.Win32X86 ? Op.MakePeRelocationTable : Op.MakePe64RelocationTable));
      return true;
    }
    public bool EmitElfRelocation() {
      encoded.ops.Add((uint)Op.MakeElfRelocationTable);
      return true;
    }
    public bool EmitOrigin(uint rva) {
      encoded.ops.Add((uint)Op.Origin);
      encoded.origins.Add(rva);
      return true;
    }
    public bool EmitSingleByte(byte value) => encoded.AddCopy([value]);
    public bool EmitMultipleBytes(ReadOnlySpan<byte> bytes) => encoded.AddCopy(bytes);
    public bool EmitRel32(CourgetteLabel label) {
      encoded.ops.Add((uint)Op.Rel32);
      encoded.rel32Ix.Add((uint)label.Index);
      return true;
    }
    public bool EmitAbs32(CourgetteLabel label) {
      encoded.ops.Add((uint)Op.Abs32);
      encoded.abs32Ix.Add((uint)label.Index);
      return true;
    }
    public bool EmitAbs64(CourgetteLabel label) {
      encoded.ops.Add((uint)Op.Abs64);
      encoded.abs32Ix.Add((uint)label.Index);
      return true;
    }
  }

  private bool AddCopy(ReadOnlySpan<byte> bytes) {
    if (this.ops.Count > 0) {
      if (this.ops[^1] == (uint)Op.Copy1) {
        this.ops[^1] = (uint)Op.Copy;
        this.copyCounts.Add(1);
      }
      if (this.ops[^1] == (uint)Op.Copy) {
        this.copyCounts[^1] += (uint)bytes.Length;
        foreach (var b in bytes)
          this.copyBytes.Add(b);
        return true;
      }
    }

    if (bytes.Length == 1) {
      this.ops.Add((uint)Op.Copy1);
      this.copyBytes.Add(bytes[0]);
    } else {
      this.ops.Add((uint)Op.Copy);
      this.copyCounts.Add((uint)bytes.Length);
      foreach (var b in bytes)
        this.copyBytes.Add(b);
    }
    return true;
  }

  public void WriteTo(SinkStreamSet streams) {
    streams.Stream(StreamMisc).WriteVarint32((uint)(this.imageBase >> 32));
    streams.Stream(StreamMisc).WriteVarint32((uint)this.imageBase);
    WriteSigned32Delta(this.abs32Rva, streams.Stream(StreamAbs32Addresses));
    WriteSigned32Delta(this.rel32Rva, streams.Stream(StreamRel32Addresses));
    WriteVector(this.origins, streams.Stream(StreamOriginAddresses));
    WriteVector(this.ops, streams.Stream(StreamOps));
    WriteVector(this.copyCounts, streams.Stream(StreamCopyCounts));
    var bytes = streams.Stream(StreamBytes);
    bytes.WriteVarint32((uint)this.copyBytes.Count);
    bytes.Write(this.copyBytes.ToArray());
    WriteVector(this.abs32Ix, streams.Stream(StreamAbs32Indexes));
    WriteVector(this.rel32Ix, streams.Stream(StreamRel32Indexes));
  }

  private static void WriteVector(List<uint> items, SinkStream sink) {
    sink.WriteVarint32((uint)items.Count);
    foreach (var item in items)
      sink.WriteVarint32(item);
  }

  private static void WriteSigned32Delta(List<uint> items, SinkStream sink) {
    sink.WriteVarint32((uint)items.Count);
    uint previous = 0;
    foreach (var current in items) {
      sink.WriteVarint32Signed(unchecked((int)(current - previous)));
      previous = current;
    }
  }

  public bool ReadFrom(SourceStreamSet streams) {
    if (!streams.Stream(StreamMisc).ReadVarint32(out var high) || !streams.Stream(StreamMisc).ReadVarint32(out var low))
      return false;
    this.imageBase = ((ulong)high << 32) | low;
    if (!ReadSigned32Delta(out this.abs32Rva, streams.Stream(StreamAbs32Addresses)) ||
        !ReadSigned32Delta(out this.rel32Rva, streams.Stream(StreamRel32Addresses)) ||
        !ReadVector(out this.origins, streams.Stream(StreamOriginAddresses)) ||
        !ReadVector(out this.ops, streams.Stream(StreamOps)) ||
        !ReadVector(out this.copyCounts, streams.Stream(StreamCopyCounts)) ||
        !ReadBytes(out this.copyBytes, streams.Stream(StreamBytes)) ||
        !ReadVector(out this.abs32Ix, streams.Stream(StreamAbs32Indexes)) ||
        !ReadVector(out this.rel32Ix, streams.Stream(StreamRel32Indexes)))
      return false;
    for (var i = 0; i < StreamLimit; ++i)
      if (streams.Stream(i).Remaining > 0)
        return false;
    return true;
  }

  private static bool ReadVector(out List<uint> items, SourceStream source) {
    items = [];
    if (!source.ReadVarint32(out var count) || count > source.Remaining)
      return false;
    for (var i = 0u; i < count; ++i) {
      if (!source.ReadVarint32(out var item))
        return false;
      items.Add(item);
    }
    return true;
  }

  private static bool ReadSigned32Delta(out List<uint> items, SourceStream source) {
    items = [];
    if (!source.ReadVarint32(out var count) || count > source.Remaining)
      return false;
    uint previous = 0;
    for (var i = 0u; i < count; ++i) {
      if (!source.ReadVarint32Signed(out var delta))
        return false;
      previous = unchecked(previous + (uint)delta);
      items.Add(previous);
    }
    return true;
  }

  private static bool ReadBytes(out List<byte> items, SourceStream source) {
    items = [];
    if (!source.ReadVarint32(out var count) || count > source.Remaining)
      return false;
    var bytes = new byte[count];
    if (!source.Read(bytes))
      return false;
    items = [.. bytes];
    return true;
  }

  /// <summary>Turns the ops back into executable bytes; relocation tables are regenerated from the abs32 sites.</summary>
  public bool AssembleTo(SinkStream final) {
    int ixOrigins = 0, ixCopyCounts = 0, ixCopyBytes = 0, ixAbs32 = 0, ixRel32 = 0;
    uint currentRva = 0;
    var pendingPe = false;
    byte pendingPeType = 0x03;   // IMAGE_REL_BASED_HIGHLOW
    uint pendingElfType = 0;
    var following = new SinkStream();
    var output = final;
    this.abs32Relocs.Clear();
    Span<byte> word = stackalloc byte[8];

    foreach (var op in this.ops) {
      switch ((Op)op) {
        case Op.Origin:
          if (ixOrigins >= this.origins.Count)
            return false;
          currentRva = this.origins[ixOrigins++];
          break;
        case Op.Copy: {
          if (ixCopyCounts >= this.copyCounts.Count)
            return false;
          var count = this.copyCounts[ixCopyCounts++];
          if (count > this.copyBytes.Count - ixCopyBytes)
            return false;
          for (var i = 0; i < count; ++i)
            output.WriteByte(this.copyBytes[ixCopyBytes++]);
          currentRva += count;
          break;
        }
        case Op.Copy1:
          if (ixCopyBytes >= this.copyBytes.Count)
            return false;
          output.WriteByte(this.copyBytes[ixCopyBytes++]);
          currentRva += 1;
          break;
        case Op.Rel32: {
          if (ixRel32 >= this.rel32Ix.Count)
            return false;
          var index = this.rel32Ix[ixRel32++];
          if (index >= this.rel32Rva.Count)
            return false;
          BinaryPrimitives.WriteUInt32LittleEndian(word, unchecked(this.rel32Rva[(int)index] - (currentRva + 4)));
          output.Write(word[..4]);
          currentRva += 4;
          break;
        }
        case Op.Abs32:
        case Op.Abs64: {
          if (ixAbs32 >= this.abs32Ix.Count)
            return false;
          var index = this.abs32Ix[ixAbs32++];
          if (index >= this.abs32Rva.Count)
            return false;
          var rva = this.abs32Rva[(int)index];
          if ((Op)op == Op.Abs32) {
            var abs = this.imageBase + rva;
            if (abs > uint.MaxValue)
              return false;
            this.abs32Relocs.Add(currentRva);
            BinaryPrimitives.WriteUInt32LittleEndian(word, (uint)abs);
            output.Write(word[..4]);
            currentRva += 4;
          } else {
            if (this.imageBase > ulong.MaxValue - rva)
              return false;
            this.abs32Relocs.Add(currentRva);
            BinaryPrimitives.WriteUInt64LittleEndian(word, this.imageBase + rva);
            output.Write(word);
            currentRva += 8;
          }
          break;
        }
        case Op.MakePeRelocationTable:
          if (pendingPe)
            return false;
          pendingPe = true;
          output = following;
          break;
        case Op.MakePe64RelocationTable:
          if (pendingPe)
            return false;
          pendingPe = true;
          pendingPeType = 0x0A;  // IMAGE_REL_BASED_DIR64
          output = following;
          break;
        case Op.MakeElfRelocationTable:
          if (pendingElfType != 0)
            return false;
          pendingElfType = 8;    // R_386_RELATIVE
          output = following;
          break;
        default:
          return false;
      }
    }

    if (pendingPe) {
      this.GeneratePeRelocations(final, pendingPeType);
      final.Append(following);
    }
    if (pendingElfType != 0) {
      this.GenerateElfRelocations(pendingElfType, final);
      final.Append(following);
    }

    return ixCopyCounts == this.copyCounts.Count && ixCopyBytes == this.copyBytes.Count &&
      ixAbs32 == this.abs32Ix.Count && ixRel32 == this.rel32Ix.Count;
  }

  private void GeneratePeRelocations(SinkStream buffer, byte type) {
    this.abs32Relocs.Sort();
    var block = new List<ushort>();
    var pageRva = 0xFFFFFFFFu;
    Span<byte> header = stackalloc byte[8];

    void Flush(SinkStream sink, Span<byte> head) {
      if (block.Count == 0)
        return;
      if (block.Count % 2 != 0)
        block.Add(0); // pad the block to a multiple of four bytes
      BinaryPrimitives.WriteUInt32LittleEndian(head, pageRva);
      BinaryPrimitives.WriteUInt32LittleEndian(head[4..], (uint)(8 + 2 * block.Count));
      sink.Write(head);
      Span<byte> entry = stackalloc byte[2];
      foreach (var e in block) {
        BinaryPrimitives.WriteUInt16LittleEndian(entry, e);
        sink.Write(entry);
      }
      block.Clear();
    }

    foreach (var rva in this.abs32Relocs) {
      var page = rva & ~0xFFFu;
      if (page != pageRva) {
        Flush(buffer, header);
        pageRva = page;
      }
      block.Add((ushort)((type << 12) | (int)(rva & 0xFFF)));
    }
    Flush(buffer, header);
  }

  private void GenerateElfRelocations(uint rInfo, SinkStream buffer) {
    this.abs32Relocs.Sort();
    Span<byte> rel = stackalloc byte[8];
    foreach (var rva in this.abs32Relocs) {
      BinaryPrimitives.WriteUInt32LittleEndian(rel, rva);
      BinaryPrimitives.WriteUInt32LittleEndian(rel[4..], rInfo);
      buffer.Write(rel);
    }
  }
}
