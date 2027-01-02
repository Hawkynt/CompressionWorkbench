namespace FileSystem.SysV;

/// <summary>
/// The superblock of a volume that is being changed, with the list of free blocks that starts in
/// it and goes on in free blocks.
/// </summary>
internal sealed class S5Superblock {
  private const ushort CleanXenix = 0x46;

  private readonly Stream _image;
  private readonly S5Geometry _geometry;
  private readonly S5Fields _fields;
  private readonly byte[] _bytes;
  private readonly uint _now;

  private S5Superblock(Stream image, S5Geometry geometry, byte[] bytes, uint now)
    => (this._image, this._geometry, this._fields, this._bytes, this._now) = (image, geometry, geometry.Fields, bytes, now);

  public static S5Superblock Read(Stream image, S5Geometry geometry, uint now) {
    var bytes = new byte[geometry.Fields.Length];
    image.Position = geometry.Start + geometry.Fields.At;
    image.ReadExactly(bytes);
    return new S5Superblock(image, geometry, bytes, now);
  }

  /// <summary>A superblock for a volume that has none yet, or one of an earlier version of this library.</summary>
  public static S5Superblock Create(Stream image, S5Geometry geometry, ReadOnlySpan<byte> label, uint now) {
    var created = new S5Superblock(image, geometry, new byte[geometry.Fields.Length], now);
    geometry.Write16(created._bytes, checked((ushort)geometry.FirstDataBlock));
    label.CopyTo(created._bytes.AsSpan(geometry.Fields.Label));
    if (geometry.Layout == S5Layout.Coherent) (created._bytes[480], created._bytes[482]) = (1, 1); // no interleaving
    if (geometry.Fields.Magic == 0) return created;
    geometry.Write32(created._bytes.AsSpan(geometry.Fields.Magic), geometry.Layout == S5Layout.Xenix ? S5Geometry.XenixMagic : S5Geometry.SystemVMagic);
    geometry.Write32(created._bytes.AsSpan(geometry.Fields.Magic + 4), geometry.BlockSize switch { 512 => 1u, 1024 => 2, _ => 3 });
    if (geometry.Layout == S5Layout.Xenix) created._bytes[644] = (byte)CleanXenix;
    else geometry.Write32(created._bytes.AsSpan(500), S5Geometry.CleanState(geometry.Layout, 0));
    return created;
  }

  private Span<byte> At(int offset) => this._bytes.AsSpan(offset);

  private ushort FreeCount { get => this._geometry.Read16(this.At(this._fields.FreeCount)); set => this._geometry.Write16(this.At(this._fields.FreeCount), value); }
  private ushort InodeCount { get => this._geometry.Read16(this.At(this._fields.InodeCount)); set => this._geometry.Write16(this.At(this._fields.InodeCount), value); }
  private uint Time { get => this._geometry.Read32(this.At(this._fields.Time)); set => this._geometry.Write32(this.At(this._fields.Time), value); }

  /// <summary>Entries of the list that are in the superblock.</summary>
  public ushort FreeListLength => this.FreeCount;

  /// <summary>Numbers of free inodes that are in the superblock.</summary>
  public ushort FreeInodeListLength => this.InodeCount;

  public uint FreeBlocks { get => this._geometry.Read32(this.At(this._fields.FreeBlocks)); set => this._geometry.Write32(this.At(this._fields.FreeBlocks), value); }
  public ushort FreeInodes { get => this._geometry.Read16(this.At(this._fields.FreeInodes)); set => this._geometry.Write16(this.At(this._fields.FreeInodes), value); }

  private Span<byte> FreeList => this._bytes.AsSpan(this._fields.Free, this._fields.FreeSlots * 4);

  // ── free blocks ─────────────────────────────────────────────────────────

  /// <summary>Takes the next free block, or returns 0 when there is none.</summary>
  public uint Take() {
    var last = this.FreeCount - 1;
    if (last < 0) return 0;
    var block = this._geometry.Read32(this.FreeList[(last * 4)..]);
    if (block == 0) return 0;
    this.FreeCount = (ushort)last;
    --this.FreeBlocks;
    if (last > 0) return block;

    // The block that is taken last holds the next part of the list.
    var chunk = new byte[this._geometry.BlockSize];
    this._image.Position = this._geometry.OffsetOf(block);
    this._image.ReadExactly(chunk);
    chunk.AsSpan(0, 2).CopyTo(this.At(this._fields.FreeCount));
    chunk.AsSpan(this._fields.ChunkNumbers, this.FreeList.Length).CopyTo(this.FreeList);
    return block;
  }

  /// <summary>Gives a block back.</summary>
  public void Give(uint block) {
    // On Coherent the list ends with a part that is empty, on all others with a block 0.
    var endsEmpty = this._geometry.Layout == S5Layout.Coherent;
    if (this.FreeCount == 0 && !endsEmpty) {
      this.FreeList[..4].Clear();
      this.FreeCount = 1;
    }
    if (this.FreeCount == this._fields.FreeSlots || this.FreeCount == 0) {
      var chunk = new byte[this._geometry.BlockSize];
      this.At(this._fields.FreeCount)[..2].CopyTo(chunk);
      this.FreeList[..(this.FreeCount * 4)].CopyTo(chunk.AsSpan(this._fields.ChunkNumbers));
      this._image.Position = this._geometry.OffsetOf(block);
      this._image.Write(chunk);
      this.FreeCount = 0;
    }
    this._geometry.Write32(this.FreeList[(this.FreeCount * 4)..], block);
    ++this.FreeCount;
    ++this.FreeBlocks;
  }

  /// <summary>Starts the list anew from what is free, so that the lowest block is the next to be taken.</summary>
  public void Rebuild(Func<uint, bool> isFree) {
    this.FreeList.Clear();
    this.FreeCount = (ushort)(this._geometry.Layout == S5Layout.Coherent ? 0 : 1);
    this.FreeBlocks = 0;
    for (var block = this._geometry.BlockCount - 1; block >= this._geometry.FirstDataBlock; --block)
      if (isFree((uint)block)) this.Give((uint)block);
  }

  // ── free inodes ─────────────────────────────────────────────────────────

  /// <summary>Lists free inodes so that the lowest is the next to be taken.</summary>
  public void ListInodes(IReadOnlyCollection<uint> free) {
    var listed = this._bytes.AsSpan(this._fields.Inodes, S5Fields.InodeSlots * 2);
    listed.Clear();
    var at = 0;
    foreach (var number in free.Order().Take(S5Fields.InodeSlots).Reverse()) this._geometry.Write16(listed[(at++ * 2)..], (ushort)number);
    this.InodeCount = (ushort)at;
    this.FreeInodes = (ushort)free.Count;
  }

  /// <summary>Writes the superblock. One that says the volume was unmounted still says so.</summary>
  public void Write() {
    if (this._geometry.Family == S5Family.SystemV && this._geometry.Read32(this.At(500)) == S5Geometry.CleanState(this._geometry.Layout, this.Time))
      this._geometry.Write32(this.At(500), S5Geometry.CleanState(this._geometry.Layout, this._now));
    this.Time = this._now;
    this._geometry.Write32(this.At(this._fields.Size), (uint)this._geometry.BlockCount);
    this._image.Position = this._geometry.Start + this._fields.At;
    this._image.Write(this._bytes);
  }
}
