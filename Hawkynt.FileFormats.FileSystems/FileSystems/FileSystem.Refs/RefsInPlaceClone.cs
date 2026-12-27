using System.Buffers.Binary;
using System.Text;

namespace FileSystem.Refs;

/// <summary>
/// Makes an existing file a block clone of another one of the same length, in place: the
/// destination's directory row takes the source's extent entries (an integrity stream's cluster
/// checksums with them; on ReFS 3.7 entries in a page of their own are written over the entries
/// in the destination's page), the Block Refcount table (checkpoint root 6) counts one more owner for
/// every source cluster, and the clusters the destination held are released in the Medium Allocator.
/// </summary>
/// <remarks>
/// Refused before the first write: files that are not both held in their directory row with one
/// embedded extent leaf (or both with one extent page), lengths that differ or are not a whole number of clusters, sparse runs,
/// an integrity stream paired with a plain one, clusters either file already shares, a refcount
/// table of more than one page, without room for the new rows or indexing them by cluster, and an allocator that does not
/// show the clusters of both files the way Windows-formatted volumes do.
/// </remarks>
internal static class RefsInPlaceClone {

  /// <summary>
  /// A file's directory row. Its extent entries are embedded (<paramref name="Leaf"/>,
  /// <paramref name="Entries"/>) or in the page <paramref name="PageReference"/> points at.
  /// </summary>
  private sealed record Record(RefsBTreeRow Row, int CountField, int Leaf, List<RefsExtent>? Entries, int PageReference, bool Integrity, List<ulong> VirtualClusters);

  public static void Clone(Stream image, string sourcePath, string destinationPath) {
    ArgumentNullException.ThrowIfNull(image);
    if (!image.CanRead || !image.CanSeek || !image.CanWrite) throw new IOException("ReFS: the image must be readable, seekable and writable.");
    var source = Normalize(sourcePath);
    var destination = Normalize(destinationPath);
    if (source.Equals(destination, StringComparison.OrdinalIgnoreCase))
      throw new ArgumentException("ReFS: a block clone needs two different files.", nameof(destinationPath));

    var metadata = RefsMetadataReader.Open(image);
    var files = new RefsNamespaceReader(metadata).ReadAll();
    var from = Find(files, source);
    var to = Find(files, destination);
    if (from.Size != to.Size)
      throw new NotSupportedException($"ReFS: '{source}' and '{destination}' differ in length; only files of equal length are cloned.");
    if (from.Size <= 0 || from.Size % metadata.ClusterSize != 0)
      throw new NotSupportedException($"ReFS: '{source}' is not a whole number of clusters long; it is not cloned.");

    var fromRecord = ReadRecord(metadata, from, source);
    var toRecord = ReadRecord(metadata, to, destination);
    if (fromRecord.Integrity != toRecord.Integrity)
      throw new NotSupportedException($"ReFS: only one of '{source}' and '{destination}' is an integrity stream; they are not cloned.");

    if (fromRecord.Entries is null != toRecord.Entries is null)
      throw new NotSupportedException($"ReFS: only one of '{source}' and '{destination}' keeps its extents in a page of their own; they are not cloned.");

    var shared = fromRecord.VirtualClusters;
    var sharedPhysical = shared.Select(metadata.TranslateVirtualLcn).ToList();
    var released = toRecord.VirtualClusters.Select(metadata.TranslateVirtualLcn).ToList();
    if (sharedPhysical.Concat(released).Distinct().Count() != sharedPhysical.Count + released.Count)
      throw new NotSupportedException($"ReFS: '{source}' and '{destination}' already share clusters; they are not cloned.");
    var refcount = new RefsBlockRefcount(metadata);
    if (sharedPhysical.Concat(released).Any(lcn => refcount.IsSharedPhysicalRange(lcn, 1)))
      throw new NotSupportedException($"ReFS: '{source}' or '{destination}' shares clusters with another stream; they are not cloned.");

    var graph = new RefsMetadataGraph(image, metadata);
    var allocator = RefsAllocatorWriter.WindowsMedium(metadata, graph, [.. sharedPhysical, .. released])
      ?? throw new NotSupportedException("ReFS: the Medium Allocator does not show the files' clusters the way Windows-formatted volumes do; they are not cloned.");

    var value = toRecord.Row.Value.ToArray();
    fromRecord.Row.Value.AsSpan(fromRecord.CountField, 4).CopyTo(value.AsSpan(toRecord.CountField, 4));
    byte[]? extentPage = null;
    if (fromRecord.Entries is { } entries) {
      value = RefsExtentLeaf.Write(value, toRecord.Leaf, entries, destination);
    } else {
      // The entries (page+0x50 on) are the source's; the page header stays the destination's.
      extentPage = ReadExtentPage(metadata, toRecord, destination);
      ReadExtentPage(metadata, fromRecord, source).AsSpan(0x50).CopyTo(extentPage.AsSpan(0x50));
      RefsChecksum.RefreshPageReference(value.AsSpan(toRecord.PageReference, 0x30), extentPage);
    }
    if (!RefsPageEditor.CanReplaceValue(graph, toRecord.Row, value.Length))
      throw new NotSupportedException("ReFS: the directory page cannot take the rewritten row.");
    var (refcountPage, refcountBytes) = PlanRefcounts(metadata, graph, shared);

    // Everything is planned; the release still refuses before its own first write when an
    // allocator row would change form, so it goes first.
    try {
      allocator.SetAllocated(released, allocated: false);
    } catch (InvalidOperationException e) {
      throw new NotSupportedException("ReFS: " + e.Message, e);
    }
    graph.WritePage(refcountPage, refcountBytes);
    if (extentPage is not null) {
      var at = 0;
      foreach (var lcn in RefsExtentLeaf.IndirectPage(value)) {
        image.Position = checked((long)metadata.TranslateVirtualLcn(lcn) * metadata.ClusterSize);
        image.Write(extentPage, at, Math.Min(metadata.ClusterSize, extentPage.Length - at));
        at += metadata.ClusterSize;
      }
    }
    graph.RefreshChecksumPaths([refcountPage, RefsPageEditor.ReplaceValue(graph, toRecord.Row, value)]);
  }

  /// <summary>The Block Refcount root page with one more owner for every cluster of <paramref name="virtualClusters"/>.</summary>
  private static (ulong Page, byte[] Bytes) PlanRefcounts(RefsMetadataReader metadata, RefsMetadataGraph graph, IReadOnlyList<ulong> virtualClusters) {
    var root = metadata.Roots[6];
    if (root.Lcns.Count == 0) throw new NotSupportedException("ReFS: the volume has no Block Refcount table.");
    var head = metadata.TranslateVirtualLcn(root.Lcns[0]);
    var page = graph.ReadPage(head);
    // Throws for a table of more than one page.
    var rows = RefsPageEditor.ReadRows(page).Rows.ToList();
    // Windows Server 2025 turns the node into this form (flag 0x0800, index words holding the
    // row's first cluster relative to the node's +0x18) when it adds a row; it also accepts rows
    // in the form of the empty page, which is the one written here.
    var node = 0x50 + BinaryPrimitives.ReadInt32LittleEndian(page.AsSpan(0x50));
    var keyedIndex = (BinaryPrimitives.ReadUInt32LittleEndian(page.AsSpan(node + 0x0C)) & 0x0800) != 0;
    const ulong span = RefsBlockRefcountCodec.EntriesPerRow;
    foreach (var range in virtualClusters.GroupBy(static v => v & ~(span - 1)).OrderBy(static g => g.Key)) {
      var owners = range.ToDictionary(v => (int)(v - range.Key), static _ => 1);
      var key = RefsBlockRefcountCodec.BuildKey(range.Key);
      var at = rows.FindIndex(r => r.Key.AsSpan().SequenceEqual(key));
      if (at >= 0) {
        rows[at] = rows[at] with { Value = RefsBlockRefcountCodec.AddCloneReferences(rows[at].Value, owners) };
        continue;
      }
      if (keyedIndex)
        throw new NotSupportedException("ReFS: the Block Refcount page indexes its rows by cluster (ReFS 3.14); a row is not added to it.");
      var fresh = RefsBlockRefcountCodec.AddCloneReferences(RefsBlockRefcountCodec.BuildFreshValue(range.Key), owners);
      var position = rows.FindIndex(r => BinaryPrimitives.ReadUInt64LittleEndian(r.Key) > range.Key);
      rows.Insert(position < 0 ? rows.Count : position, new RefsPageEditor.LiveRow(0xFFFF0000U, 0, 0, key, fresh, KeyInValue: true));
    }
    try {
      return (head, RefsPageEditor.PackRows(page, rows));
    } catch (InvalidOperationException e) {
      throw new NotSupportedException("ReFS: the Block Refcount page has no room for the clone's rows.", e);
    }
  }

  private static byte[] ReadExtentPage(RefsMetadataReader metadata, Record record, string path)
    => metadata.TryReadReferencedPage(new RefsPageReference(RefsExtentLeaf.IndirectPage(record.Row.Value)), virtualAddresses: true)
      ?? throw new NotSupportedException($"ReFS: the extent page of '{path}' was not found; it is not cloned.");

  private static Record ReadRecord(RefsMetadataReader metadata, RefsFileRecord file, string path) {
    if (file.IsResident || file.Extents.Count == 0) throw new NotSupportedException($"ReFS: '{path}' is not an extent-backed file.");
    if (file.Extents.Any(static e => e.IsSparse)) throw new NotSupportedException($"ReFS: '{path}' has sparse runs; it is not cloned.");
    var slash = path.LastIndexOf('/');
    var name = path[(slash + 1)..];
    var directory = RefsInPlaceRename.ResolveDirectoryRoot(metadata, slash < 0 ? "" : path[..slash]);
    var row = RefsDirectoryTree.Open(metadata, directory).Rows.SingleOrDefault(r => r.Key.Length == 4 + name.Length * 2
        && BinaryPrimitives.ReadUInt16LittleEndian(r.Key) == 0x30 && BinaryPrimitives.ReadUInt16LittleEndian(r.Key.AsSpan(2)) == 1
        && string.Equals(Encoding.Unicode.GetString(r.Key, 4, r.Key.Length - 4), name, StringComparison.OrdinalIgnoreCase))
      ?? throw new NotSupportedException($"ReFS: '{path}' is not a file held in its directory row.");

    var size = (ulong)file.Size;
    var value = row.Value;
    var block = RefsInPlaceResize.FindOnce(value, [size, size, size, size], 0x68);
    if (block < 0 || BinaryPrimitives.ReadUInt32LittleEndian(value.AsSpan(block - 0x10, 4)) != (uint)file.Extents.Count)
      throw new NotSupportedException($"ReFS: the data attribute sizes of '{path}' were not found exactly once.");
    var reference = RefsExtentLeaf.IndirectReference(value);
    var leaf = reference < 0 ? RefsExtentLeaf.Find(value, (uint)file.Extents.Count) : -1;
    var entries = leaf > block ? RefsExtentLeaf.Read(value, leaf) : null;
    if (entries is null && reference < block)
      throw new NotSupportedException($"ReFS: the extent table of '{path}' is not one leaf this editor rewrites.");

    var extents = file.Extents.OrderBy(static e => e.FileVcn).ToList();
    var integrity = extents[0].Flags >> 16 != 0x18;
    var clusters = new List<ulong>();
    foreach (var extent in extents) {
      if (extent.Flags >> 16 != (integrity ? 0x18 + 4 * extent.ClusterCount : 0x18))
        throw new NotSupportedException($"ReFS: '{path}' has extent entries of a shape this editor does not clone.");
      if (extent.FileVcn != (uint)clusters.Count) throw new NotSupportedException($"ReFS: the extents of '{path}' leave a gap.");
      for (uint i = 0; i < extent.ClusterCount; ++i) clusters.Add(extent.VirtualLcn + i);
    }
    if ((ulong)clusters.Count * (ulong)metadata.ClusterSize != size) throw new NotSupportedException($"ReFS: the extents of '{path}' do not cover exactly its length.");
    return new Record(row, block - 0x10, leaf, entries, reference, integrity, clusters);
  }

  private static RefsFileRecord Find(IReadOnlyList<RefsFileRecord> files, string path) {
    var file = RefsNamespaceLookup.FindUnique(files, path) ?? throw new FileNotFoundException($"ReFS: '{path}' does not exist.", path);
    return file.IsDirectory ? throw new NotSupportedException($"ReFS: '{path}' is a directory.") : file;
  }

  private static string Normalize(string path) {
    ArgumentException.ThrowIfNullOrWhiteSpace(path);
    return path.Replace('\\', '/').Trim('/');
  }
}
