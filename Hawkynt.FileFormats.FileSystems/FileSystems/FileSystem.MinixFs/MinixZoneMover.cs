using System.Buffers.Binary;
using Compression.Core.DiskImage;

namespace FileSystem.MinixFs;

/// <summary>
/// Moves zones of files and points to them anew. Which pointer names a zone is read once; from
/// then on the moves themselves say it, because a run that is held outside the volume is still
/// named by a pointer to the place where another one may lie by now.
/// </summary>
internal sealed class MinixZoneMover {
  private readonly record struct Owner(long Pointer, string File);

  private readonly Dictionary<long, Owner> _owners = [];
  private readonly List<(long Zone, Owner Owner)> _held = [];
  private MinixMountedGeometry? _geometry;

  public int BlockSize => this._geometry?.BlockSize ?? 0;
  public long FirstDataByte => this._geometry is { } g ? (long)g.FirstDataZone * g.BlockSize : 0;

  /// <exception cref="NotSupportedException">The volume is damaged.</exception>
  public void Init(Stream image) {
    ArgumentNullException.ThrowIfNull(image);
    using var tree = new MinixTree(image);
    if (tree.Damage is { } damage) throw new NotSupportedException($"MINIX: the volume was left unchanged, because it is damaged: {damage}.");
    this._geometry = tree.Geometry;
    this._owners.Clear();
    this._held.Clear();
    var seen = new HashSet<MinixNode>();
    foreach (var (path, node) in tree.Entries) {
      if (node.IsDirectory || !seen.Add(node)) continue;
      foreach (var run in node.Runs)
        for (var i = 0; i < run.Count; ++i)
          this._owners.Add(run.Zone + i, new Owner(run.Pointer + (long)i * tree.Geometry.PointerSize, path));
    }
  }

  public static void Move(Stream image, long from, long to, long length, bool zeroSource) {
    if (length <= 0 || from == to) return;
    ExtentCopy.Move(image, from, to, length);
    if (!zeroSource) return;
    // Where both places overlap, the moved bytes lie in the old one.
    if (to > from && to < from + length) length = to - from;
    else if (to < from && from < to + length) (from, length) = (to + length, from - to);
    ExtentCopy.Zero(image, from, length);
  }

  public void Repoint(Stream image, string file, long from, long to, long length, bool held) {
    ArgumentNullException.ThrowIfNull(image);
    ArgumentNullException.ThrowIfNull(file);
    if (this._geometry == null) this.Init(image);
    var g = this._geometry!;
    if (to % g.BlockSize != 0 || from % g.BlockSize != 0)
      throw new NotSupportedException($"MINIX: a block of {g.BlockSize} bytes cannot be moved from {from} to {to}.");
    var (oldZone, newZone, count) = (from / g.BlockSize, to / g.BlockSize, (length + g.BlockSize - 1) / g.BlockSize);
    if (oldZone == newZone || count == 0) return;
    if (newZone < g.FirstDataZone || newZone + count > g.ZoneCount)
      throw new NotSupportedException($"MINIX: {to} is no place for files on this volume.");

    var moved = new Owner[count];
    for (var i = 0; i < count; ++i) moved[i] = this.Take(oldZone + i, file, held);
    for (var i = 0; i < count; ++i)
      if (!this._owners.ContainsKey(oldZone + i)) this.Mark(image, oldZone + i, used: false);

    Span<byte> pointer = stackalloc byte[4];
    for (var i = 0; i < count; ++i) {
      // Whoever still has the place is held outside by now.
      if (this._owners.Remove(newZone + i, out var displaced)) this._held.Add((newZone + i, displaced));
      this._owners.Add(newZone + i, moved[i]);
      this.Mark(image, newZone + i, used: true);
      BinaryPrimitives.WriteUInt32LittleEndian(pointer, (uint)(newZone + i));
      image.Position = moved[i].Pointer;
      image.Write(pointer[..g.PointerSize]);
    }
    image.Flush();
  }

  private Owner Take(long zone, string file, bool held) {
    if (held) {
      var at = this._held.FindIndex(h => h.Zone == zone && h.Owner.File.Equals(file, StringComparison.OrdinalIgnoreCase));
      if (at >= 0) {
        var owner = this._held[at].Owner;
        this._held.RemoveAt(at);
        return owner;
      }
    }
    if (this._owners.TryGetValue(zone, out var current) && current.File.Equals(file, StringComparison.OrdinalIgnoreCase)) {
      this._owners.Remove(zone);
      return current;
    }
    throw new InvalidOperationException($"MINIX: block {zone} does not belong to '{file}'.");
  }

  private void Mark(Stream image, long zone, bool used) {
    var bit = zone - this._geometry!.FirstDataZone + 1;
    image.Position = this._geometry.ZoneBitmapOffset + bit / 8;
    var value = image.ReadByte();
    var mask = 1 << (int)(bit % 8);
    image.Position = this._geometry.ZoneBitmapOffset + bit / 8;
    image.WriteByte((byte)(used ? value | mask : value & ~mask));
  }
}
