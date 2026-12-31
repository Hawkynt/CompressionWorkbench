using System.Buffers.Binary;
using Compression.Registry;

namespace FileSystem.Udf;

/// <summary>What the blocks of the volume are used for, and which of them it says are free.</summary>
public sealed partial class UdfReader {
  private readonly List<DefragBlockInfo> _claims = [];
  private readonly HashSet<(ushort PartitionReference, uint Block)> _visitedFiles = [];
  private bool _sharesIso9660;
  private bool _isPlain = true;
  private bool? _isClosed;
  private bool _isVerified;
  private uint _fileSetBlock;
  private uint _rootBlock;

  /// <summary>What is damaged outside the listed files, or null.</summary>
  internal string? Damage { get; private set; }

  /// <summary>What was left out because this library cannot read it, or null.</summary>
  internal string? Unsupported { get; private set; }

  private void Claim(long offset, long length, string name, DefragBlockKind kind = DefragBlockKind.MetadataReserved, bool isDirectory = false)
    => _claims.Add(isDirectory
      ? new(offset, length, DefragBlockKind.Used, FileName: name, Classification: DefragBlockClass.Directory)
      : new(offset, length, kind, FileName: name));

  /// <summary>Claims whole blocks of a partition.</summary>
  private void ClaimExtent(ushort partitionReference, uint block, long length, string name, bool isDirectory = false) {
    var whole = (length + _blockSize - 1) / _blockSize * _blockSize;
    if (!TryPartitionRange(partitionReference, block, whole, out var runs, out var limitation))
      throw new InvalidDataException($"UDF: '{name}': {limitation}");
    foreach (var (offset, runLength) in runs)
      Claim(offset, runLength, name, isDirectory: isDirectory);
  }

  /// <summary>
  /// Reads the logical volume integrity sequence (ECMA-167 3/8.8.2). The last descriptor says
  /// whether the volume was closed after its last change; until then its space sets may be stale.
  /// </summary>
  private void ReadIntegrity(uint location, uint byteLength) {
    var visited = new HashSet<uint>();
    while (byteLength >= _blockSize && visited.Add(location)) {
      (uint Location, uint Length) next = default;
      for (var i = 0u; i < Math.Min(byteLength / (uint)_blockSize, 4096); ++i) {
        var block = location + (long)i;
        var offset = block * _blockSize;
        if (offset + _blockSize > _len)
          return;
        Claim(offset, _blockSize, "UDF LVID");
        if (U16(offset) != 9)
          break;
        if (TagFault(offset, (uint)block) is { } fault) {
          Damage ??= $"the integrity descriptor at block {block} {fault}";
          return;
        }
        _isClosed = U32(offset + 28) == 1;
        next = (U32(offset + 36), U32(offset + 32));
        if (next.Length != 0)
          break;
      }
      (location, byteLength) = next;
    }
  }

  /// <summary>The space sets a Partition Header Descriptor names (ECMA-167 4/14.3), as short_ads: two tables, two bitmaps.</summary>
  private static readonly (int Offset, bool IsBitmap)[] SpaceSets = [(0, false), (8, true), (24, false), (32, true)];

  private bool HasSpaceSet(PartitionDescriptorInfo partition)
    => SpaceSets.Any(set => (U32(partition.DescriptorOffset + 56 + set.Offset) & ExtentLengthMask) != 0);

  /// <summary>
  /// One bit for every block of the partition, set when the volume says it is free; null when it
  /// says nothing. Freed blocks are free too: they only need erasing before they are written.
  /// </summary>
  private byte[]? ReadFreeBlocks(ushort number, PartitionDescriptorInfo partition) {
    if (!HasSpaceSet(partition))
      return null;
    var reference = PhysicalReference(number);
    var free = new byte[(partition.BlockCount + 7L) / 8];
    foreach (var (at, isBitmap) in SpaceSets) {
      var length = U32(partition.DescriptorOffset + 56 + at) & ExtentLengthMask;
      if (length == 0)
        continue;
      var block = U32(partition.DescriptorOffset + 60 + at);
      var offset = PartitionOffset(reference, block);
      ClaimExtent(reference, block, length, "UDF space set");
      if (isBitmap)
        AddBitmap(free, offset, length, block, partition.BlockCount);
      else
        AddTable(free, reference, offset, block, partition.BlockCount);
    }
    return free;
  }

  private void AddBitmap(byte[] free, long offset, long length, uint block, uint blockCount) {
    // Its CRC is not looked at: writers leave out the bits, or do not renew it when a bit changes
    // (UDF 2.60 2.3.8.1).
    if (!IsTagAt(offset, 264, block) || U32(offset + 16) != blockCount
        || U32(offset + 20) < free.Length || length < 24L + free.Length)
      throw new InvalidDataException("UDF: the space bitmap is damaged.");
    var bits = _img.Read(offset + 24, free.Length);
    for (var i = 0; i < free.Length; ++i)
      free[i] |= bits[i];
  }

  private void AddTable(byte[] free, ushort reference, long offset, uint block, uint blockCount) {
    if (!IsTagAt(offset, 263, block))
      throw new InvalidDataException("UDF: the space table is damaged.");
    var type = U16(offset + 34) & 0x07;
    var length = U32(offset + 36);
    if (type is not (0 or 1) || length > _blockSize - 40)
      throw new InvalidDataException("UDF: the space table is damaged.");
    foreach (var extent in EnumerateAllocationDescriptors(reference, offset + 40, (int)length, type, "UDF space set")) {
      var blocks = extent.Length / _blockSize;
      if (extent.Length % _blockSize != 0 || extent.Block + blocks > blockCount)
        throw new InvalidDataException("UDF: the space table names blocks outside the partition.");
      for (var i = extent.Block; i < extent.Block + blocks; ++i)
        free[i >> 3] |= (byte)(1 << (int)(i & 7));
    }
  }

  private static bool IsFree(byte[] free, long block) => (free[block >> 3] >> (int)(block & 7) & 1) != 0;

  /// <summary>
  /// Compares what is in use with what counts as free, and notes the first contradiction in
  /// <see cref="Damage"/>. Remapped partitions are not compared.
  /// </summary>
  internal void Verify() {
    if (_isVerified)
      return;
    _isVerified = true;
    if (UsesRemappedPartitions)
      return;
    foreach (var (number, partition) in _partitions) {
      byte[]? free = null;
      Attempt(() => free = ReadFreeBlocks(number, partition));
      if (free is null)
        continue;
      _freeBlocks[number] = free;
      var end = (partition.StartBlock + (long)partition.BlockCount) * _blockSize;
      if (_len < end)
        Damage ??= $"the image ends after {_len:N0} bytes, its partition after {end:N0}";
      foreach (var claim in _claims) {
        var first = claim.Offset / _blockSize - partition.StartBlock;
        var last = (claim.Offset + claim.Length - 1) / _blockSize - partition.StartBlock;
        for (var block = first; block <= last && first >= 0 && last < partition.BlockCount; ++block)
          if (IsFree(free, block)) {
            Damage ??= $"block {block} of '{claim.FileName}' counts as free";
            break;
          }
      }
    }
  }

  private readonly Dictionary<ushort, byte[]> _freeBlocks = [];

  /// <summary>
  /// Whether the volume has the partition layout <see cref="UdfWriter"/> gives it. Its volumes name
  /// no space set, because every block that no structure names is free.
  /// </summary>
  private bool HasOwnGeometry
    => _blockSize == SectorSize && !_sharesIso9660 && _fileSetBlock == 0 && _partitionMaps.Count == 1 && !UsesRemappedPartitions
      && _partitions.Count == 1 && _partitions.Values.First() is { StartBlock: 257 } only && !HasSpaceSet(only);

  /// <summary>Why the editors, which know only volumes of this library, cannot change this one, or null.</summary>
  internal string? EditObstacle
    => !HasOwnGeometry || !_partitionMapsOnly && (!_isPlain || _rootBlock != 1)
      ? "only volumes this library wrote can be changed in place"
      : Damage ?? Unsupported ?? _entries.FirstOrDefault(e => e.MountLimitation is not null)?.MountLimitation;

  /// <summary>Why it is not certain which blocks are free, or null.</summary>
  internal string? WipeObstacle {
    get {
      Verify();
      if ((Damage ?? Unsupported ?? _entries.FirstOrDefault(e => e.MountLimitation is not null)?.MountLimitation) is { } reason)
        return reason;
      if (_sharesIso9660)
        return "it also holds an ISO 9660 file system";
      if (EditObstacle is null)
        return null;
      if (_freeBlocks.Count != _partitions.Count)
        return "it does not say which blocks are free";
      return _isClosed == true ? null : "it was not unmounted cleanly, so what counts as free may be wrong";
    }
  }

  /// <summary>
  /// Everything in use: what the reader found, and what it did not find but the volume does not
  /// call free. Outside the partitions nothing is free.
  /// </summary>
  internal IReadOnlyList<DefragBlockInfo> Layout() {
    Verify();
    var isOwn = EditObstacle is null;
    var result = new List<DefragBlockInfo>(_claims);
    var sorted = _claims.OrderBy(static c => c.Offset).ToList();
    var volumeEnd = 0L;
    foreach (var (number, partition) in _partitions.OrderBy(static p => p.Value.StartBlock)) {
      var start = (long)partition.StartBlock * _blockSize;
      Reserve(volumeEnd, start, null, 0);
      volumeEnd = Math.Max(volumeEnd, start + (long)partition.BlockCount * _blockSize);
      if (!isOwn)
        Reserve(start, volumeEnd, _freeBlocks.GetValueOrDefault(number), start);
    }
    Reserve(volumeEnd, _len, null, 0);
    return result;

    // Adds the unclaimed blocks between two places, except those that are free.
    void Reserve(long from, long to, byte[]? free, long origin) {
      to = Math.Min(to, _len);
      var next = sorted.BinarySearch(new(from, 0, DefragBlockKind.Free), Comparer<DefragBlockInfo>.Create(static (a, b) => a.Offset.CompareTo(b.Offset)));
      // A claim that starts earlier may reach into the range.
      for (var i = next = Math.Max(0, next < 0 ? ~next - 1 : next - 1); from < to; ++i) {
        var gapEnd = i < sorted.Count ? Math.Min(sorted[i].Offset, to) : to;
        if (gapEnd > from)
          AddUsed(from, gapEnd, free, origin);
        if (i >= sorted.Count)
          return;
        // The rest of a claim's last block is the slack of its owner.
        var claimEnd = sorted[i].Offset + sorted[i].Length;
        from = Math.Max(from, (claimEnd + _blockSize - 1) / _blockSize * _blockSize);
      }
    }

    void AddUsed(long from, long to, byte[]? free, long origin) {
      if (free is null) {
        result.Add(new(from, to - from, DefragBlockKind.MetadataReserved, FileName: "UDF blocks in use"));
        return;
      }
      for (var at = from; at < to;) {
        var run = at;
        while (at < to && !IsFree(free, (at - origin) / _blockSize))
          at += _blockSize;
        if (at > run)
          result.Add(new(run, Math.Min(at, to) - run, DefragBlockKind.MetadataReserved, FileName: "UDF blocks in use"));
        while (at < to && IsFree(free, (at - origin) / _blockSize))
          at += _blockSize;
      }
    }
  }

  /// <summary>
  /// Why the editors cannot change the volume in <paramref name="image"/>, or null. With
  /// <paramref name="geometryOnly"/> only the volume descriptors are looked at, for callers that
  /// ask once for every block they move.
  /// </summary>
  internal static string? FindEditObstacle(Stream image, bool geometryOnly = false) {
    using var reader = new UdfReader(image, leaveOpen: true, partitionMapsOnly: geometryOnly);
    image.Position = 0;
    return reader.EditObstacle;
  }
}
