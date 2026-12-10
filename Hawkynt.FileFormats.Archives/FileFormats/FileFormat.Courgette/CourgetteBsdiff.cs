using Compression.Core.Checksums;

namespace FileFormat.Courgette;

/// <summary>
/// The GBSDIF42 delta every Courgette stage uses, implemented from its layout (described in
/// <c>docs/COURGETTE-ON-DISK.md</c>), not converted: Chromium's copy of the bsdiff code is
/// under the BSD Protection License, which LGPL-3.0 code cannot take.
/// </summary>
/// <remarks>
/// Header: <c>"GBSDIF42"</c>, then varints for the old length, the old file's Courgette
/// checksum and the new length. Body: a stream set whose six streams hold, per control step,
/// how many bytes to take from the old file (with a per-byte difference added), how many
/// literal bytes follow, and how far the old-file cursor then moves (signed); plus the
/// differences as alternating zero-run lengths and non-zero bytes, and the literal bytes.
/// </remarks>
internal static class CourgetteBsdiff {
  public static ReadOnlySpan<byte> Tag => "GBSDIF42"u8;

  /// <summary>Courgette's checksum: the bitwise complement of the standard CRC-32.</summary>
  public static uint Checksum(ReadOnlySpan<byte> data) => ~Crc32.Compute(data);

  /// <summary>Hands out the per-byte differences: runs of zeros, each followed by one stored byte.</summary>
  private sealed class Differences(SourceStream runLengths, SourceStream values) {
    private uint zerosLeft;

    /// <summary>Reads the length of the first zero run.</summary>
    public bool Begin() => runLengths.ReadVarint32(out this.zerosLeft);

    public bool Next(out byte difference) {
      difference = 0;
      if (this.zerosLeft > 0) {
        --this.zerosLeft;
        return true;
      }
      // The run is used up: the next stored difference comes with the length of the run after it.
      return runLengths.ReadVarint32(out this.zerosLeft) && values.ReadByte(out difference);
    }
  }

  public static CourgetteStatus Apply(ReadOnlySpan<byte> old, SourceStream patch, SinkStream output) {
    Span<byte> tag = stackalloc byte[8];
    if (!patch.Read(tag) || !tag.SequenceEqual(Tag))
      return CourgetteStatus.GeneralError;
    if (!patch.ReadVarint32(out var oldLength) || !patch.ReadVarint32(out var oldChecksum) || !patch.ReadVarint32(out _))
      return CourgetteStatus.GeneralError;
    if (old.Length != oldLength)
      return CourgetteStatus.GeneralError;
    if (Checksum(old) != oldChecksum)
      return CourgetteStatus.BinaryDiffCrcError;

    var body = new SourceStreamSet();
    if (!body.Init(patch))
      return CourgetteStatus.GeneralError;
    SourceStream takeCounts = body.Stream(0), literalCounts = body.Stream(1), cursorMoves = body.Stream(2);
    var differences = new Differences(body.Stream(3), body.Stream(4));
    var literals = body.Stream(5);
    if (!differences.Begin())
      return CourgetteStatus.GeneralError;

    long cursor = 0;
    while (!takeCounts.Empty) {
      if (!takeCounts.ReadVarint32(out var take) || !literalCounts.ReadVarint32(out var literalCount) || !cursorMoves.ReadVarint32Signed(out var move))
        return CourgetteStatus.GeneralError;

      if (take > old.Length - cursor)
        return CourgetteStatus.GeneralError;
      for (var end = cursor + take; cursor < end; ++cursor) {
        if (!differences.Next(out var difference))
          return CourgetteStatus.GeneralError;
        output.WriteByte(unchecked((byte)(old[(int)cursor] + difference)));
      }

      if (literalCount > literals.Remaining)
        return CourgetteStatus.GeneralError;
      output.Write(literals.RemainingSpan[..(int)literalCount]);
      literals.Skip((int)literalCount);

      cursor += move;
      if (cursor < 0 || cursor > old.Length)
        return CourgetteStatus.GeneralError;
    }

    // Every control and difference stream has to be used up; spare literal bytes are tolerated.
    return literalCounts.Empty && cursorMoves.Empty && body.Stream(3).Empty && body.Stream(4).Empty
      ? CourgetteStatus.Ok
      : CourgetteStatus.GeneralError;
  }

  /// <summary>Applies a stand-alone GBSDIF42 patch (what <c>courgette -genbsdiff</c> writes).</summary>
  public static byte[] ApplyFile(ReadOnlySpan<byte> old, byte[] patch) {
    var output = new SinkStream();
    var status = Apply(old, new SourceStream(patch, 0, patch.Length), output);
    return status == CourgetteStatus.Ok ? output.ToArray() : throw new InvalidDataException($"Courgette bsdiff: {status}.");
  }
}

/// <summary>Courgette's status codes (values as in <c>courgette.h</c>).</summary>
internal enum CourgetteStatus {
  Ok = 1,
  GeneralError = 2,
  BadEnsembleMagic = 5,
  BadEnsembleVersion = 6,
  BadEnsembleHeader = 7,
  BadEnsembleCrc = 8,
  BadTransform = 12,
  BadBase = 13,
  BinaryDiffCrcError = 14,
  StreamError = 20,
  StreamNotConsumed = 21,
  SerializationFailed = 22,
  DeserializationFailed = 23,
  InputNotRecognized = 24,
  DisassemblyFailed = 25,
  AssemblyFailed = 26,
}
