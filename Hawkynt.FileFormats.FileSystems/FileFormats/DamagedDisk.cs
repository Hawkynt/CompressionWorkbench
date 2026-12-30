namespace Hawkynt.FileFormats.FileSystems;

/// <summary>A guest disk whose container may lack part of it. What is lost reads as zeros.</summary>
internal interface IDamageableDisk {
  /// <summary>What the container lacks of the guest disk; <see langword="null"/> when it has all of it.</summary>
  string? Damage { get; }

  /// <summary>Whether a read since the disk was opened touched something that is lost.</summary>
  bool HasReadLostData { get; }
}

/// <summary>Extracts from a damaged virtual disk what is still there, and then says that it is damaged.</summary>
internal static class DamagedDisk {
  /// <summary>Runs <paramref name="extract"/>, then reports the damage of <paramref name="disk"/>.</summary>
  /// <remarks>A caller that asks for some files only hears of the damage when it lies in what was read for them.</remarks>
  /// <exception cref="InvalidDataException">The disk is damaged; what can be read is written all the same.</exception>
  public static void Extract(string format, IDamageableDisk disk, string[]? files, Action extract) {
    if (disk.Damage is not { } damage) {
      extract();
      return;
    }

    try {
      extract();
    } catch (Exception e) when (e is InvalidDataException or NotSupportedException) {
      throw Error(e);
    }
    if (files is not { Length: > 0 } || disk.HasReadLostData)
      throw Error(null);

    InvalidDataException Error(Exception? inner)
      => new($"{format}: the image is damaged: {damage}. What can be read of it is written; lost parts of files are zeros.", inner);
  }

  /// <summary>Describes the blocks whose guest data the container does not hold.</summary>
  /// <param name="count">The number of blocks of the guest disk.</param>
  /// <param name="isLost">Tells whether the container says it has a block, but does not.</param>
  public static string? DescribeLostBlocks(long count, Func<long, bool> isLost) {
    var lost = 0L;
    var first = 0L;
    for (var block = 0L; block < count; ++block)
      if (isLost(block) && lost++ == 0)
        first = block;
    return lost == 0 ? null : FormattableString.Invariant($"{lost} of its {count} blocks are not or not wholly in the file, the first is block {first}");
  }
}
