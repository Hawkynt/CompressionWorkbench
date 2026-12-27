using System.Buffers.Binary;
using System.Security.Cryptography;
using FileFormat.VeraCrypt;

namespace FileFormat.Luks;

/// <summary>
/// The dm-crypt sector ciphers LUKS uses: AES, Serpent, Twofish or Camellia in XTS or CBC mode
/// with the <c>plain</c>, <c>plain64</c> or <c>essiv:sha256</c> IV generators. Every sector is
/// processed on its own, its IV derived from the sector number (plus the segment's IV tweak).
/// </summary>
public sealed class LuksCipher : IDisposable {
  private const int BlockSize = 16;

  private readonly TcBlockCipher _cipher;
  private readonly TcBlockCipher? _ivCipher;   // XTS: second half of the key; ESSIV: hashed key
  private readonly bool _xts;
  private readonly bool _plain32;

  /// <summary>The block ciphers this class implements, as the kernel and cryptsetup spell them.</summary>
  public static IReadOnlyList<string> Ciphers { get; } = ["aes", "serpent", "twofish", "camellia"];

  /// <summary>Whether this class implements <paramref name="cipher"/> with the <c>mode-iv</c> string <paramref name="mode"/>, as cryptsetup spells them.</summary>
  public static bool IsSupported(string cipher, string mode)
    => Ciphers.Contains(cipher, StringComparer.OrdinalIgnoreCase) &&
       mode.ToLowerInvariant() is "xts-plain64" or "xts-plain" or "cbc-plain64" or "cbc-plain" or "cbc-essiv:sha256";

  public LuksCipher(string cipher, string mode, ReadOnlySpan<byte> key) {
    if (!IsSupported(cipher, mode))
      throw new NotSupportedException($"LUKS cipher '{cipher}-{mode}' is not supported (aes, serpent, twofish and camellia with xts-plain64/plain, cbc-plain64/plain or cbc-essiv:sha256 are).");
    cipher = cipher.ToLowerInvariant();
    mode = mode.ToLowerInvariant();
    this._xts = mode.StartsWith("xts", StringComparison.Ordinal);
    this._plain32 = mode.EndsWith("-plain", StringComparison.Ordinal);
    if (this._xts) {
      if (key.Length is not (32 or 64))
        throw new ArgumentException($"{cipher}-xts needs a 256- or 512-bit key.", nameof(key));
      this._cipher = TcBlockCipher.Create(cipher, key[..(key.Length / 2)]);
      this._ivCipher = TcBlockCipher.Create(cipher, key[(key.Length / 2)..]);
    } else {
      if (key.Length is not (16 or 24 or 32))
        throw new ArgumentException($"{cipher}-cbc needs a 128-, 192- or 256-bit key.", nameof(key));
      this._cipher = TcBlockCipher.Create(cipher, key);
      if (mode.EndsWith("essiv:sha256", StringComparison.Ordinal))
        this._ivCipher = TcBlockCipher.Create(cipher, SHA256.HashData(key));
    }
  }

  private ulong IvSector(ulong sector) => this._plain32 ? (uint)sector : sector;

  /// <summary>Decrypts whole sectors in place; <paramref name="firstSector"/> is the IV sector of the first one.</summary>
  public void Decrypt(Span<byte> data, ulong firstSector, int sectorSize = 512) => this.Process(data, firstSector, sectorSize, encrypt: false);

  /// <summary>Encrypts whole sectors in place.</summary>
  public void Encrypt(Span<byte> data, ulong firstSector, int sectorSize = 512) => this.Process(data, firstSector, sectorSize, encrypt: true);

  private void Process(Span<byte> data, ulong firstSector, int sectorSize, bool encrypt) {
    if (sectorSize is not (512 or 1024 or 2048 or 4096))
      throw new ArgumentOutOfRangeException(nameof(sectorSize), "dm-crypt sectors are 512, 1024, 2048 or 4096 bytes.");
    if (data.Length % sectorSize != 0)
      throw new ArgumentException("LUKS data must be whole sectors.", nameof(data));
    // dm-crypt derives the IV from 512-byte units even for larger sectors.
    var ivStep = (ulong)(sectorSize / 512);
    for (var offset = 0; offset < data.Length; offset += sectorSize) {
      var sector = data.Slice(offset, sectorSize);
      var number = this.IvSector(firstSector + (ulong)(offset / sectorSize) * ivStep);
      if (this._xts) TcSectorCipher.Xts(this._cipher, this._ivCipher!, sector, unchecked((long)number), encrypt);
      else this.Cbc(sector, number, encrypt);
    }
  }

  private void Cbc(Span<byte> sector, ulong number, bool encrypt) {
    Span<byte> iv = stackalloc byte[BlockSize];
    iv.Clear();
    BinaryPrimitives.WriteUInt64LittleEndian(iv, number);
    this._ivCipher?.Encrypt(iv);
    if (encrypt) this._cipher.EncryptCbc(sector, iv);
    else this._cipher.DecryptCbc(sector, iv);
  }

  public void Dispose() {
    this._cipher.Dispose();
    this._ivCipher?.Dispose();
  }
}
