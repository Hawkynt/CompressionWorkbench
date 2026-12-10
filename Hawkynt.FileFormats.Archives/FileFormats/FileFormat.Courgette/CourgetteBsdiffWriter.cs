namespace FileFormat.Courgette;

/// <summary>
/// Writes GBSDIF42 deltas (layout in <c>docs/COURGETTE-ON-DISK.md</c>). Our own matcher: exact
/// matches found through a hash of 8-byte windows of the old file, literal bytes in between,
/// every difference zero. The result is larger than bsdiff's but any GBSDIF42 reader applies it.
/// </summary>
internal static class CourgetteBsdiffWriter {
  private const int Window = 8;
  private const int MaxCandidates = 32;

  public static void Write(ReadOnlySpan<byte> old, ReadOnlySpan<byte> target, SinkStream output) {
    output.Write(CourgetteBsdiff.Tag);
    output.WriteVarint32((uint)old.Length);
    output.WriteVarint32(CourgetteBsdiff.Checksum(old));
    output.WriteVarint32((uint)target.Length);

    var steps = FindMatches(old, target);
    var body = new SinkStreamSet();
    body.Init(6);
    var takeCounts = body.Stream(0);
    var literalCounts = body.Stream(1);
    var cursorMoves = body.Stream(2);
    var literals = body.Stream(5);

    // Matches are exact, so the difference sequence is one run of zeros covering every taken byte.
    long totalTaken = 0;
    long cursor = 0;
    for (var i = 0; i <= steps.Count; ++i) {
      // Step i takes match i-1 (nothing for the first step), then the literal gap up to match i.
      var take = i == 0 ? 0 : steps[i - 1].Length;
      var gapStart = i == 0 ? 0 : steps[i - 1].TargetStart + steps[i - 1].Length;
      var gapEnd = i == steps.Count ? target.Length : steps[i].TargetStart;
      var nextOld = i == steps.Count ? cursor + take : steps[i].OldStart;

      takeCounts.WriteVarint32((uint)take);
      literalCounts.WriteVarint32((uint)(gapEnd - gapStart));
      literals.Write(target[gapStart..gapEnd]);
      cursor += take;
      cursorMoves.WriteVarint32Signed((int)(nextOld - cursor));
      cursor = nextOld;
      totalTaken += take;
    }

    body.Stream(3).WriteVarint32((uint)totalTaken);
    body.CopyTo(output);
  }

  private readonly record struct Match(int TargetStart, int OldStart, int Length);

  private static List<Match> FindMatches(ReadOnlySpan<byte> old, ReadOnlySpan<byte> target) {
    var matches = new List<Match>();
    if (old.Length < Window || target.Length < Window)
      return matches;

    var index = new Dictionary<ulong, List<int>>();
    for (var i = 0; i + Window <= old.Length; ++i) {
      var key = Key(old, i);
      if (!index.TryGetValue(key, out var list))
        index[key] = list = [];
      if (list.Count < MaxCandidates)
        list.Add(i);
    }

    var j = 0;
    var expectedOld = 0;
    while (j + Window <= target.Length) {
      if (!index.TryGetValue(Key(target, j), out var candidates)) {
        ++j;
        continue;
      }

      int bestOld = -1, bestLength = 0;
      foreach (var candidate in candidates) {
        var length = 0;
        while (candidate + length < old.Length && j + length < target.Length && old[candidate + length] == target[j + length])
          ++length;
        // Prefer the continuation of the previous match on ties: it costs no cursor move.
        if (length > bestLength || (length == bestLength && candidate == expectedOld)) {
          bestLength = length;
          bestOld = candidate;
        }
      }

      if (bestLength < Window) {
        ++j;
        continue;
      }

      matches.Add(new(j, bestOld, bestLength));
      j += bestLength;
      expectedOld = bestOld + bestLength;
    }

    return matches;
  }

  private static ulong Key(ReadOnlySpan<byte> data, int at) => BitConverter.ToUInt64(data.Slice(at, Window));
}
