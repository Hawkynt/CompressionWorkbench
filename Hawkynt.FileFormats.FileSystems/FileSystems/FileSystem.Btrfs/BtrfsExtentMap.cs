#pragma warning disable CS1591
using Compression.Registry;
using static FileSystem.Btrfs.BtrfsReader;

namespace FileSystem.Btrfs;

/// <summary>
/// Yields what the bytes of a Btrfs image are used for: runs of files as Used, everything else
/// that is allocated as MetadataReserved. Files kept inside a tree block have a tile named
/// <c>inline:&lt;file&gt;</c> within that of the block.
/// </summary>
/// <remarks>
/// What is allocated is taken from the extent tree, which knows every block of every tree and
/// all data, in all copies. Whoever reads the map takes a gap for free space, so a volume that
/// cannot be read whole gets a map without gaps.
/// </remarks>
public static class BtrfsExtentMap {
  private const byte ExtentData = 108;
  private const byte ExtentItem = 168;
  private const byte MetadataItem = 169;

  /// <summary>The start of a device is left to boot loaders.</summary>
  private const long ReservedStart = 1 << 20;

  private static readonly long[] SuperblockCopies = [BtrfsVolume.SuperblockOffset, 1L << 26, 1L << 38];

  /// <summary>Maps the image. Reads the trees only, not the data.</summary>
  public static IEnumerable<DefragBlockInfo> Enumerate(Stream image) => Read(image, out _);

  /// <param name="obstacle">Why the volume could not be mapped whole, or <see langword="null" />.</param>
  internal static List<DefragBlockInfo> Read(Stream image, out string? obstacle) {
    ArgumentNullException.ThrowIfNull(image);
    obstacle = null;
    BtrfsReader reader;
    try {
      reader = new BtrfsReader(image, leaveOpen: true);
    } catch (InvalidDataException ex) {
      obstacle = ex.Message;
      return [];
    }

    using (reader) {
      var volume = reader.Volume;
      var tiles = new List<DefragBlockInfo>();
      var inline = new List<DefragBlockInfo>();
      foreach (var place in SuperblockCopies)
        if (place + BtrfsVolume.SuperblockSize <= image.Length)
          Reserve(place, BtrfsVolume.SuperblockSize, "Btrfs superblock");
      ReserveStart(volume, image.Length, tiles);

      obstacle = reader.Damage ?? reader.Unsupported;
      if (obstacle == null && !reader.Roots.ContainsKey(ExtentTreeId)) obstacle = "the extent tree is missing";
      if (obstacle == null && volume.IsZoned) obstacle = "zoned volumes are not supported";

      var used = new List<DefragBlockInfo>();
      try {
        AddFiles(reader, used, inline);
      } catch (Exception ex) when (ex is InvalidDataException or NotSupportedException) {
        obstacle ??= ex.Message;
      }

      var allocated = new List<DefragBlockInfo>();
      if (obstacle == null)
        try {
          AddAllocated(reader, allocated);
          var outside = Subtract(used, allocated).FirstOrDefault();
          if (outside is { Length: > 0 }) obstacle = $"the extent tree does not know the data of '{outside.FileName}'";
        } catch (Exception ex) when (ex is InvalidDataException or NotSupportedException) {
          obstacle = ex.Message;
        }

      // Volumes this library writes have data where others keep a copy of the superblock.
      tiles = Subtract(tiles, used);
      tiles.AddRange(used);
      tiles.AddRange(Subtract(allocated, used));
      if (obstacle != null)
        tiles.AddRange(Subtract([new(0, image.Length, DefragBlockKind.MetadataReserved, "Btrfs, not known to be free")], tiles));
      tiles.AddRange(inline);
      return tiles;

      void Reserve(long offset, long length, string what)
        => tiles.Add(new DefragBlockInfo(offset, length, DefragBlockKind.MetadataReserved, what));
    }
  }

  /// <summary>Reserves the start of the device where no chunk is; volumes this library writes have some there.</summary>
  private static void ReserveStart(BtrfsVolume volume, long imageLength, List<DefragBlockInfo> tiles) {
    var chunks = volume.Chunks.SelectMany(c => c.Places, (c, place) => new DefragBlockInfo(place, c.Length, DefragBlockKind.Used)).ToList();
    tiles.AddRange(Subtract([new(0, Math.Min(ReservedStart, imageLength), DefragBlockKind.MetadataReserved, "Btrfs reserved area")], [.. tiles, .. chunks]));
  }

  /// <summary>Names the data of files. What several files share is given to the first of them.</summary>
  private static void AddFiles(BtrfsReader reader, List<DefragBlockInfo> used, List<DefragBlockInfo> inline) {
    var names = new Dictionary<(ulong Tree, ulong Inode), string>();
    foreach (var entry in reader.Entries)
      if (!entry.IsDirectory) names.TryAdd((entry.Tree, (ulong)entry.Inode), entry.Name);

    var runs = new List<DefragBlockInfo>();
    foreach (var tree in names.Keys.Select(k => k.Tree).Distinct())
      foreach (var item in reader.Volume.Items(reader.Roots[tree], default, BtrfsVolume.LastKey)) {
        if (item.Key.Type != ExtentData) continue;
        var name = names.GetValueOrDefault((tree, item.Key.ObjectId), $"inode#{item.Key.ObjectId}");
        var extent = FileExtent.Parse(item.Data);
        if (extent.Type == FileExtent.Inline) {
          if (item.Length > 21)
            inline.Add(new(item.Place + 21, item.Length - 21, DefragBlockKind.MetadataReserved, $"inline:{name}"));
        } else if (extent is { IsStored: true, Type: FileExtent.Regular }) {
          var (start, length) = extent.Compression == BtrfsCompression.None
            ? (extent.Logical + extent.Offset, extent.Length)
            : (extent.Logical, extent.StoredLength);
          runs.Add(new(reader.Volume.PlacesOf(start, length)[0], length, DefragBlockKind.Used, name));
        }
      }

    var end = 0L;
    foreach (var run in runs.OrderBy(r => r.Offset)) { // a stable sort: the first name stays first
      var start = Math.Max(run.Offset, end);
      if (start < run.Offset + run.Length) used.Add(run with { Offset = start, Length = run.Offset + run.Length - start });
      end = Math.Max(end, run.Offset + run.Length);
    }
  }

  private static void AddAllocated(BtrfsReader reader, List<DefragBlockInfo> allocated) {
    foreach (var item in reader.Volume.Items(reader.Roots[ExtentTreeId], default, BtrfsVolume.LastKey)) {
      if (item.Key.Type is not (ExtentItem or MetadataItem)) continue;
      // refs(8) generation(8) flags(8): 1 is data, 2 a tree block. The offset of the key is the
      // length, or for the newer kind of item the level of a tree block.
      var isTree = item.Key.Type == MetadataItem || item.Length >= 24 && (item.Data[16] & 2) != 0;
      var length = item.Key.Type == MetadataItem ? reader.Volume.NodeSize : (long)item.Key.Offset;
      foreach (var place in reader.Volume.PlacesOf((long)item.Key.ObjectId, length))
        allocated.Add(new(place, length, DefragBlockKind.MetadataReserved, isTree ? "Btrfs tree block" : "Btrfs data without a name"));
    }
  }

  /// <summary>What is left of <paramref name="tiles" /> without the ranges in <paramref name="taken" />.</summary>
  private static List<DefragBlockInfo> Subtract(List<DefragBlockInfo> tiles, List<DefragBlockInfo> taken) {
    var result = new List<DefragBlockInfo>();
    var others = taken.OrderBy(t => t.Offset).ToArray();
    var first = 0;
    foreach (var tile in tiles.OrderBy(t => t.Offset)) {
      long at = tile.Offset, end = tile.Offset + tile.Length;
      // The tiles of one list do not overlap, so what lies before this one is not needed again.
      while (first < others.Length && others[first].Offset + others[first].Length <= at) ++first;
      for (var i = first; i < others.Length && others[i].Offset < end; ++i) {
        if (others[i].Offset > at) result.Add(tile with { Offset = at, Length = others[i].Offset - at });
        at = Math.Max(at, others[i].Offset + others[i].Length);
      }
      if (at < end) result.Add(tile with { Offset = at, Length = end - at });
    }
    return result;
  }
}
