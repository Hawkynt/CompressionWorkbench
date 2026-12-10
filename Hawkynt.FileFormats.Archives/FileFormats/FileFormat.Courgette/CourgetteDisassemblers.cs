using System.Buffers.Binary;

namespace FileFormat.Courgette;

/// <summary>
/// Courgette's disassemblers: they find the abs32 (relocated) and rel32 (branch) references
/// of an executable and re-express the file as an instruction stream over labels. Converted
/// from Chromium's <c>courgette/disassembler*.cc</c> and <c>rel32_finder*.cc</c>
/// (BSD-3-Clause); only what applying a patch needs.
/// </summary>
internal abstract class CourgetteDisassembler {
  protected const uint NoRva = 0xFFFFFFFF;
  protected const long NoFileOffset = -1;

  protected readonly byte[] Data;
  protected readonly int Start;
  private int length;
  private string? failure = "uninitialized";

  protected CourgetteDisassembler(byte[] data, int start, int length) {
    this.Data = data;
    this.Start = start;
    this.length = length;
  }

  public int Length => this.length;
  public bool Ok => this.failure is null;
  public abstract CourgetteExecutableType Kind { get; }
  public abstract ulong ImageBase { get; }

  public abstract bool ParseHeader();
  protected abstract bool ExtractAbs32Locations();
  protected abstract bool ExtractRel32Locations();
  protected abstract IEnumerable<uint> Abs32TargetRvas();
  protected abstract IEnumerable<uint> Rel32TargetRvas();
  protected abstract void RemoveUnusedRel32Locations(CourgetteAssemblyProgram program);
  protected abstract bool ParseFile(CourgetteAssemblyProgram program, ICourgetteInstructionReceptor receptor);

  protected bool Good() {
    this.failure = null;
    return true;
  }

  protected bool Bad(string reason) {
    this.failure = reason;
    return false;
  }

  protected bool IsRangeInBounds(long offset, long size) => offset >= 0 && offset <= this.length && size >= 0 && size <= this.length - offset;

  protected bool IsArrayInBounds(long offset, long elements, long elementSize) =>
    offset >= 0 && offset <= this.length && elements >= 0 && elements <= (this.length - offset) / elementSize;

  protected void ReduceLength(int reduced) => this.length = Math.Min(reduced, this.length);

  protected uint U32(long fileOffset) => BinaryPrimitives.ReadUInt32LittleEndian(this.Data.AsSpan(this.Start + (int)fileOffset));
  protected ushort U16(long fileOffset) => BinaryPrimitives.ReadUInt16LittleEndian(this.Data.AsSpan(this.Start + (int)fileOffset));
  protected ulong U64(long fileOffset) => BinaryPrimitives.ReadUInt64LittleEndian(this.Data.AsSpan(this.Start + (int)fileOffset));
  protected byte U8(long fileOffset) => this.Data[this.Start + (int)fileOffset];
  protected ReadOnlySpan<byte> Bytes(long fileOffset, long count) => this.Data.AsSpan(this.Start + (int)fileOffset, (int)count);

  /// <summary>Disassembles into labels with default index assignment (what a patch's Transform step does).</summary>
  public CourgetteAssemblyProgram? CreateProgram() {
    if (!this.Ok || !this.ExtractAbs32Locations() || !this.ExtractRel32Locations())
      return null;
    var program = new CourgetteAssemblyProgram(this.Kind, this.ImageBase);
    program.Abs32.Read(this.Abs32TargetRvas());
    program.Rel32.Read(this.Rel32TargetRvas());
    this.RemoveUnusedRel32Locations(program);
    program.Abs32.DefaultAssignIndexes();
    program.Rel32.DefaultAssignIndexes();
    return program;
  }

  public CourgetteStatus DisassembleAndEncode(CourgetteAssemblyProgram program, CourgetteEncodedProgram encoded) {
    encoded.ImportLabels(program);
    return this.ParseFile(program, encoded.CreateReceptor(program.Kind)) ? CourgetteStatus.Ok : CourgetteStatus.DisassemblyFailed;
  }

  /// <summary>Picks the disassembler for the executable at <paramref name="start"/>, or <see langword="null"/>.</summary>
  public static CourgetteDisassembler? Detect(byte[] data, int start, int length) {
    if (CourgetteWin32Disassembler.QuickDetect(data, start, length, 0x10B)) {
      var d = new CourgetteWin32Disassembler(data, start, length, is64: false);
      if (d.ParseHeader())
        return d;
    }
    if (CourgetteWin32Disassembler.QuickDetect(data, start, length, 0x20B)) {
      var d = new CourgetteWin32Disassembler(data, start, length, is64: true);
      if (d.ParseHeader())
        return d;
    }
    if (CourgetteElf32X86Disassembler.QuickDetect(data, start, length)) {
      var d = new CourgetteElf32X86Disassembler(data, start, length);
      if (d.ParseHeader())
        return d;
    }
    return null;
  }

  /// <summary>Scans for rel32 operands of E8/E9 and long Jcc (plus RIP-relative forms on x64).</summary>
  protected static void FindRel32(
      ReadOnlySpan<byte> code, uint startRva, uint endRva, uint relocsStart, uint relocsEnd,
      IReadOnlyList<uint> abs32Locations, bool x64, uint sizeOfImage, List<uint> rel32Locations, Dictionary<uint, int>? targets) {
    var abs32Pos = 0;
    var p = 0;
    while (p < code.Length) {
      var currentRva = unchecked(startRva + (uint)p);
      if (relocsStart != relocsEnd && currentRva >= relocsStart && currentRva < relocsEnd) {
        p += (int)(relocsEnd - currentRva);
        continue;
      }

      var rel32 = -1;
      var ripRelative = false;
      if (p + 5 <= code.Length && (code[p] == 0xE8 || code[p] == 0xE9))
        rel32 = p + 1;
      if (p + 6 <= code.Length) {
        if (code[p] == 0x0F && (code[p + 1] & 0xF0) == 0x80) {
          if (code[p + 1] != 0x8A && code[p + 1] != 0x8B)
            rel32 = p + 2;
        } else if (x64 && ((code[p] == 0xFF && (code[p + 1] == 0x15 || code[p + 1] == 0x25)) ||
                           ((code[p] == 0x89 || code[p] == 0x8B || code[p] == 0x8D) && (code[p + 1] & 0xC7) == 0x05))) {
          rel32 = p + 2;
          ripRelative = true;
        }
      }
      if (x64 && p + 7 <= code.Length &&
          ((code[p] & 0xF2) == 0x40 || code[p] == 0x66) &&
          (code[p + 1] == 0x89 || code[p + 1] == 0x8B || code[p + 1] == 0x8D) &&
          (code[p + 2] & 0xC7) == 0x05) {
        rel32 = p + 3;
        ripRelative = true;
      }

      if (rel32 >= 0) {
        var rel32Rva = unchecked(startRva + (uint)rel32);
        while (abs32Pos < abs32Locations.Count && abs32Locations[abs32Pos] < unchecked(rel32Rva - 3))
          ++abs32Pos;
        if (abs32Pos < abs32Locations.Count && abs32Locations[abs32Pos] < unchecked(rel32Rva + 4)) {
          p += (int)unchecked(abs32Locations[abs32Pos] + 4 - currentRva);
          continue;
        }

        var target = unchecked(rel32Rva + 4 + BinaryPrimitives.ReadUInt32LittleEndian(code[rel32..]));
        var accept = x64
          ? target < sizeOfImage && (ripRelative || (startRva <= target && target < endRva))
          : startRva <= target && target < endRva;
        if (accept) {
          rel32Locations.Add(rel32Rva);
          if (targets is not null)
            targets[target] = targets.GetValueOrDefault(target) + 1;
          p = rel32 + 4;
          continue;
        }
      }
      p += 1;
    }
  }
}

/// <summary>PE32 (x86) and PE32+ (x64) images.</summary>
internal sealed class CourgetteWin32Disassembler(byte[] data, int start, int length, bool is64) : CourgetteDisassembler(data, start, length) {
  private readonly record struct Section(byte[] Name, uint VirtualSize, uint VirtualAddress, uint SizeOfRawData, uint FileOffsetOfRawData);

  private Section[] sections = [];
  private ulong imageBase;
  private uint sizeOfImage;
  private uint relocsRva, relocsSize;
  private List<uint> abs32Locations = [];
  private List<uint> rel32Locations = [];

  public override CourgetteExecutableType Kind => is64 ? CourgetteExecutableType.Win32X64 : CourgetteExecutableType.Win32X86;
  public override ulong ImageBase => this.imageBase;
  private int AbsVaWidth => is64 ? 8 : 4;
  private int SupportedRelocType => is64 ? 10 : 3;
  private int DataDirectoriesOffset => is64 ? 112 : 96;

  public static bool QuickDetect(byte[] data, int start, int length, ushort magic) {
    if (length < 0x3C + 4 || data[start] != 'M' || data[start + 1] != 'Z')
      return false;
    var pe = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(start + 0x3C));
    if (pe % 8 != 0 || pe < 0x3C + 4 || pe >= length || length - pe < 24)
      return false;
    if (data[start + (int)pe] != 'P' || data[start + (int)pe + 1] != 'E' || data[start + (int)pe + 2] != 0 || data[start + (int)pe + 3] != 0)
      return false;
    var optional = pe + 24;
    if (optional >= length || length - optional < 2)
      return false;
    return BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(start + (int)optional)) == magic;
  }

  public override bool ParseHeader() {
    if (!this.IsRangeInBounds(0x3C, 4))
      return this.Bad("Too small");
    if (this.U8(0) != 'M' || this.U8(1) != 'Z')
      return this.Bad("Not MZ");
    long pe = this.U32(0x3C);
    if (pe % 8 != 0)
      return this.Bad("Misaligned PE header");
    if (pe < 0x3C + 4)
      return this.Bad("PE header pathological overlap");
    if (!this.IsRangeInBounds(pe, 24))
      return this.Bad("PE header past end of file");
    if (this.U8(pe) != 'P' || this.U8(pe + 1) != 'E' || this.U8(pe + 2) != 0 || this.U8(pe + 3) != 0)
      return this.Bad("No PE signature");

    var coff = pe + 4;
    int numberOfSections = this.U16(coff + 2);
    int sizeOfOptionalHeader = this.U16(coff + 16);
    if (sizeOfOptionalHeader < 2)
      return this.Bad("Optional header no magic");
    if (sizeOfOptionalHeader < this.DataDirectoriesOffset)
      return this.Bad("Optional header too short");
    var optional = pe + 24;
    if (!this.IsRangeInBounds(optional, sizeOfOptionalHeader))
      return this.Bad("Optional header past end of file");
    var magic = this.U16(optional);
    if (magic != (is64 ? 0x20B : 0x10B))
      return this.Bad("Unrecognized magic");

    uint numberOfDataDirectories;
    if (is64) {
      this.imageBase = this.U64(optional + 24);
      this.sizeOfImage = this.U32(optional + 56);
      numberOfDataDirectories = this.U32(optional + 108);
    } else {
      this.imageBase = this.U32(optional + 28);
      this.sizeOfImage = this.U32(optional + 56);
      numberOfDataDirectories = this.U32(optional + 92);
    }
    if (this.sizeOfImage >= 0x80000000u)
      return this.Bad("Invalid SizeOfImage");

    // Of the data directories Courgette reads, only the base relocation table (5) is used here,
    // but each one it reads is validated the same way.
    foreach (var index in new[] { 0, 1, 2, 3, 5, 11, 12, 13, 14 }) {
      if (index >= numberOfDataDirectories)
        continue;
      var offset = index * 8 + this.DataDirectoriesOffset;
      if (offset >= sizeOfOptionalHeader)
        return this.Bad("Number of data directories inconsistent");
      var directory = optional + offset;
      if (directory < 0 || directory + 8 >= this.Length)
        return this.Bad("Data directory outside image");
      var rva = this.U32(directory);
      var size = this.U32(directory + 4);
      if (size > this.sizeOfImage)
        return this.Bad("Malformed data directory");
      if (index == 5) {
        this.relocsRva = rva;
        this.relocsSize = size;
      }
    }

    var sectionsOffset = optional + sizeOfOptionalHeader;
    if (!this.IsArrayInBounds(sectionsOffset, numberOfSections, 40))
      return this.Bad("Sections past end of file");
    this.sections = new Section[numberOfSections];
    for (var i = 0; i < numberOfSections; ++i) {
      var s = sectionsOffset + 40L * i;
      this.sections[i] = new(this.Bytes(s, 8).ToArray(), this.U32(s + 8), this.U32(s + 12), this.U32(s + 16), this.U32(s + 20));
    }

    foreach (var section in this.sections)
      if (!this.IsRangeInBounds(section.FileOffsetOfRawData, section.SizeOfRawData) ||
          !(section.VirtualAddress < this.sizeOfImage && section.VirtualSize <= this.sizeOfImage - section.VirtualAddress))
        return this.Bad("Out of bound section");

    var hasText = false;
    long detected = 0;
    foreach (var section in this.sections) {
      if (section.Name.AsSpan(0, 6).SequenceEqual(".text\0"u8))
        hasText = true;
      var end = (long)section.FileOffsetOfRawData + section.SizeOfRawData;
      if (end > detected)
        detected = end;
    }
    this.ReduceLength((int)Math.Min(detected, int.MaxValue));
    return hasText ? this.Good() : this.Bad("Resource-only executables are not yet supported");
  }

  private uint FileOffsetToRva(long fileOffset) {
    foreach (var section in this.sections) {
      if (fileOffset >= section.FileOffsetOfRawData) {
        var inSection = fileOffset - section.FileOffsetOfRawData;
        if (inSection < section.SizeOfRawData)
          return (uint)(section.VirtualAddress + inSection);
      }
    }
    return NoRva;
  }

  private Section? RvaToSection(uint rva) {
    foreach (var section in this.sections)
      if (rva >= section.VirtualAddress && rva - section.VirtualAddress < section.VirtualSize)
        return section;
    return null;
  }

  private long RvaToFileOffset(uint rva) {
    if (this.RvaToSection(rva) is { } section) {
      var inSection = rva - section.VirtualAddress;
      return inSection >= section.SizeOfRawData ? NoFileOffset : section.FileOffsetOfRawData + inSection;
    }
    return rva is 0 or 2 ? rva : NoFileOffset;
  }

  /// <summary>The RVA an absolute address at <paramref name="rva"/> points to, or <see cref="CourgetteDisassembler.NoRva"/>.</summary>
  private uint TargetRvaAt(uint rva) {
    var offset = this.RvaToFileOffset(rva);
    if (offset < 0 || offset + this.AbsVaWidth > this.Length)
      return NoRva;
    var address = is64 ? this.U64(offset) : this.U32(offset);
    if (address < this.imageBase || address >= this.imageBase + this.sizeOfImage)
      return NoRva;
    return (uint)(address - this.imageBase);
  }

  private bool ParseRelocs(List<uint> relocs) {
    relocs.Clear();
    if (this.relocsSize == 0)
      return true;
    var start = this.RvaToFileOffset(this.relocsRva);
    if (start < 0 || start >= this.Length)
      return this.Bad(".relocs outside image");
    if (this.relocsSize > this.Length - start)
      return this.Bad(".relocs outside image");
    var end = start + this.relocsSize;
    var block = start;
    while (block + 8 < end) {
      var pageRva = this.U32(block);
      var size = this.U32(block + 4);
      if (size < 8 || size % 4 != 0)
        return this.Bad("Unreasonable relocs block");
      var endEntries = block + size;
      if (endEntries <= block || endEntries <= 0 || endEntries > this.Length)
        return this.Bad(".relocs block outside image");
      for (var p = block + 8; p < endEntries; p += 2) {
        var entry = this.U16(p);
        var type = entry >> 12;
        var rva = pageRva + (uint)(entry & 0xFFF);
        if (this.TargetRvaAt(rva) == NoRva)
          continue;
        if (type == this.SupportedRelocType)
          relocs.Add(rva);
        else if (type != 0)
          return this.Bad("Unknown type of reloc");
      }
      block += size;
    }
    relocs.Sort();
    return true;
  }

  protected override bool ExtractAbs32Locations() {
    this.abs32Locations = [];
    return this.ParseRelocs(this.abs32Locations);
  }

  private Section? FindNextSection(long fileOffset) {
    Section? best = null;
    foreach (var section in this.sections)
      if (section.SizeOfRawData > 0 && fileOffset <= section.FileOffsetOfRawData &&
          (best is null || section.FileOffsetOfRawData < best.Value.FileOffsetOfRawData))
        best = section;
    return best;
  }

  protected override bool ExtractRel32Locations() {
    this.rel32Locations = [];
    long fileOffset = 0;
    while (fileOffset < this.Length) {
      if (this.FindNextSection(fileOffset) is not { } section)
        break;
      if (fileOffset < section.FileOffsetOfRawData)
        fileOffset = section.FileOffsetOfRawData;
      // Only a section named exactly ".text" (NUL-terminated within the eight bytes) is scanned.
      var nameEnd = Array.IndexOf(section.Name, (byte)0);
      if (nameEnd == 5 && section.Name.AsSpan(0, 5).SequenceEqual(".text"u8)) {
        var startOffset = section.FileOffsetOfRawData;
        var endOffset = startOffset + Math.Min(section.VirtualSize, section.SizeOfRawData);
        var startRva = this.FileOffsetToRva(startOffset);
        var endRva = startRva + section.VirtualSize;
        FindRel32(this.Bytes(startOffset, endOffset - startOffset), startRva, endRva,
          this.relocsRva, this.relocsRva + this.relocsSize, this.abs32Locations, is64, this.sizeOfImage, this.rel32Locations, null);
      }
      fileOffset += section.SizeOfRawData;
    }
    this.rel32Locations.Sort();
    return true;
  }

  protected override IEnumerable<uint> Abs32TargetRvas() => this.abs32Locations.Select(this.TargetRvaAt);

  protected override IEnumerable<uint> Rel32TargetRvas() =>
    this.rel32Locations.Select(rva => unchecked(rva + 4 + this.U32(this.RvaToFileOffset(rva))));

  protected override void RemoveUnusedRel32Locations(CourgetteAssemblyProgram program) =>
    this.rel32Locations.RemoveAll(rva => program.FindRel32Label(unchecked(rva + 4 + this.U32(this.RvaToFileOffset(rva)))) is null);

  protected override bool ParseFile(CourgetteAssemblyProgram program, ICourgetteInstructionReceptor receptor) {
    long fileOffset = 0;
    while (fileOffset < this.Length) {
      if (this.FindNextSection(fileOffset) is not { } section)
        break;
      if (fileOffset < section.FileOffsetOfRawData) {
        if (!receptor.EmitMultipleBytes(this.Bytes(fileOffset, section.FileOffsetOfRawData - fileOffset)))
          return false;
        fileOffset = section.FileOffsetOfRawData;
      }
      var end = fileOffset + section.SizeOfRawData;
      if (!this.ParseFileRegion(section, fileOffset, end, program, receptor))
        return false;
      fileOffset = end;
    }
    return true;
  }

  private bool ParseFileRegion(Section section, long startOffset, long endOffset, CourgetteAssemblyProgram program, ICourgetteInstructionReceptor receptor) {
    var startRva = this.FileOffsetToRva(startOffset);
    var width = this.AbsVaWidth;
    var rel32Pos = 0;
    var abs32Pos = 0;
    if (!receptor.EmitOrigin(startRva))
      return false;

    var p = startOffset;
    while (p < endOffset) {
      var currentRva = unchecked(startRva + (uint)(p - startOffset));
      if (currentRva == this.relocsRva) {
        if (!receptor.EmitPeRelocs())
          return false;
        if (this.relocsSize != 0) {
          p += this.relocsSize;
          continue;
        }
      }

      while (abs32Pos < this.abs32Locations.Count && this.abs32Locations[abs32Pos] < currentRva)
        ++abs32Pos;
      if (abs32Pos < this.abs32Locations.Count && this.abs32Locations[abs32Pos] == currentRva) {
        var address = is64 ? this.U64(p) : this.U32(p);
        var target = address < this.imageBase || address >= this.imageBase + this.sizeOfImage ? NoRva : (uint)(address - this.imageBase);
        var label = program.FindAbs32Label(target);
        if (label is null || !(is64 ? receptor.EmitAbs64(label) : receptor.EmitAbs32(label)))
          return false;
        p += width;
        continue;
      }

      while (rel32Pos < this.rel32Locations.Count && this.rel32Locations[rel32Pos] < currentRva)
        ++rel32Pos;
      if (rel32Pos < this.rel32Locations.Count && this.rel32Locations[rel32Pos] == currentRva) {
        var target = unchecked(currentRva + 4 + this.U32(p));
        var label = program.FindRel32Label(target);
        if (label is null || !receptor.EmitRel32(label))
          return false;
        p += 4;
        continue;
      }

      if (!receptor.EmitSingleByte(this.U8(p)))
        return false;
      p += 1;
    }
    return true;
  }
}

/// <summary>32-bit little-endian x86 ELF executables and shared objects.</summary>
internal sealed class CourgetteElf32X86Disassembler(byte[] data, int start, int length) : CourgetteDisassembler(data, start, length) {
  private const uint ShtProgbits = 1, ShtStrtab = 3, ShtNobits = 8, ShtRel = 9, ShtInitArray = 14, ShtFiniArray = 15;
  private const uint PtLoad = 1;
  private const uint R386Relative = 8;

  private readonly record struct SectionHeader(uint Name, uint Type, uint Addr, uint Offset, uint Size, uint EntSize);
  private readonly record struct ProgramHeader(uint Type, uint Offset, uint VAddr, uint FileSize, uint MemSize);

  private sealed class TypedRva(uint rva) {
    public uint Rva { get; } = rva;
    public uint RelativeTarget { get; set; } = NoRva;
    public long FileOffset { get; set; } = NoFileOffset;
  }

  private SectionHeader[] sections = [];
  private int[] sectionFileOrder = [];
  private ProgramHeader[] segments = [];
  private int stringSectionOffset, stringSectionSize;
  private List<uint> abs32Locations = [];
  private List<TypedRva> rel32Locations = [];

  public override CourgetteExecutableType Kind => CourgetteExecutableType.Elf32X86;
  public override ulong ImageBase => 0;

  public static bool QuickDetect(byte[] data, int start, int length) {
    if (length < 52)
      return false;
    var h = data.AsSpan(start);
    if (h[0] != 0x7F || h[1] != 'E' || h[2] != 'L' || h[3] != 'F')
      return false;
    if (h[4] != 1 || h[5] != 1 || BinaryPrimitives.ReadUInt16LittleEndian(h[18..]) != 3)
      return false;
    var type = BinaryPrimitives.ReadUInt16LittleEndian(h[16..]);
    if (type != 2 && type != 3)
      return false;
    if (BinaryPrimitives.ReadUInt32LittleEndian(h[20..]) != 1 || h[6] != 1)
      return false;
    return BinaryPrimitives.ReadUInt16LittleEndian(h[46..]) == 40;
  }

  public override bool ParseHeader() {
    if (this.Length < 52)
      return this.Bad("Too small");
    if (!QuickDetect(this.Data, this.Start, this.Length))
      return this.Bad("Not a supported ELF file");

    uint shoff = this.U32(32), phoff = this.U32(28);
    int shnum = this.U16(48), phnum = this.U16(44), shstrndx = this.U16(50);
    if (shoff < 52 || !this.IsArrayInBounds(shoff, shnum, 40))
      return this.Bad("Out of bounds section header table");
    this.sections = new SectionHeader[shnum];
    for (var i = 0; i < shnum; ++i) {
      var s = shoff + 40L * i;
      this.sections[i] = new(this.U32(s), this.U32(s + 4), this.U32(s + 12), this.U32(s + 16), this.U32(s + 20), this.U32(s + 36));
    }
    foreach (var section in this.sections)
      if (section.Type != ShtNobits && !this.IsRangeInBounds(section.Offset, section.Size))
        return this.Bad("Out of bound section");
    // Stable order by file offset.
    this.sectionFileOrder = Enumerable.Range(0, shnum).OrderBy(i => this.sections[i].Offset).ToArray();

    if (phoff < 52 || !this.IsArrayInBounds(phoff, phnum, 32))
      return this.Bad("Out of bounds program header table");
    this.segments = new ProgramHeader[phnum];
    for (var i = 0; i < phnum; ++i) {
      var s = phoff + 32L * i;
      this.segments[i] = new(this.U32(s), this.U32(s + 4), this.U32(s + 8), this.U32(s + 16), this.U32(s + 20));
    }
    foreach (var segment in this.segments)
      if (!this.IsRangeInBounds(segment.Offset, segment.FileSize))
        return this.Bad("Out of bound segment");

    if (shstrndx == 0)
      return this.Bad("Missing string section");
    if (shstrndx >= shnum)
      return this.Bad("Out of bounds string section index");
    if (this.sections[shstrndx].Type != ShtStrtab)
      return this.Bad("Invalid string section");
    this.stringSectionOffset = (int)this.sections[shstrndx].Offset;
    this.stringSectionSize = (int)this.sections[shstrndx].Size;
    if (this.stringSectionSize > 0 && this.U8(this.stringSectionOffset + this.stringSectionSize - 1) != 0)
      return this.Bad("String section does not terminate");

    // UpdateLength: everything the headers cover.
    long result = 0;
    foreach (var section in this.sections)
      if (section.Type != ShtNobits)
        result = Math.Max(result, (long)section.Offset + section.Size);
    foreach (var segment in this.segments)
      result = Math.Max(result, (long)segment.Offset + segment.FileSize);
    result = Math.Max(result, shoff + 40L * shnum);
    result = Math.Max(result, phoff + 32L * phnum);
    this.ReduceLength((int)result);
    return this.Good();
  }

  private string? SectionName(SectionHeader section) {
    if (section.Name == 0)
      return "";
    if (section.Name >= this.stringSectionSize)
      return null;
    var start = this.stringSectionOffset + (int)section.Name;
    var end = start;
    while (this.U8(end) != 0)
      ++end;
    return System.Text.Encoding.ASCII.GetString(this.Bytes(start, end - start));
  }

  private long RvaToFileOffset(uint rva) {
    foreach (var section in this.sections) {
      if (section.Type == ShtNobits)
        continue;
      if (rva >= section.Addr && rva < unchecked(section.Addr + section.Size))
        return section.Offset + (rva - section.Addr);
    }
    return NoFileOffset;
  }

  private bool IsValidTargetRva(uint rva) {
    if (rva == NoRva)
      return false;
    foreach (var segment in this.segments)
      if (segment.Type == PtLoad && rva >= segment.VAddr && rva < unchecked(segment.VAddr + segment.MemSize))
        return true;
    return false;
  }

  private bool CheckSection(uint rva) {
    var fileOffset = this.RvaToFileOffset(rva);
    if (fileOffset < 0)
      return false;
    foreach (var section in this.sections) {
      if (fileOffset < section.Offset || section.Size < 4)
        continue;
      if (fileOffset >= (long)section.Offset + section.Size - 4 + 1)
        continue;
      if (section.Type is ShtRel or ShtProgbits)
        return true;
    }
    return false;
  }

  protected override bool ExtractAbs32Locations() {
    this.abs32Locations = [];
    foreach (var section in this.sections) {
      if (section.Type != ShtRel)
        continue;
      if (section.EntSize != 8 || section.Size % section.EntSize != 0)
        return false;
      var count = section.Size / section.EntSize;
      for (var i = 0u; i < count; ++i) {
        var offset = this.U32(section.Offset + 8L * i);
        var info = this.U32(section.Offset + 8L * i + 4);
        if ((info & 0xFF) == R386Relative && (info >> 8) == 0 && this.CheckSection(offset))
          this.abs32Locations.Add(offset);
      }
    }
    this.abs32Locations.Sort();
    return true;
  }

  protected override bool ExtractRel32Locations() {
    this.rel32Locations = [];
    foreach (var section in this.sections) {
      if (section.Type != ShtProgbits || section.Addr == 0)
        continue;
      if (this.SectionName(section) is not { } name)
        return false;
      if (name != ".text")
        continue;
      this.ParseRel32RelocsFromSection(section);
    }
    this.rel32Locations.Sort((a, b) => a.Rva.CompareTo(b.Rva));
    return true;
  }

  private void ParseRel32RelocsFromSection(SectionHeader section) {
    var code = this.Bytes(section.Offset, section.Size);
    var abs32Pos = 0;
    var p = 0;
    while (p < code.Length) {
      var rel32 = -1;
      if (p + 5 <= code.Length && (code[p] == 0xE8 || code[p] == 0xE9))
        rel32 = p + 1;
      if (p + 6 <= code.Length && code[p] == 0x0F && (code[p + 1] & 0xF0) == 0x80 && code[p + 1] != 0x8A && code[p + 1] != 0x8B)
        rel32 = p + 2;
      if (rel32 >= 0) {
        var rel32Rva = unchecked(section.Addr + (uint)rel32);
        while (abs32Pos < this.abs32Locations.Count && this.abs32Locations[abs32Pos] < unchecked(rel32Rva - 3))
          ++abs32Pos;
        if (abs32Pos < this.abs32Locations.Count && this.abs32Locations[abs32Pos] < unchecked(rel32Rva + 4)) {
          var currentRva = unchecked(section.Addr + (uint)p);
          p += (int)unchecked(this.abs32Locations[abs32Pos] + 4 - currentRva);
          continue;
        }
        var typed = new TypedRva(rel32Rva) { RelativeTarget = unchecked(BinaryPrimitives.ReadUInt32LittleEndian(code[rel32..]) + 4) };
        var target = unchecked(typed.Rva + typed.RelativeTarget);
        if (this.IsValidTargetRva(target)) {
          this.rel32Locations.Add(typed);
          p = rel32 + 4;
          continue;
        }
      }
      p += 1;
    }
  }

  protected override IEnumerable<uint> Abs32TargetRvas() =>
    this.abs32Locations.Select(rva => this.RvaToFileOffset(rva) is var o and >= 0 ? this.U32(o) : NoRva);

  protected override IEnumerable<uint> Rel32TargetRvas() => this.rel32Locations.Select(t => unchecked(t.Rva + t.RelativeTarget));

  protected override void RemoveUnusedRel32Locations(CourgetteAssemblyProgram program) =>
    this.rel32Locations.RemoveAll(t => program.FindRel32Label(unchecked(t.Rva + t.RelativeTarget)) is null);

  protected override bool ParseFile(CourgetteAssemblyProgram program, ICourgetteInstructionReceptor receptor) {
    var absOffsets = new List<long>();
    foreach (var rva in this.abs32Locations) {
      var o = this.RvaToFileOffset(rva);
      if (o < 0)
        return false;
      absOffsets.Add(o);
    }
    absOffsets.Sort();
    foreach (var t in this.rel32Locations) {
      var o = this.RvaToFileOffset(t.Rva);
      if (o < 0)
        return false;
      t.FileOffset = o;
    }
    this.rel32Locations.Sort((a, b) => a.FileOffset.CompareTo(b.FileOffset));

    var absPos = 0;
    var relPos = 0;
    long fileOffset = 0;
    foreach (var id in this.sectionFileOrder) {
      var section = this.sections[id];
      if (section.Type == ShtNobits)
        continue;
      if (!this.ParseSimpleRegion(fileOffset, section.Offset, receptor))
        return false;
      fileOffset = section.Offset;
      switch (section.Type) {
        case ShtRel:
          if (!this.ParseRelocationSection(section, receptor))
            return false;
          fileOffset = (long)section.Offset + section.Size;
          break;
        case ShtProgbits:
          if (!this.ParseProgbitsSection(section, absOffsets, ref absPos, ref relPos, program, receptor))
            return false;
          fileOffset = (long)section.Offset + section.Size;
          break;
        case ShtInitArray:
        case ShtFiniArray:
          while (absPos < absOffsets.Count && absOffsets[absPos] >= section.Offset && absOffsets[absPos] < (long)section.Offset + section.Size)
            ++absPos;
          break;
      }
    }

    if (!this.ParseSimpleRegion(fileOffset, this.Length, receptor))
      return false;
    this.rel32Locations.Sort((a, b) => a.Rva.CompareTo(b.Rva));
    return absPos == absOffsets.Count;
  }

  private bool ParseProgbitsSection(SectionHeader section, List<long> absOffsets, ref int absPos, ref int relPos,
      CourgetteAssemblyProgram program, ICourgetteInstructionReceptor receptor) {
    long fileOffset = section.Offset;
    var sectionEnd = (long)section.Offset + section.Size;
    var origin = section.Addr;
    long originOffset = section.Offset;
    if (!receptor.EmitOrigin(origin))
      return false;

    while (fileOffset < sectionEnd) {
      if (absPos < absOffsets.Count && fileOffset > absOffsets[absPos])
        return false;
      while (relPos < this.rel32Locations.Count && fileOffset > this.rel32Locations[relPos].FileOffset)
        ++relPos;

      var nextRelocation = sectionEnd;
      if (absPos < absOffsets.Count && nextRelocation > absOffsets[absPos])
        nextRelocation = absOffsets[absPos];
      if (relPos < this.rel32Locations.Count && nextRelocation > this.rel32Locations[relPos].FileOffset + 3)
        nextRelocation = this.rel32Locations[relPos].FileOffset;

      if (nextRelocation > fileOffset) {
        if (!this.ParseSimpleRegion(fileOffset, nextRelocation, receptor))
          return false;
        fileOffset = nextRelocation;
        continue;
      }

      if (absPos < absOffsets.Count && fileOffset == absOffsets[absPos]) {
        var label = program.FindAbs32Label(this.U32(fileOffset));
        if (label is null || !receptor.EmitAbs32(label))
          return false;
        fileOffset += 4;
        ++absPos;
        continue;
      }

      if (relPos < this.rel32Locations.Count && fileOffset == this.rel32Locations[relPos].FileOffset) {
        var current = this.rel32Locations[relPos];
        if (unchecked(origin + (uint)(fileOffset - originOffset)) != current.Rva)
          return false;
        var target = unchecked(origin + (uint)(fileOffset - originOffset) + current.RelativeTarget);
        var label = program.FindRel32Label(target);
        if (label is null || !receptor.EmitRel32(label))
          return false;
        fileOffset += 4;
        ++relPos;
        continue;
      }
    }

    return this.ParseSimpleRegion(fileOffset, sectionEnd, receptor);
  }

  private bool ParseRelocationSection(SectionHeader section, ICourgetteInstructionReceptor receptor) {
    long fileOffset = section.Offset;
    var sectionEnd = fileOffset + section.Size;
    var count = section.Size / section.EntSize;
    var match = this.abs32Locations.Count != 0 && this.abs32Locations.Count <= count;
    for (var i = 0; match && i < this.abs32Locations.Count; ++i) {
      var rOffset = this.U32(section.Offset + 8L * i);
      var rInfo = this.U32(section.Offset + 8L * i + 4);
      if (rInfo != R386Relative || rOffset != this.abs32Locations[i])
        match = false;
    }
    if (match) {
      if (!receptor.EmitElfRelocation())
        return false;
      fileOffset += 8L * this.abs32Locations.Count;
    }
    return this.ParseSimpleRegion(fileOffset, sectionEnd, receptor);
  }

  private bool ParseSimpleRegion(long startOffset, long endOffset, ICourgetteInstructionReceptor receptor) =>
    startOffset >= endOffset || receptor.EmitMultipleBytes(this.Bytes(startOffset, endOffset - startOffset));
}
