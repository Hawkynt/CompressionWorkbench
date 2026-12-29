namespace Compression.Registry;

/// <summary>
/// Implemented by formats whose only signature is a hint (<see cref="MagicSignature.IsHint"/>):
/// one byte says too little, so the format checks the structure behind it before content-only
/// detection names it.
/// </summary>
public interface IHeaderConfirmation {
  /// <summary>
  /// Tells whether the bytes hold this format's structure and not merely its hint.
  /// </summary>
  /// <param name="header">The start of the file; may be shorter than the structure to check.</param>
  /// <param name="fileLength">The length of the whole file, or <see langword="null"/> when unknown.</param>
  /// <returns><see langword="true"/> only when the structure is there; never throws on foreign data.</returns>
  bool ConfirmsHeader(ReadOnlySpan<byte> header, long? fileLength);
}
