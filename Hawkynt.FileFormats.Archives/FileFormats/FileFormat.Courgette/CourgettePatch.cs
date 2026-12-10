namespace FileFormat.Courgette;

/// <summary>
/// Applies Courgette ensemble patches (Chromium's binary-update format, the one
/// <c>courgette -gen</c> writes). Converted from Chromium's <c>courgette/ensemble_apply.cc</c>
/// and its helpers (BSD-3-Clause; see THIRD-PARTY-NOTICE.Courgette.txt).
/// </summary>
/// <remarks>
/// <para>
/// A patch is a header of varints — magic <c>"Cou"</c>, version 20110216, the checksums of
/// the old and the new file and the size of the final bsdiff input — and then a stream set
/// of four streams: the element transformations (count, kinds, then each element's offset
/// and length in the old file), the parameter correction, the transformed-element correction
/// and the ensemble correction, each a GBSDIF42 delta.
/// </para>
/// <para>
/// Applying disassembles every named element of the old file (PE32, PE32+ or 32-bit x86 ELF)
/// into Courgette's encoded program, corrects those streams with the second delta,
/// reassembles them into the new elements, appends them to the old file and corrects that
/// with the last delta. Both checksums are verified; a mismatch throws.
/// </para>
/// </remarks>
public static class CourgettePatch {
  /// <summary>The varint magic: <c>'C' | 'o' &lt;&lt; 8 | 'u' &lt;&lt; 16</c>.</summary>
  public const uint Magic = 'C' | ('o' << 8) | ('u' << 16);

  /// <summary>The only patch version Courgette writes and reads.</summary>
  public const uint Version = 20110216;

  /// <summary>The header of a Courgette ensemble patch.</summary>
  public sealed record Header(uint SourceChecksum, uint TargetChecksum, uint FinalPatchInputSize);

  /// <summary>One element transformation named by a patch.</summary>
  public sealed record Element(uint Kind, uint BaseOffset, uint BaseLength);

  /// <summary>Reads the header, or throws <see cref="InvalidDataException"/>.</summary>
  public static Header ReadHeader(byte[] patch) {
    var stream = new SourceStream(patch, 0, patch.Length);
    return ReadHeader(stream, out var status) ?? throw new InvalidDataException($"Courgette: {status}.");
  }

  private static Header? ReadHeader(SourceStream stream, out CourgetteStatus status) {
    status = CourgetteStatus.BadEnsembleMagic;
    if (!stream.ReadVarint32(out var magic) || magic != Magic)
      return null;
    status = CourgetteStatus.BadEnsembleVersion;
    if (!stream.ReadVarint32(out var version) || version != Version)
      return null;
    status = CourgetteStatus.BadEnsembleHeader;
    if (!stream.ReadVarint32(out var source) || !stream.ReadVarint32(out var target) || !stream.ReadVarint32(out var size))
      return null;
    status = CourgetteStatus.Ok;
    return new(source, target, size);
  }

  /// <summary>Lists the element transformations the patch names.</summary>
  public static IReadOnlyList<Element> ReadElements(byte[] patch) {
    var stream = new SourceStream(patch, 0, patch.Length);
    if (ReadHeader(stream, out var status) is null)
      throw new InvalidDataException($"Courgette: {status}.");
    var streams = new SourceStreamSet();
    if (!streams.Init(stream))
      throw new InvalidDataException("Courgette: the patch body is not a stream set.");
    return ReadTransformations(streams.Stream(0), uint.MaxValue, out status)
      ?? throw new InvalidDataException($"Courgette: {status}.");
  }

  private static List<Element>? ReadTransformations(SourceStream descriptions, uint baseLength, out CourgetteStatus status) {
    status = CourgetteStatus.BadEnsembleHeader;
    if (!descriptions.ReadVarint32(out var count))
      return null;
    var kinds = new List<uint>();
    for (var i = 0u; i < count; ++i) {
      if (!descriptions.ReadVarint32(out var kind))
        return null;
      if (kind is not ((uint)CourgetteExecutableType.Win32X86 or (uint)CourgetteExecutableType.Elf32X86 or (uint)CourgetteExecutableType.Win32X64))
        return null;
      kinds.Add(kind);
    }

    var elements = new List<Element>();
    foreach (var kind in kinds) {
      status = CourgetteStatus.BadTransform;
      if (!descriptions.ReadVarint32(out var offset) || !descriptions.ReadVarint32(out var length))
        return null;
      if (offset > baseLength || length > baseLength - offset)
        return null;
      elements.Add(new(kind, offset, length));
    }

    status = CourgetteStatus.BadEnsembleHeader;
    if (!descriptions.Empty)
      return null;
    status = CourgetteStatus.Ok;
    return elements;
  }

  /// <summary>
  /// Applies <paramref name="patch"/> to <paramref name="oldFile"/> and returns the new file.
  /// Throws <see cref="InvalidDataException"/> when the patch is malformed, was made for a
  /// different old file, or does not produce the file it was made from.
  /// </summary>
  public static byte[] Apply(byte[] oldFile, byte[] patch) {
    var status = TryApply(oldFile, patch, out var result);
    return status == CourgetteStatus.Ok ? result! : throw new InvalidDataException($"Courgette: patch not applied ({status}).");
  }

  /// <summary>
  /// Applies a stand-alone GBSDIF42 delta (what <c>courgette -genbsdiff</c> writes) and
  /// returns the new file; the old file's length and checksum are verified.
  /// </summary>
  public static byte[] ApplyBsdiff(byte[] oldFile, byte[] patch) => CourgetteBsdiff.ApplyFile(oldFile, patch);

  /// <summary>
  /// Writes an ensemble patch from <paramref name="oldFile"/> to <paramref name="newFile"/>.
  /// It names no element transformations: the final GBSDIF42 delta does all the work on raw
  /// bytes, so the patch is larger than one <c>courgette -gen</c> makes from executables, but it
  /// is a complete Courgette patch that <c>courgette -apply</c> accepts.
  /// </summary>
  public static byte[] Create(byte[] oldFile, byte[] newFile) {
    var patch = new SinkStream();
    patch.WriteVarint32(Magic);
    patch.WriteVarint32(Version);
    patch.WriteVarint32(CourgetteBsdiff.Checksum(oldFile));
    patch.WriteVarint32(CourgetteBsdiff.Checksum(newFile));
    patch.WriteVarint32((uint)oldFile.Length);

    // With no elements the predicted and the corrected parameter and element sets are the same
    // empty stream set, so both corrections are identity deltas over its serialisation.
    var empty = new SinkStream();
    new SinkStreamSet().CopyTo(empty);
    var emptyBytes = empty.ToArray();

    var body = new SinkStreamSet();
    body.Init(4);
    body.Stream(0).WriteVarint32(0);
    CourgetteBsdiffWriter.Write(emptyBytes, emptyBytes, body.Stream(1));
    CourgetteBsdiffWriter.Write(emptyBytes, emptyBytes, body.Stream(2));
    CourgetteBsdiffWriter.Write(oldFile, newFile, body.Stream(3));
    body.CopyTo(patch);
    return patch.ToArray();
  }

  internal static CourgetteStatus TryApply(byte[] oldFile, byte[] patch, out byte[]? result) {
    result = null;
    var patchStream = new SourceStream(patch, 0, patch.Length);
    if (ReadHeader(patchStream, out var status) is not { } header)
      return status;
    if (CourgetteBsdiff.Checksum(oldFile) != header.SourceChecksum)
      return CourgetteStatus.BadEnsembleCrc;

    var patchStreams = new SourceStreamSet();
    if (!patchStreams.Init(patchStream))
      return CourgetteStatus.StreamError;

    var elements = ReadTransformations(patchStreams.Stream(0), (uint)oldFile.Length, out status);
    if (elements is null)
      return status;

    // Predicted parameters: X86 patchers predict nothing, but each still contributes an empty set.
    var predictedParameters = new SinkStreamSet();
    foreach (var _ in elements)
      predictedParameters.WriteSet(new SinkStreamSet());

    var correctedParameters = new SourceStreamSet();
    status = SubpatchStreamSets(predictedParameters, patchStreams.Stream(1), correctedParameters);
    if (status != CourgetteStatus.Ok)
      return status;

    // Transform up: disassemble every element of the old file into its encoded program.
    var transformed = new SinkStreamSet();
    foreach (var element in elements) {
      var single = new SourceStreamSet();
      if (!correctedParameters.ReadSet(single))
        return CourgetteStatus.StreamError;
      if (!single.Empty)
        return CourgetteStatus.GeneralError;

      var disassembler = CourgetteDisassembler.Detect(oldFile, (int)element.BaseOffset, (int)element.BaseLength);
      if (disassembler is null)
        return CourgetteStatus.InputNotRecognized;
      var program = disassembler.CreateProgram();
      if (program is null)
        return CourgetteStatus.DisassemblyFailed;
      var encoded = new CourgetteEncodedProgram();
      status = disassembler.DisassembleAndEncode(program, encoded);
      if (status != CourgetteStatus.Ok)
        return status;

      var elementStreams = new SinkStreamSet();
      encoded.WriteTo(elementStreams);
      transformed.WriteSet(elementStreams);
    }
    if (!correctedParameters.Empty)
      return CourgetteStatus.StreamNotConsumed;

    var correctedElements = new SourceStreamSet();
    status = SubpatchStreamSets(transformed, patchStreams.Stream(2), correctedElements);
    if (status != CourgetteStatus.Ok)
      return status;

    // Transform down: the old file followed by every reassembled element.
    var basic = new SinkStream();
    basic.Write(oldFile);
    foreach (var _ in elements) {
      var single = new SourceStreamSet();
      if (!correctedElements.ReadSet(single))
        return CourgetteStatus.StreamError;
      var encoded = new CourgetteEncodedProgram();
      if (!encoded.ReadFrom(single))
        return CourgetteStatus.DeserializationFailed;
      if (!encoded.AssembleTo(basic))
        return CourgetteStatus.AssemblyFailed;
      if (!single.Empty)
        return CourgetteStatus.StreamNotConsumed;
    }
    if (!correctedElements.Empty)
      return CourgetteStatus.StreamNotConsumed;

    var finalOutput = new SinkStream();
    status = CourgetteBsdiff.Apply(basic.Span, patchStreams.Stream(3), finalOutput);
    if (status != CourgetteStatus.Ok)
      return status;
    var bytes = finalOutput.ToArray();
    if (CourgetteBsdiff.Checksum(bytes) != header.TargetChecksum)
      return CourgetteStatus.BadEnsembleCrc;

    result = bytes;
    return CourgetteStatus.Ok;
  }

  private static CourgetteStatus SubpatchStreamSets(SinkStreamSet predicted, SourceStream correction, SourceStreamSet corrected) {
    var linear = new SinkStream();
    predicted.CopyTo(linear);
    var output = new SinkStream();
    var status = CourgetteBsdiff.Apply(linear.Span, correction, output);
    if (status != CourgetteStatus.Ok)
      return status;
    var bytes = output.ToArray();
    return corrected.Init(bytes, 0, bytes.Length) ? CourgetteStatus.Ok : CourgetteStatus.StreamError;
  }
}
