using System.Buffers.Binary;

namespace FileSystem.Refs;

/// <summary>One extent entry of an embedded extent leaf; <see cref="Crcs"/> holds an integrity stream's per-cluster CRC32C values.</summary>
internal sealed record RefsExtent(ulong Vlcn, uint Flags, uint Vcn, uint Run, uint[]? Crcs) {
  public bool IsIntegrity => this.Crcs is not null;

  /// <summary>The entry's size: 24 bytes, plus 4 per cluster for an integrity stream.</summary>
  public int Size => 0x18 + (this.Crcs is null ? 0 : 4 * this.Crcs.Length);
}

/// <summary>
/// The embedded extent leaf a file record holds in its directory row, as Windows Server 2022
/// (ReFS 3.7) and 2025 (ReFS 3.14) write it (measured on volumes they formatted and edited):
/// <list type="bullet">
/// <item>header [data start 0x28, data end, free, flags, index start, count, …, index end at
/// +0x20], flags 0x0600 on 3.7 and 0x0E00 on 3.14;</item>
/// <item>entries from +0x28, each 8-byte aligned: [VLCN u64, flags u32 (entry size in the high
/// half), VCN u32, u32 0, cluster count u32], an integrity stream's entry followed by the
/// CRC32C of each of its clusters (entry size 0x18 + 4 × count);</item>
/// <item>an index of one u32 per entry ending at the index end: offset | 0xFFFF0000 on 3.7,
/// offset | VCN &lt;&lt; 16 on 3.14.</item>
/// </list>
/// A 3.7 leaf keeps its size and the entries take its free space. A 3.14 leaf is sized to fit:
/// index end = max(0x70, align8(data end + 4 × count)), and the record around it grows or
/// shrinks with it — the attribute row holding the leaf (row size and value length) and the
/// record's node (data end, index start, index end) — so the directory row's value changes
/// length, as on Windows-written volumes.
/// </summary>
internal static class RefsExtentLeaf {
  private const uint Legacy = 0x0600;
  private const uint Current = 0x0E00;

  /// <summary>The offset of the one leaf holding <paramref name="count"/> entries, or -1 when there is none or more than one.</summary>
  public static int Find(byte[] value, uint count) {
    var found = -1;
    for (var p = 0x80; p + 0x28 <= value.Length; p += 4) {
      if (U32(value, p) != 0x28 || U32(value, p + 12) is not (Legacy or Current) || U32(value, p + 20) != count) continue;
      var end = U32(value, p + 4);
      var free = U32(value, p + 8);
      var indexStart = U32(value, p + 16);
      var indexEnd = U32(value, p + 0x20);
      // Free counts the bytes no live entry or index word takes: Windows leaves the bytes of
      // entries it moved behind in the data area, so it can exceed index start - data end.
      if (end < 0x28 || end > indexStart || indexStart != indexEnd - count * 4 || free < indexStart - end || free > indexStart - 0x28 || p + indexEnd > value.Length) continue;
      if (found >= 0) return -1;
      found = p;
    }
    return found;
  }

  /// <summary>The entries in index (file) order, or null when one is of a shape this editor does not rewrite.</summary>
  public static List<RefsExtent>? Read(byte[] value, int leaf) {
    var end = (int)U32(value, leaf + 4);
    var count = (int)U32(value, leaf + 20);
    var indexStart = (int)U32(value, leaf + 16);
    var entries = new List<RefsExtent>(count);
    for (var i = 0; i < count; ++i) {
      var at = (int)(U32(value, leaf + indexStart + i * 4) & 0xFFFF);
      if (at < 0x28 || at + 0x18 > end) return null;
      var e = leaf + at;
      var flags = U32(value, e + 8);
      var run = U32(value, e + 20);
      var size = (int)(flags >> 16);
      if (U32(value, e + 16) != 0) return null;
      uint[]? crcs = null;
      if (size != 0x18) {
        if (size != 0x18 + 4 * (long)run || at + size > end) return null;
        crcs = new uint[run];
        for (var c = 0; c < run; ++c) crcs[c] = U32(value, e + 0x18 + 4 * c);
      }
      entries.Add(new RefsExtent(U64(value, e), flags, U32(value, e + 12), run, crcs));
    }
    return entries;
  }

  /// <summary>
  /// <paramref name="value"/> with the leaf at <paramref name="leaf"/> holding
  /// <paramref name="entries"/>; a new array when the leaf (ReFS 3.14) changes size. Refused
  /// when a 3.7 leaf has no room or a 3.14 record is not laid out as described above.
  /// </summary>
  /// <summary>Whether a ReFS 3.7 leaf (fixed size) at <paramref name="leaf"/> holds <paramref name="entries"/>.</summary>
  public static bool FitsLegacy(byte[] value, int leaf, IReadOnlyList<RefsExtent> entries)
    => U32(value, leaf + 12) != Legacy || 0x28 + Pack(entries).Body.Count + entries.Count * 4 <= (int)U32(value, leaf + 0x20);

  /// <summary>
  /// An extent page as Windows Server 2022 (ReFS 3.7) writes the entries that outgrew an
  /// integrity stream's record (measured by having it grow a 64 KiB file to 300 000 bytes, and on
  /// a 1 MiB file it wrote): the directory page's header (0x00..0x50: signature, clock, table id
  /// = the directory's object, …; the self reference is the caller's to stamp), the node offset 8
  /// at 0x50, and at 0x58 a leaf node (flags 0x0400) running to the page's end holding the same
  /// entries an embedded leaf holds, each 8-byte aligned, with an index of offset | 0xFFFF0000.
  /// Null when they do not fit one page.
  /// </summary>
  public static byte[]? BuildPage(ReadOnlySpan<byte> directoryPageHeader, IReadOnlyList<RefsExtent> entries, int pageSize) {
    const int node = 0x58;
    var (body, offsets) = Pack(entries);
    var indexEnd = pageSize - node;
    var indexStart = indexEnd - entries.Count * 4;
    var dataEnd = 0x28 + body.Count;
    if (dataEnd > indexStart) return null;
    var page = new byte[pageSize];
    directoryPageHeader[..0x50].CopyTo(page);
    W32(page, 0x50, 8);
    W32(page, node, 0x28);
    W32(page, node + 4, (uint)dataEnd);
    W32(page, node + 8, (uint)(indexStart - dataEnd));
    W32(page, node + 12, 0x0400);
    W32(page, node + 16, (uint)indexStart);
    W32(page, node + 20, (uint)entries.Count);
    W32(page, node + 0x20, (uint)indexEnd);
    body.CopyTo(page, node + 0x28);
    for (var i = 0; i < entries.Count; ++i) W32(page, node + indexStart + i * 4, (uint)offsets[i] | 0xFFFF0000u);
    return page;
  }

  /// <summary>
  /// <paramref name="value"/> with the ReFS 3.7 leaf at <paramref name="leaf"/> turned into the
  /// inner node Windows Server 2022 leaves in the record once the entries live in an extent page:
  /// node flags 0x0701, one row — 0x40 bytes, the empty end key (key length 0, flags 2) and the
  /// page's reference (0x30 bytes: four virtual LCNs, checksum descriptor, CRC64) — at 0x28, its
  /// index word 0xFFFF0028 at the node's end; the node keeps its size and the rest is zeroed.
  /// </summary>
  public static byte[] WriteIndirect(byte[] value, int leaf, ReadOnlySpan<byte> reference) {
    if (U32(value, leaf + 12) != Legacy || reference.Length != 0x30)
      throw new NotSupportedException("ReFS: only a ReFS 3.7 leaf moves its entries to a page of their own.");
    var indexEnd = (int)U32(value, leaf + 0x20);
    const int rowSize = 0x40;
    var indexStart = indexEnd - 4;
    if (0x28 + rowSize > indexStart) throw new NotSupportedException("ReFS: the record's extent node has no room for a page reference.");
    var result = value.ToArray();
    result.AsSpan(leaf + 0x28, indexEnd - 0x28).Clear();
    W32(result, leaf + 4, 0x28 + rowSize);
    W32(result, leaf + 8, (uint)(indexStart - 0x28 - rowSize));
    W32(result, leaf + 12, Legacy | 0x101);
    W32(result, leaf + 16, (uint)indexStart);
    W32(result, leaf + 20, 1);
    var row = leaf + 0x28;
    W32(result, row, rowSize);
    BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(row + 4), 0x10);
    BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(row + 6), 0);
    BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(row + 8), 2);
    BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(row + 10), 0x10);
    BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(row + 12), 0x30);
    reference.CopyTo(result.AsSpan(row + 0x10));
    W32(result, leaf + indexStart, 0xFFFF0028u);
    return result;
  }

  /// <summary>
  /// The virtual LCNs of the extent page a ReFS 3.7 record references (see
  /// <see cref="WriteIndirect"/>), or an empty list when its extents are embedded.
  /// </summary>
  public static IReadOnlyList<ulong> IndirectPage(byte[] value)
    => IndirectReference(value) is var at && at < 0 ? []
      : Enumerable.Range(0, 4).Select(i => U64(value, at + i * 8)).Where(static v => v != 0).ToList();

  /// <summary>The offset of that page's reference (0x30 bytes) in the record, or -1 when its extents are embedded.</summary>
  public static int IndirectReference(byte[] value) {
    for (var p = 0x80; p + 0x28 <= value.Length; p += 4) {
      if (U32(value, p) != 0x28 || U32(value, p + 12) != (Legacy | 0x101) || U32(value, p + 20) != 1) continue;
      var indexStart = (int)U32(value, p + 16);
      if (p + indexStart + 4 > value.Length) continue;
      var row = p + (int)(U32(value, p + indexStart) & 0xFFFF);
      if (row + 16 > value.Length) continue;
      var valueOffset = BinaryPrimitives.ReadUInt16LittleEndian(value.AsSpan(row + 10));
      var valueLength = BinaryPrimitives.ReadUInt16LittleEndian(value.AsSpan(row + 12));
      if (valueLength < 0x20 || row + valueOffset + valueLength > value.Length) continue;
      return row + valueOffset;
    }
    return -1;
  }

  /// <summary>The entries serialized from data offset 0x28, each 8-byte aligned, and their offsets.</summary>
  private static (List<byte> Body, List<int> Offsets) Pack(IReadOnlyList<RefsExtent> entries) {
    var body = new List<byte>();
    var offsets = new List<int>(entries.Count);
    foreach (var entry in entries) {
      offsets.Add(0x28 + body.Count);
      var bytes = new byte[(entry.Size + 7) & ~7];
      W64(bytes, 0, entry.Vlcn);
      W32(bytes, 8, (entry.Flags & 0xFFFF) | (uint)entry.Size << 16);
      W32(bytes, 12, entry.Vcn);
      W32(bytes, 20, entry.Run);
      if (entry.Crcs is { } crcs)
        for (var c = 0; c < crcs.Length; ++c) W32(bytes, 0x18 + 4 * c, crcs[c]);
      body.AddRange(bytes);
    }
    return (body, offsets);
  }

  public static byte[] Write(byte[] value, int leaf, IReadOnlyList<RefsExtent> entries, string name) {
    var flags = U32(value, leaf + 12);
    var oldIndexEnd = (int)U32(value, leaf + 0x20);
    var (body, offsets) = Pack(entries);
    var dataEnd = 0x28 + body.Count;
    var indexBytes = entries.Count * 4;
    int indexEnd;
    if (flags == Legacy) {
      indexEnd = oldIndexEnd;
      if (dataEnd + indexBytes > indexEnd)
        throw new NotSupportedException($"ReFS: the extent table of '{name}' has no room for its entries in the record.");
    } else {
      indexEnd = Math.Max(0x70, (dataEnd + indexBytes + 7) & ~7);
      if (entries.Any(static e => e.Vcn > 0xFFFF))
        throw new NotSupportedException($"ReFS: the extent table of '{name}' reaches past what its index records.");
    }
    var leafBytes = new byte[indexEnd];
    value.AsSpan(leaf, 0x28).CopyTo(leafBytes);
    body.CopyTo(leafBytes, 0x28);
    var indexStart = indexEnd - indexBytes;
    W32(leafBytes, 4, (uint)dataEnd);
    W32(leafBytes, 8, (uint)(indexStart - dataEnd));
    W32(leafBytes, 16, (uint)indexStart);
    W32(leafBytes, 20, (uint)entries.Count);
    W32(leafBytes, 0x20, (uint)indexEnd);
    for (var i = 0; i < entries.Count; ++i)
      W32(leafBytes, indexStart + i * 4, (uint)offsets[i] | (flags == Legacy ? 0xFFFF0000u : entries[i].Vcn << 16));

    var delta = indexEnd - oldIndexEnd;
    if (delta == 0) {
      var same = value.ToArray();
      leafBytes.CopyTo(same, leaf);
      return same;
    }
    // ReFS 3.14: the attribute row holding the leaf and the record's node move with it.
    var node = (int)U32(value, 0);
    if (node < 0x18 || node + 0x28 > value.Length || U32(value, node) != 0x28)
      throw new NotSupportedException($"ReFS: the record of '{name}' is not laid out as this editor expects.");
    var nodeIndexStart = (int)U32(value, node + 16);
    var nodeCount = (int)U32(value, node + 20);
    var nodeIndexEnd = (int)U32(value, node + 0x20);
    if (node + nodeIndexEnd != value.Length || nodeIndexStart + nodeCount * 4 != nodeIndexEnd)
      throw new NotSupportedException($"ReFS: the record of '{name}' is not laid out as this editor expects.");
    var holder = -1;
    for (var i = 0; i < nodeCount; ++i) {
      var r = node + (int)(U32(value, node + nodeIndexStart + i * 4) & 0xFFFF);
      if (r <= node || r + 16 > value.Length || r >= leaf) continue;
      var valueOffset = BinaryPrimitives.ReadUInt16LittleEndian(value.AsSpan(r + 10));
      var valueLength = BinaryPrimitives.ReadUInt16LittleEndian(value.AsSpan(r + 12));
      if (r + valueOffset + valueLength == leaf + oldIndexEnd && U32(value, r) == (uint)((valueOffset + valueLength + 7) & ~7)) holder = r;
    }
    if (holder < 0) throw new NotSupportedException($"ReFS: the extent leaf of '{name}' does not close its attribute row.");

    var result = new byte[value.Length + delta];
    value.AsSpan(0, leaf).CopyTo(result);
    leafBytes.CopyTo(result, leaf);
    value.AsSpan(leaf + oldIndexEnd).CopyTo(result.AsSpan(leaf + indexEnd));
    W32(result, holder, (uint)((int)U32(result, holder) + delta));
    BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(holder + 12), checked((ushort)(BinaryPrimitives.ReadUInt16LittleEndian(result.AsSpan(holder + 12)) + delta)));
    W32(result, node + 4, (uint)((int)U32(result, node + 4) + delta));
    W32(result, node + 16, (uint)(nodeIndexStart + delta));
    W32(result, node + 0x20, (uint)(nodeIndexEnd + delta));
    for (var i = 0; i < nodeCount; ++i) {
      var p = node + nodeIndexStart + delta + i * 4;
      var entry = U32(result, p);
      if (node + (int)(entry & 0xFFFF) > holder) W32(result, p, entry + (uint)delta);
    }
    return result;
  }

  /// <summary>The CRC32C of each cluster of <paramref name="data"/>, the last one padded with zeros as it is written.</summary>
  public static uint[] ClusterCrcs(byte[] data, int clusterSize, long firstCluster, int clusters) {
    var crcs = new uint[clusters];
    var buffer = new byte[clusterSize];
    for (var i = 0; i < clusters; ++i) {
      Array.Clear(buffer);
      var offset = (firstCluster + i) * clusterSize;
      if (offset < data.LongLength) data.AsSpan((int)offset, (int)Math.Min(clusterSize, data.LongLength - offset)).CopyTo(buffer);
      crcs[i] = RefsChecksum.Crc32C(buffer);
    }
    return crcs;
  }

  /// <summary>Writes <paramref name="data"/> over <paramref name="clusters"/> in whole clusters, the last one padded with zeros.</summary>
  public static void WritePadded(Stream image, int clusterSize, IReadOnlyList<ulong> clusters, byte[] data) {
    var buffer = new byte[clusterSize];
    for (var i = 0; i < clusters.Count; ++i) {
      Array.Clear(buffer);
      var offset = (long)i * clusterSize;
      if (offset < data.LongLength) data.AsSpan((int)offset, (int)Math.Min(clusterSize, data.LongLength - offset)).CopyTo(buffer);
      image.Position = (long)clusters[i] * clusterSize;
      image.Write(buffer);
    }
    image.Flush();
  }

  private static uint U32(byte[] b, int o) => BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(o, 4));
  private static ulong U64(byte[] b, int o) => BinaryPrimitives.ReadUInt64LittleEndian(b.AsSpan(o, 8));
  private static void W32(byte[] b, int o, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(o, 4), v);
  private static void W64(byte[] b, int o, ulong v) => BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(o, 8), v);
}
