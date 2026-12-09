using System.Buffers.Binary;
using System.Text;

namespace FileSystem.Refs;

/// <summary>
/// Replaces the contents of a file ReFS 3.14 keeps in its directory row (resident), the way
/// Windows Server 2025 does it — measured by having it grow an 8-byte file of the test tree's
/// "many" directory to 1 500 bytes: the row's value is rewritten at the new length and nothing
/// else on the volume changes.
/// <list type="bullet">
/// <item>the record: value+0x58 size and value+0x60 allocated size (both the content length),
/// the modification, change and access times (0x30, 0x38, 0x40) set to now;</item>
/// <item>the record's node (offset at value+0): one row, data end = 0x28 + row size, the index
/// (one word, 0xFFFF0028) 4 bytes after it, the node closing the value;</item>
/// <item>that row: a 16-byte key whose first u32 is the row value's length and whose bytes 8..13
/// are 0x80000001, 0x80 (the data attribute); the row value [u32 0, then a header of 0x38 bytes:
/// u32 0x30 + content length, 0x0C, 0x30, …, the content length four times at +0x14, +0x1C,
/// +0x24, +0x2C, …], then the content, the value being 0x3C + content length bytes and the row
/// 8-byte aligned.</item>
/// </list>
/// </summary>
/// <remarks>
/// Refused before anything is written: records of another shape, contents beyond
/// <see cref="MaxResident"/> bytes (where Windows stops keeping files in their rows), an empty
/// result, and a directory page without room for the longer row.
/// </remarks>
internal static class RefsInPlaceResident {
  /// <summary>The largest content kept in the row (bytes).</summary>
  public const int MaxResident = 1500;

  internal sealed record Plan(RefsBTreeRow Row, byte[] NewValue);

  /// <summary>Whether <paramref name="path"/> names a file kept in its row on a ReFS 3.14 volume.</summary>
  public static bool Applies(RefsMetadataReader metadata, string path) {
    if (metadata.Header.MinorVersion < 14) return false;
    var normalized = path.Replace('\\', '/').Trim('/');
    var file = new RefsNamespaceReader(metadata).ReadAll()
      .SingleOrDefault(f => string.Equals(f.Path, normalized, StringComparison.OrdinalIgnoreCase));
    return file is { IsDirectory: false, IsResident: true };
  }

  public static Plan Prepare(RefsMetadataReader metadata, RefsMetadataGraph graph, string path, byte[] data) {
    var normalized = path.Replace('\\', '/').Trim('/');
    if (data.Length == 0) throw new NotSupportedException($"ReFS: emptying '{normalized}' is not made in place.");
    if (data.Length > MaxResident)
      throw new NotSupportedException($"ReFS: '{normalized}' would grow past what ReFS keeps in a directory row ({MaxResident} bytes); moving it out of its row is not made in place.");
    var parent = normalized.Contains('/') ? normalized[..normalized.LastIndexOf('/')] : "";
    var name = normalized[(normalized.LastIndexOf('/') + 1)..];
    var rows = RefsDirectoryTree.Open(metadata, RefsInPlaceRename.ResolveDirectoryRoot(metadata, parent)).Rows;
    var row = rows.SingleOrDefault(r => r.Key.Length == 4 + name.Length * 2 && BinaryPrimitives.ReadUInt16LittleEndian(r.Key) == 0x30
        && BinaryPrimitives.ReadUInt16LittleEndian(r.Key.AsSpan(2)) == 1
        && string.Equals(Encoding.Unicode.GetString(r.Key, 4, r.Key.Length - 4), name, StringComparison.OrdinalIgnoreCase))
      ?? throw new NotSupportedException($"ReFS: '{normalized}' is not a file held in its directory row.");
    var value = Rewrite(row.Value, data, (ulong)DateTime.UtcNow.ToFileTimeUtc())
      ?? throw new NotSupportedException($"ReFS: the record of '{normalized}' is not laid out as this editor expects.");
    if (!RefsPageEditor.CanReplaceValue(graph, row, value.Length))
      throw new NotSupportedException("ReFS: the directory page cannot take the rewritten row.");
    return new Plan(row, value);
  }

  public static void Apply(RefsMetadataGraph graph, Plan plan)
    => graph.RefreshChecksumPaths([RefsPageEditor.ReplaceValue(graph, plan.Row, plan.NewValue)]);

  /// <summary>The record <paramref name="value"/> holding <paramref name="data"/>; null when it is not laid out as described.</summary>
  internal static byte[]? Rewrite(byte[] value, byte[] data, ulong now) {
    if (value.Length < 0xC0) return null;
    var node = (int)U32(value, 0);
    if (node < 0x68 || node + 0x28 > value.Length || U32(value, node) != 0x28 || U32(value, node + 20) != 1) return null;
    var dataEnd = (int)U32(value, node + 4);
    var indexStart = (int)U32(value, node + 16);
    var indexEnd = (int)U32(value, node + 0x20);
    if (indexEnd != indexStart + 4 || indexStart < dataEnd || node + indexEnd != value.Length) return null;
    var indexWord = U32(value, node + indexStart);
    if ((indexWord & 0xFFFF) != 0x28) return null;
    var row = node + 0x28;
    var rowSize = (int)U32(value, row);
    var keyOffset = U16(value, row + 4);
    var keyLength = U16(value, row + 6);
    var valueOffset = U16(value, row + 10);
    var valueLength = U16(value, row + 12);
    if (keyOffset != 0x10 || keyLength != 0x10 || valueOffset != 0x20 || 0x28 + rowSize != dataEnd || row + rowSize > value.Length) return null;
    var key = row + keyOffset;
    if (U32(value, key) != valueLength || U32(value, key + 8) != 0x80000001 || value[key + 12] != 0x80 || value[key + 13] != 0) return null;
    var attribute = row + valueOffset;
    var header = attribute + 4;
    var oldSize = U64(value, 0x58);
    if (U32(value, attribute) != 0 || U32(value, header + 4) != 0x0C || U32(value, header + 8) != 0x30
        || U32(value, header) != 0x30 + oldSize || valueLength != 0x3C + oldSize || U64(value, 0x60) != oldSize) return null;
    foreach (var at in (int[])[0x14, 0x1C, 0x24, 0x2C])
      if (U64(value, header + at) != oldSize) return null;

    var size = (uint)data.Length;
    var newValueLength = 0x3C + (int)size;
    var newRowSize = (0x20 + newValueLength + 7) & ~7;
    var gap = indexStart - dataEnd;
    var newDataEnd = 0x28 + newRowSize;
    var newIndexStart = newDataEnd + gap;
    var newIndexEnd = newIndexStart + 4;
    var result = new byte[node + newIndexEnd];
    value.AsSpan(0, row + 0x20 + 0x3C).CopyTo(result);
    W64(result, 0x58, size);
    W64(result, 0x60, size);
    foreach (var at in (int[])[0x30, 0x38, 0x40]) W64(result, at, now);
    W32(result, node + 4, (uint)newDataEnd);
    W32(result, node + 8, (uint)gap);
    W32(result, node + 16, (uint)newIndexStart);
    W32(result, node + 0x20, (uint)newIndexEnd);
    W32(result, row, (uint)newRowSize);
    BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(row + 12), checked((ushort)newValueLength));
    W32(result, key, (uint)newValueLength);
    W32(result, header, 0x30 + size);
    foreach (var at in (int[])[0x14, 0x1C, 0x24, 0x2C]) W64(result, header + at, size);
    data.CopyTo(result, header + 0x38);
    W32(result, node + newIndexStart, indexWord);
    return result;
  }

  private static ushort U16(byte[] b, int o) => BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(o, 2));
  private static uint U32(byte[] b, int o) => BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(o, 4));
  private static ulong U64(byte[] b, int o) => BinaryPrimitives.ReadUInt64LittleEndian(b.AsSpan(o, 8));
  private static void W32(byte[] b, int o, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(o, 4), v);
  private static void W64(byte[] b, int o, ulong v) => BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(o, 8), v);
}
