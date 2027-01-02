namespace FileSystem.SysV;

/// <summary>What an inode stands for: its type in the upper four bits of the mode.</summary>
internal enum S5Kind { Free, Folder = 4, File = 8, Link = 10, Node = 1, Unknown = 15 }

/// <summary>An inode as it lies on the volume.</summary>
internal sealed class S5Inode(uint number, S5Geometry geometry, byte[] bytes) {
  public uint Number => number;
  public byte[] Bytes => bytes;

  public ushort Mode { get => this.Get(0); set => this.Set(0, value); }
  public ushort Names { get => this.Get(2); set => this.Set(2, value); }
  public ushort Owner => this.Get(4);
  public ushort Group => this.Get(6);
  public uint Size { get => geometry.Read32(bytes.AsSpan(8)); set => geometry.Write32(bytes.AsSpan(8), value); }
  public uint AccessTime => geometry.Read32(bytes.AsSpan(52));
  public uint ModifyTime => geometry.Read32(bytes.AsSpan(56));
  public uint ChangeTime => geometry.Read32(bytes.AsSpan(60));

  public bool IsFree => this is { Mode: 0, Names: 0 };
  public bool HasBlocks => this.Kind is S5Kind.Folder or S5Kind.File or S5Kind.Link;

  /// <summary>Pipes, devices, and the named semaphores and memory of Xenix hold no content.</summary>
  public S5Kind Kind => this.IsFree ? S5Kind.Free : (this.Mode >> 12) switch {
    4 => S5Kind.Folder,
    8 => S5Kind.File,
    10 => S5Kind.Link,
    1 or 2 or 3 or 5 or 6 or 7 => S5Kind.Node,
    _ => S5Kind.Unknown,
  };

  public uint GetPointer(int slot) => geometry.Read24(bytes.AsSpan(S5Geometry.PointersAt + slot * 3));
  public void SetPointer(int slot, uint block) => geometry.Write24(bytes.AsSpan(S5Geometry.PointersAt + slot * 3), block);

  public void Touch(uint time, bool content) {
    if (content) geometry.Write32(bytes.AsSpan(56), time);
    geometry.Write32(bytes.AsSpan(60), time);
  }

  public static S5Inode Create(uint number, S5Geometry geometry, ushort mode, uint time) {
    var inode = new S5Inode(number, geometry, new byte[S5Geometry.InodeSize]) { Mode = mode, Names = 1 };
    geometry.Write32(inode.Bytes.AsSpan(52), time);
    inode.Touch(time, content: true);
    return inode;
  }

  private ushort Get(int at) => geometry.Read16(bytes.AsSpan(at));
  private void Set(int at, ushort value) => geometry.Write16(bytes.AsSpan(at), value);
}
