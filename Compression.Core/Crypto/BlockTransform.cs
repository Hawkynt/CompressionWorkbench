namespace Compression.Core.Crypto;

/// <summary>Encrypts or decrypts one cipher block in place.</summary>
/// <param name="block">The block, overwritten with its transform.</param>
/// <remarks>
/// A named delegate rather than <c>Action&lt;Span&lt;byte&gt;&gt;</c>: a span is a ref struct, and only
/// .NET 9 and later accept one as a generic type argument, while this library also targets .NET 8.
/// Lambdas and method groups convert to it exactly as they did to the generic action.
/// </remarks>
public delegate void BlockTransform(Span<byte> block);
