using System.Security.Cryptography;
using Compression.Core.Crypto;
using Hawkynt.Algorithms.Hashing;

namespace FileFormat.Luks;

/// <summary>
/// A hash a LUKS header may name for its key slots, anti-forensic splitter and volume-key digest:
/// SHA-1 and SHA-2 from the framework, RIPEMD-160 and Whirlpool from this library.
/// </summary>
internal sealed class LuksHash {
  private readonly Func<byte[], byte[]> _compute;
  private readonly HashAlgorithmName? _framework;

  private LuksHash(int size, Func<byte[], byte[]> compute, HashAlgorithmName? framework = null) {
    this.Size = size;
    this._compute = compute;
    this._framework = framework;
  }

  /// <summary>Digest length in bytes.</summary>
  public int Size { get; }

  /// <summary>The hash <paramref name="spec"/> names, or <see langword="null"/> when it is not implemented.</summary>
  public static LuksHash? Find(string spec) => spec.ToLowerInvariant() switch {
    "sha1" => new(20, SHA1.HashData, HashAlgorithmName.SHA1),
    "sha256" => new(32, SHA256.HashData, HashAlgorithmName.SHA256),
    "sha384" => new(48, SHA384.HashData, HashAlgorithmName.SHA384),
    "sha512" => new(64, SHA512.HashData, HashAlgorithmName.SHA512),
    "ripemd160" => new(20, static d => Ripemd160.Compute(d)),
    "whirlpool" => new(64, static d => Whirlpool.Compute(d)),
    _ => null,
  };

  /// <summary>The hash <paramref name="spec"/> names.</summary>
  /// <exception cref="NotSupportedException">The hash is not implemented.</exception>
  public static LuksHash Get(string spec)
    => Find(spec) ?? throw new NotSupportedException($"LUKS hash '{spec}' is not supported (sha1, sha256, sha384, sha512, ripemd160 and whirlpool are).");

  /// <summary>The digest of <paramref name="message"/>.</summary>
  public byte[] Compute(byte[] message) => this._compute(message);

  /// <summary>PBKDF2 over HMAC with this hash.</summary>
  public byte[] Pbkdf2(ReadOnlySpan<byte> password, ReadOnlySpan<byte> salt, int iterations, int length)
    => this._framework is { } name ? Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, name, length)
      : this.Size == 64 ? Hawkynt.Algorithms.Hashing.Pbkdf2.Derive(new WhirlpoolHasher(), password, salt, iterations, length)
      : KeyDerivation.Pbkdf2(this._compute, 64, password, salt, iterations, length);
}
