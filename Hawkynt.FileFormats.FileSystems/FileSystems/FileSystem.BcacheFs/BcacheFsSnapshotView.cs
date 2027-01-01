#pragma warning disable CS1591
using System.Buffers.Binary;
using static FileSystem.BcacheFs.BcacheFsFormat;

namespace FileSystem.BcacheFs;

/// <summary>
/// Which keys of the trees with snapshots one subvolume sees.
/// </summary>
/// <remarks>
/// <c>docs/BCACHEFS-ON-DISK.md</c>, "Subvolumes and snapshots", is the specification this follows:
/// a key belongs to a node of the snapshot tree and is seen from that node and from every node
/// below it, unless a node nearer to the one looking has a key, or a whiteout, in its place.
/// </remarks>
internal sealed class BcacheFsSnapshotView {
  /// <summary>How far above the subvolume's own snapshot each snapshot it sees is.</summary>
  private readonly Dictionary<uint, int> _distance = [];

  internal BcacheFsSnapshotView(uint snapshot, IReadOnlyDictionary<uint, uint> parents) {
    for (var (at, distance) = (snapshot, 0); at != 0 && this._distance.TryAdd(at, distance); ++distance)
      at = parents.GetValueOrDefault(at);
  }

  /// <summary>The snapshot each snapshot was taken below; zero for the top of a tree.</summary>
  internal static Dictionary<uint, uint> Parents(IEnumerable<BcacheFsRawKey> snapshots) {
    var result = new Dictionary<uint, uint>();
    foreach (var key in snapshots)
      if (key.RawType == KeySnapshot && key.Value.Length >= 8 && key.Position.Offset <= uint.MaxValue)
        result[(uint)key.Position.Offset] = BinaryPrimitives.ReadUInt32LittleEndian(key.Value.AsSpan(4));
    return result;
  }

  /// <summary>Every position's nearest key, in key order, whiteouts among them left out. For every tree but extents.</summary>
  internal IEnumerable<BcacheFsRawKey> Select(IEnumerable<BcacheFsRawKey> sorted) {
    BcacheFsRawKey? nearest = null;
    foreach (var key in sorted) {
      if (!this._distance.TryGetValue(key.Position.Snapshot, out var distance)) continue;
      if (nearest != null && SamePlace(nearest, key)) {
        if (distance < this._distance[nearest.Position.Snapshot]) nearest = key;
        continue;
      }
      if (nearest is { } done && !IsWhiteout(done.RawType)) yield return done;
      nearest = key;
    }
    if (nearest is { } last && !IsWhiteout(last.RawType)) yield return last;
  }

  /// <summary>A piece of an extent key: the sectors from <paramref name="From"/> to <paramref name="To"/> of the file.</summary>
  internal readonly record struct Piece(BcacheFsRawKey Key, long From, long To);

  /// <summary>
  /// What one inode's extent keys leave visible. A key ends at its position and covers its size, so
  /// one of a nearer snapshot can hide a part of one of a further snapshot.
  /// </summary>
  internal IEnumerable<Piece> SelectExtents(IReadOnlyList<BcacheFsRawKey> keys) {
    var seen = keys.Where(k => this._distance.ContainsKey(k.Position.Snapshot)).ToList();
    if (seen.TrueForAll(k => k.Position.Snapshot == seen[0].Position.Snapshot))
      return seen.Where(static k => !IsWhiteout(k.RawType)).Select(static k => new Piece(k, Start(k), End(k)));

    var result = new List<Piece>();
    var covered = new SortedList<long, long>();
    var hidden = new HashSet<ulong>();
    foreach (var level in seen.GroupBy(k => this._distance[k.Position.Snapshot]).OrderBy(static g => g.Key)) {
      var own = level.ToList();
      foreach (var key in own)
        if (!IsWhiteout(key.RawType) && !hidden.Contains(key.Position.Offset))
          result.AddRange(Uncovered(covered, Start(key), End(key)).Select(r => new Piece(key, r.From, r.To)));
      foreach (var key in own) {
        hidden.Add(key.Position.Offset);
        Cover(covered, Start(key), End(key));
      }
    }
    return result;
  }

  private static List<(long From, long To)> Uncovered(SortedList<long, long> covered, long from, long to) {
    var result = new List<(long, long)>();
    for (var i = FirstEndingAfter(covered, from); i < covered.Count && covered.GetKeyAtIndex(i) < to && from < to; ++i) {
      if (covered.GetKeyAtIndex(i) > from) result.Add((from, covered.GetKeyAtIndex(i)));
      from = Math.Max(from, covered.GetValueAtIndex(i));
    }
    if (from < to) result.Add((from, to));
    return result;
  }

  private static void Cover(SortedList<long, long> covered, long from, long to) {
    if (from >= to) return;
    var i = FirstEndingAfter(covered, from - 1);
    while (i < covered.Count && covered.GetKeyAtIndex(i) <= to) {
      from = Math.Min(from, covered.GetKeyAtIndex(i));
      to = Math.Max(to, covered.GetValueAtIndex(i));
      covered.RemoveAt(i);
    }
    covered.Add(from, to);
  }

  /// <summary>The first range that ends behind <paramref name="at"/>; the ranges do not touch each other.</summary>
  private static int FirstEndingAfter(SortedList<long, long> covered, long at) {
    var (low, high) = (0, covered.Count);
    while (low < high) {
      var middle = (low + high) / 2;
      if (covered.GetValueAtIndex(middle) > at) high = middle;
      else low = middle + 1;
    }
    return low;
  }

  private static long End(BcacheFsRawKey key) => (long)key.Position.Offset;
  private static long Start(BcacheFsRawKey key) => (long)key.Position.Offset - key.Size;
  private static bool SamePlace(BcacheFsRawKey a, BcacheFsRawKey b)
    => a.Position.Inode == b.Position.Inode && a.Position.Offset == b.Position.Offset;

  internal static bool IsWhiteout(byte type) => type is KeyDeleted or KeyWhiteout
    or (byte)BcacheFsKeyType.HashWhiteout or (byte)BcacheFsKeyType.ExtentWhiteout;
}
