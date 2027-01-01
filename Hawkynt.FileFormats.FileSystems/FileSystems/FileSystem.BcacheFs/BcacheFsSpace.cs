#pragma warning disable CS1591
using System.Buffers.Binary;
using Compression.Registry;
using static FileSystem.BcacheFs.BcacheFsFormat;

namespace FileSystem.BcacheFs;

/// <summary>
/// What occupies a member device, taken from the structures themselves: superblock slots, journal,
/// every node of every tree, and every region a pointer names in any snapshot.
/// </summary>
internal static class BcacheFsSpace {

  /// <summary>Everything in use on the member <paramref name="device"/>, by offset, no two pieces overlapping.</summary>
  /// <exception cref="InvalidDataException">A tree could not be read whole.</exception>
  /// <exception cref="NotSupportedException">The volume holds something that is not known here and may own space.</exception>
  internal static List<DefragBlockInfo> InUse(BcacheFsCoreVolume core, BcacheFsReader reader, byte device) {
    var pieces = new List<(long Sector, long Sectors, DefragBlockKind Kind, string Name)>();
    void Metadata(long sector, long sectors, string name) => pieces.Add((sector, sectors, DefragBlockKind.MetadataReserved, name));

    // A slot belongs to its superblock at the size the layout advertises, however little of it is filled.
    var superblocks = core.DeviceSuperblocks[device];
    Metadata(0, PrimarySbSector, "Before the first superblock");
    var slotSectors = 1L << superblocks.Current!.RawBytes[SbLayoutOffset + 17];
    foreach (var slot in superblocks.AdvertisedSectors) Metadata(slot, slotSectors, "Superblock");

    if (device >= core.Members.Count) throw new InvalidDataException($"bcachefs: member {device} is not in the superblock's table.");
    var bucketSectors = core.Members[device].BucketSizeSectors;
    foreach (var range in superblocks.Current.JournalRanges()) Metadata(range.FirstBucket * bucketSectors, range.Count * bucketSectors, "Journal");

    var (byInode, byRegion) = (new Dictionary<ulong, string>(), new Dictionary<long, string>());
    foreach (var entry in reader.Entries) {
      byInode.TryAdd(entry.Inode, entry.Name);
      foreach (var extent in entry.Extents.Where(e => e.Device == device && e.Stored?.Inline == null))
        byRegion.TryAdd(extent.Stored?.RegionSector ?? extent.FirstSector, entry.Name);
    }

    foreach (var id in core.EffectiveRoots.Keys.Order().Select(static i => (BcacheFsBtreeId)i)) {
      if (!Enum.IsDefined(id)) throw new NotSupportedException($"bcachefs: the volume has a tree with the number {(int)id}, which is not known here.");
      var tree = BcacheFsBtreeReader.ReadTree(core, id);
      if (!tree.Complete) throw new InvalidDataException($"bcachefs: the {id} tree is incomplete: {string.Join("; ", tree.Diagnostics)}");

      // A node is allocated at its full size on every member that has a copy, whatever was written of it.
      if (!BcacheFsExtentCodec.TryReadBtreePointer(core.Root(id)!.Key, core.Superblock, out var root, out var error)) throw new InvalidDataException("bcachefs: " + error);
      foreach (var pointer in tree.Nodes.Where(static n => n.Level > 0)
          .SelectMany(n => BcacheFsBtreeReader.ComposeNodeSlots(core, n).Values)
          .Select(k => BcacheFsExtentCodec.TryReadBtreePointer(k, core.Superblock, out var child, out _) ? child! : throw new InvalidDataException("bcachefs: a node pointer does not parse."))
          .Prepend(root!))
        foreach (var copy in pointer.Replicas.Where(r => r.Device == device))
          Metadata(copy.Sector, core.Superblock.BtreeNodeSectors, $"{id} tree");

      if (id is not (BcacheFsBtreeId.Extents or BcacheFsBtreeId.Reflink or BcacheFsBtreeId.Stripes)) continue;
      foreach (var key in tree.MaterializedLeafSlots)
        foreach (var (owner, sector, sectors) in Regions(core, key))
          if (owner == device)
            pieces.Add((sector, sectors, DefragBlockKind.Used,
              (id == BcacheFsBtreeId.Extents ? byInode.GetValueOrDefault(key.Position.Inode) : byRegion.GetValueOrDefault(sector)) ?? $"{id} {key.Position.Inode}:{key.Position.Offset}"));
    }

    var result = new List<DefragBlockInfo>();
    var end = 0L;
    foreach (var (sector, sectors, kind, name) in pieces.OrderBy(static p => p.Sector).ThenByDescending(static p => p.Sectors)) {
      var start = Math.Max(sector, end);
      if (start >= sector + sectors) continue;
      end = sector + sectors;
      result.Add(new DefragBlockInfo(start * SectorSize, (end - start) * SectorSize, kind, name));
    }
    return result;
  }

  /// <summary>Every region on a device an extent, an indirect extent or a stripe names, cached and unwritten ones too.</summary>
  private static IEnumerable<(byte Device, long Sector, long Sectors)> Regions(BcacheFsCoreVolume core, BcacheFsRawKey key) {
    switch (key.Type) {
      case BcacheFsKeyType.Deleted or BcacheFsKeyType.Whiteout or BcacheFsKeyType.ExtentWhiteout or BcacheFsKeyType.Error
        or BcacheFsKeyType.Reservation or BcacheFsKeyType.ReflinkP or BcacheFsKeyType.InlineData or BcacheFsKeyType.IndirectInlineData
        or BcacheFsKeyType.InlineDataV2 or BcacheFsKeyType.IndirectInlineDataV2:
        yield break;
      case BcacheFsKeyType.Stripe: {
        // Sectors per block (16 bits), flags, blocks, and from byte 8 one pointer per block, parity included.
        if (key.Value.Length < 8 || key.Value.Length < 8 + key.Value[3] * 8) throw new InvalidDataException("bcachefs: a stripe is too short.");
        for (var i = 0; i < key.Value[3]; ++i) {
          var word = BinaryPrimitives.ReadUInt64LittleEndian(key.Value.AsSpan(8 + i * 8));
          yield return ((byte)(word >> 48), PointerSector(word), BinaryPrimitives.ReadUInt16LittleEndian(key.Value));
        }
        yield break;
      }
      case BcacheFsKeyType.Extent or BcacheFsKeyType.ReflinkV: break;
      default: throw new NotSupportedException($"bcachefs: an extent has key type {key.RawType}, which is not known here.");
    }

    var value = key.Type == BcacheFsKeyType.ReflinkV ? key.Value.AsMemory(Math.Min(8, key.Value.Length)) : key.Value;
    if (!BcacheFsExtentCodec.TryParseEntries(value.Span, core.Superblock, out var entries, out var error)) throw new InvalidDataException("bcachefs: " + error);
    BcacheFsExtentCrc? crc = null;
    foreach (var entry in entries)
      if (entry.KnownType is BcacheFsExtentEntryType.Crc32 or BcacheFsExtentEntryType.Crc64 or BcacheFsExtentEntryType.Crc128) {
        if (!BcacheFsExtentCodec.TryReadExtentCrc(entry, out crc, out error)) throw new InvalidDataException("bcachefs: " + error);
      } else if (entry.KnownType == BcacheFsExtentEntryType.Pointer) {
        var word = BinaryPrimitives.ReadUInt64LittleEndian(entry.RawBytes);
        yield return ((byte)(word >> 48), PointerSector(word), crc?.CompressedSize ?? key.Size);
      }
  }

  /// <summary>Refuses to clear anything on a volume where what is unused is not certain.</summary>
  /// <exception cref="NotSupportedException">Always with the reason; nothing was written.</exception>
  internal static void RequireWipeable(BcacheFsCoreVolume core, BcacheFsReader reader) {
    static NotSupportedException Left(string why) => new($"bcachefs: the volume was left unchanged, because {why}.");
    if (!reader.Entered || !reader.Valid) throw Left($"it is damaged: {reader.Status}");
    if (reader.CheckOtherTrees() is { Count: > 0 } lost) throw Left($"it is damaged: {string.Join("; ", lost)}");
    if (!core.Clean) throw Left("it was not unmounted: mount and unmount it once, or run bcachefs fsck");
    if (core.Members.Count != 1) throw Left($"it has {core.Members.Count} member devices and this is one of them");
    if (core.Superblock.Version >> 10 != BcacheFsOnDiskCatalog.MetadataVersionMajor || core.Superblock.Version > BcacheFsOnDiskCatalog.NewestKnownVersion)
      throw Left($"it has metadata version {core.Superblock.Version >> 10}.{core.Superblock.Version & 0x3FF}, which is newer than what is known here");
  }
}
