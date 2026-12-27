#pragma warning disable CS1591
using System.Globalization;
using System.Text;
using Compression.Registry;
using static Compression.Registry.FormatHelpers;

namespace FileFormat.Luks;

/// <summary>
/// LUKS1/LUKS2 encrypted volume (dm-crypt). Lists the header as <c>metadata.ini</c> and the
/// decrypted data segment as <c>volume.img</c>; extracting the volume needs the passphrase,
/// which opens a PBKDF2 or Argon2 key slot and is checked against the volume-key digest. With
/// the passphrase the data segment is also a block device, so the filesystem inside mounts
/// read-only or read-write. Creates LUKS1 and LUKS2 volumes that cryptsetup opens. Ciphers:
/// AES, Serpent, Twofish and Camellia, read in XTS and CBC mode and written as xts-plain64.
/// </summary>
/// <remarks>Specification: <c>docs/LUKS-ON-DISK.md</c>.</remarks>
public sealed class LuksFormatDescriptor : IFormatDescriptor, IArchiveFormatOperations, IArchiveCreatable, ISyntheticEntryNames, IFormatOptionsSchema, IEncryptedBlockDeviceProvider {
  public const string VolumeName = "volume.img";
  public const string MetadataName = "metadata.ini";
  private static readonly IReadOnlySet<string> Synthetic = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { MetadataName };

  public string Id => "Luks";
  public string DisplayName => "LUKS";
  public FormatCategory Category => FormatCategory.Archive;
  public FormatCapabilities Capabilities =>
    FormatCapabilities.CanList | FormatCapabilities.CanExtract | FormatCapabilities.CanCreate |
    FormatCapabilities.CanTest | FormatCapabilities.SupportsPassword | FormatCapabilities.SupportsMultipleEntries;
  public string DefaultExtension => ".luks";
  public IReadOnlyList<string> Extensions => [".luks"];
  public IReadOnlyList<string> CompoundExtensions => [];
  public IReadOnlyList<MagicSignature> MagicSignatures => [new([(byte)'L', (byte)'U', (byte)'K', (byte)'S', 0xBA, 0xBE], Confidence: 0.95)];
  public IReadOnlyList<FormatMethodInfo> Methods => [
    new("aes-xts-plain64", "AES-XTS (plain64)"), new("serpent-xts-plain64", "Serpent-XTS (plain64)"),
    new("twofish-xts-plain64", "Twofish-XTS (plain64)"), new("camellia-xts-plain64", "Camellia-XTS (plain64)"),
  ];
  public string? TarCompressionFormatId => null;
  public AlgorithmFamily Family => AlgorithmFamily.Archive;
  public string Description => "LUKS1/LUKS2 encrypted volume (PBKDF2/Argon2 key slots, AES/Serpent/Twofish/Camellia in XTS/CBC); mounts with the passphrase; creates LUKS1/LUKS2";
  public IReadOnlySet<string> SyntheticEntryNames => Synthetic;

  public IReadOnlyList<FormatOptionDescriptor> OptionsSchema { get; } = [
    new("Version", "LUKS version", FormatOptionKind.Enum, "1", ["1", "2"],
      "LUKS1 (one PBKDF2 key slot) or LUKS2 (PBKDF2 or Argon2 key slot, redundant JSON headers).", IsOptimizationAxis: false),
    new("Cipher", "Cipher", FormatOptionKind.Enum, "aes", ["aes", "serpent", "twofish", "camellia"],
      "Block cipher of the key slot and the data, in xts-plain64 mode with a 512-bit key.", IsOptimizationAxis: false),
    new("Kdf", "Key-slot KDF", FormatOptionKind.Enum, "pbkdf2", ["pbkdf2", "argon2id", "argon2i"],
      "Key derivation for the LUKS2 key slot; LUKS1 is always PBKDF2.", IsOptimizationAxis: false),
    new("Iterations", "PBKDF2 iterations", FormatOptionKind.Integer, "100000", null,
      "PBKDF2-SHA256 iterations for the key slot and the volume-key digest (cryptsetup requires at least 1000).", IsOptimizationAxis: false),
    new("Argon2Time", "Argon2 time cost", FormatOptionKind.Integer, "4", null,
      "Argon2 passes over memory for an Argon2 key slot.", IsOptimizationAxis: false),
    new("Argon2MemoryKiB", "Argon2 memory (KiB)", FormatOptionKind.Integer, "1048576", null,
      "Argon2 memory cost in KiB for an Argon2 key slot.", IsOptimizationAxis: false),
    new("Argon2Lanes", "Argon2 lanes", FormatOptionKind.Integer, "4", null,
      "Argon2 parallelism for an Argon2 key slot.", IsOptimizationAxis: false),
  ];

  public List<ArchiveEntryInfo> List(Stream stream, string? password) {
    try {
      var v = LuksVolume.Read(stream);
      var metadata = Metadata(v);
      var length = v.PayloadLength(stream.Length);
      return [
        new(0, MetadataName, metadata.Length, metadata.Length, "stored", false, false, null),
        new(1, VolumeName, length, length, $"{v.Cipher}-{v.CipherMode}", false, true, null),
      ];
    } catch (Exception e) when (e is InvalidDataException or NotSupportedException or System.Text.Json.JsonException or KeyNotFoundException or FormatException) {
      var length = stream.CanSeek ? stream.Length : 0;
      return [new(0, "FULL.luks", length, length, "stored", false, false, null)];
    }
  }

  public void Extract(Stream stream, string outputDir, string? password, string[]? files) {
    var v = LuksVolume.Read(stream);
    if (files is not { Length: > 0 } || MatchesFilter(MetadataName, files))
      WriteFile(outputDir, MetadataName, Metadata(v));
    if (files is { Length: > 0 } && !MatchesFilter(VolumeName, files))
      return;
    var key = Unlock(v, stream, password);
    using var target = CreateEntryFile(outputDir, VolumeName);
    v.DecryptPayload(stream, key, target);
  }

  /// <summary>The decrypted data segment as a block device; the filesystem inside mounts through it.</summary>
  public IRandomAccessBlockDevice OpenBlockDevice(Stream image, EncryptedVolumeCredentials credentials, bool writable, bool leaveOpen = true) {
    ArgumentNullException.ThrowIfNull(image);
    ArgumentNullException.ThrowIfNull(credentials);
    if (writable && !image.CanWrite)
      throw new NotSupportedException("A writable LUKS block device needs a writable volume stream.");
    var v = LuksVolume.Read(image);
    var key = Unlock(v, image, credentials.Password);
    try {
      return v.OpenBlockDevice(image, key, writable, leaveOpen);
    } finally {
      System.Security.Cryptography.CryptographicOperations.ZeroMemory(key);
    }
  }

  private static byte[] Unlock(LuksVolume v, Stream stream, string? password) {
    if (password is null)
      throw new ArchivePasswordException("LUKS: the volume is encrypted; a passphrase is required.", passwordWasSupplied: false);
    return v.TryUnlock(stream, password)
      ?? throw new ArchivePasswordException("LUKS: no key slot opens with this passphrase.", passwordWasSupplied: true);
  }

  /// <summary>Encrypts the single input (whole 512-byte sectors) into a new LUKS1 or LUKS2 volume.</summary>
  public void Create(Stream output, IReadOnlyList<ArchiveInputInfo> inputs, FormatCreateOptions options) {
    ArgumentNullException.ThrowIfNull(output);
    ArgumentNullException.ThrowIfNull(options);
    if (string.IsNullOrEmpty(options.Password))
      throw new ArgumentException("LUKS creation needs a passphrase.", nameof(options));
    byte[]? payload = null;
    foreach (var input in inputs) {
      if (input.IsDirectory || Path.GetFileName(input.ArchiveName).Equals(MetadataName, StringComparison.OrdinalIgnoreCase)) continue;
      if (payload is not null) throw new ArgumentException("LUKS holds exactly one volume image.", nameof(inputs));
      payload = input.ReadContent();
    }
    if (payload is null) throw new ArgumentException("LUKS needs the volume image to encrypt.", nameof(inputs));
    var iterations = options.TryGetInt("Iterations", out var it) ? it : 100_000;
    var cipher = options.GetString("Cipher") ?? CipherOf(options.MethodName) ?? "aes";
    if (!LuksCipher.IsSupported(cipher, "xts-plain64"))
      throw new ArgumentException($"LUKS volumes are created with {string.Join(", ", LuksCipher.Ciphers)}, not '{cipher}'.", nameof(options));
    var version = options.TryGetInt("Version", out var ver) ? ver : 1;
    switch (version) {
      case 1:
        LuksVolume.WriteLuks1(output, payload, options.Password, iterations, cipher: cipher);
        break;
      case 2:
        var kdf = (options.GetString("Kdf") ?? "pbkdf2").ToLowerInvariant() switch {
          "pbkdf2" => LuksKdf.Pbkdf2(iterations),
          var argon and ("argon2id" or "argon2i") => new LuksKdf(argon,
            options.TryGetInt("Argon2Time", out var t) ? t : 4,
            options.TryGetInt("Argon2MemoryKiB", out var m) ? m : 1 << 20,
            options.TryGetInt("Argon2Lanes", out var l) ? l : 4),
          var other => throw new ArgumentException($"LUKS2 key slots support pbkdf2, argon2id and argon2i, not '{other}'.", nameof(options)),
        };
        LuksVolume.WriteLuks2(output, payload, options.Password, kdf, digestIterations: iterations, cipher: cipher);
        break;
      default:
        throw new ArgumentException($"LUKS version {version} cannot be created (1 and 2 can).", nameof(options));
    }
  }

  /// <summary>The cipher of one of this format's <see cref="Methods"/>, or <see langword="null"/> for any other name.</summary>
  private static string? CipherOf(string? method)
    => LuksCipher.Ciphers.FirstOrDefault(c => $"{c}-xts-plain64".Equals(method, StringComparison.OrdinalIgnoreCase));

  private static byte[] Metadata(LuksVolume v) {
    var sb = new StringBuilder();
    var inv = CultureInfo.InvariantCulture;
    sb.Append(inv, $"[luks]\nversion={v.Version}\ncipher={v.Cipher}-{v.CipherMode}\nkey_bits={v.KeyBytes * 8}\nhash={v.Hash}\n");
    sb.Append(inv, $"uuid={v.Uuid}\nlabel={v.Label}\npayload_offset={v.PayloadOffset}\nsector_size={v.PayloadSectorSize}\n");
    foreach (var s in v.KeySlots)
      sb.Append(inv, $"[keyslot {s.Index}]\nactive={(s.Active ? "yes" : "no")}\nkdf={s.Kdf}\nhash={s.KdfHash}\niterations={s.Iterations}\nstripes={s.Stripes}\n");
    return Encoding.UTF8.GetBytes(sb.ToString());
  }
}
