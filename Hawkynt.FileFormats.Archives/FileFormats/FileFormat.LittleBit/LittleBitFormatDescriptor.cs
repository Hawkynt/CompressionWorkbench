using System.Globalization;
using Compression.Registry;

namespace FileFormat.LittleBit;

/// <summary>
/// LittleBit / LittleBit-2 compression of neural-network checkpoints (safetensors). LOSSY, like
/// JPEG or MP3: every qualifying 2-D floating-point weight matrix is replaced by binary low-rank
/// factors with FP16 scales at a fraction of a bit per weight, and decompression yields a
/// safetensors file with approximated weights, not the original bytes. The container is this
/// repository's own (<see cref="LittleBitContainer"/>).
/// </summary>
public sealed class LittleBitFormatDescriptor : IFormatDescriptor, IStreamFormatOperations, IFormatOptionsSchema {
  /// <summary>Option key: target effective bits per weight.</summary>
  public const string BitsPerWeightOption = "BitsPerWeight";
  /// <summary>Option key: explicit latent rank per path (0 = derive from the bit budget).</summary>
  public const string RankOption = "Rank";
  /// <summary>Option key: residual compensation on or off.</summary>
  public const string ResidualOption = "Residual";
  /// <summary>Option key: optimisation steps after the Dual-SVID initialisation.</summary>
  public const string StepsOption = "Steps";
  /// <summary>Option key: random seed.</summary>
  public const string SeedOption = "Seed";
  /// <summary>Option key: smallest element count of a quantised tensor.</summary>
  public const string MinElementsOption = "MinElements";

  /// <summary>Gets the id.</summary>
  public string Id => "LittleBit";
  /// <summary>Gets the display name.</summary>
  public string DisplayName => "LittleBit (lossy model weights)";
  /// <summary>Gets the category.</summary>
  public FormatCategory Category => FormatCategory.Stream;
  /// <summary>Gets the capabilities.</summary>
  public FormatCapabilities Capabilities =>
    FormatCapabilities.CanExtract | FormatCapabilities.CanCreate | FormatCapabilities.CanTest;
  /// <summary>Gets the default extension.</summary>
  public string DefaultExtension => ".lbit";
  /// <summary>Gets the extensions.</summary>
  public IReadOnlyList<string> Extensions => [".lbit"];
  /// <summary>Gets the compound extensions.</summary>
  public IReadOnlyList<string> CompoundExtensions => [];
  /// <summary>Gets the magic signatures: <c>LBIT</c>, SUB, LF at offset 0.</summary>
  public IReadOnlyList<MagicSignature> MagicSignatures => [new([0x4C, 0x42, 0x49, 0x54, 0x1A, 0x0A], 0, 0.95)];
  /// <summary>Gets the methods: LittleBit-2 (default) and LittleBit initialisation.</summary>
  public IReadOnlyList<FormatMethodInfo> Methods => [
    new("littlebit2", "LittleBit-2 (Joint-ITQ + Dual-SVID)"),
    new("littlebit", "LittleBit (Dual-SVID)"),
  ];
  /// <summary>Gets the tar compression format id.</summary>
  public string? TarCompressionFormatId => null;
  /// <summary>Gets the family.</summary>
  public AlgorithmFamily Family => AlgorithmFamily.Transform;
  /// <summary>Gets the description.</summary>
  public string Description =>
    "LOSSY sub-1-bit compression of safetensors model weights (Samsung LittleBit / LittleBit-2): binary low-rank factors with FP16 scales; decompression approximates the weights";

  /// <summary>Gets the creation options. None is an optimisation axis: each one trades accuracy for size.</summary>
  public IReadOnlyList<FormatOptionDescriptor> OptionsSchema { get; } = [
    new(BitsPerWeightOption, "Bits per weight", FormatOptionKind.String, "0.55",
      Description: "Target effective bits per weight of each quantised matrix, both paths and all FP16 scales counted (0.1 to about 1).",
      IsOptimizationAxis: false),
    new(RankOption, "Rank", FormatOptionKind.Integer, "0",
      Description: "Latent rank per path; 0 derives it from the bits-per-weight budget.", IsOptimizationAxis: false),
    new(ResidualOption, "Residual compensation", FormatOptionKind.Boolean, "true",
      Description: "Adds a second factorised path initialised on the residual error.", IsOptimizationAxis: false),
    new(StepsOption, "Optimisation steps", FormatOptionKind.Integer, "32",
      Description: "Straight-through gradient steps on factors and scales after initialisation; 0 keeps the Dual-SVID start.",
      IsOptimizationAxis: false),
    new(SeedOption, "Seed", FormatOptionKind.Integer, "0",
      Description: "Seed of the randomized SVD and the LittleBit-2 starting rotation; 0 uses the built-in seed.",
      IsOptimizationAxis: false),
    new(MinElementsOption, "Minimum tensor size", FormatOptionKind.Integer, "65536",
      Description: "2-D floating-point tensors with fewer elements are stored verbatim.", IsOptimizationAxis: false),
  ];

  /// <summary>Decodes a LittleBit container to a safetensors file with reconstructed (approximated) weights.</summary>
  public void Decompress(Stream input, Stream output) => LittleBitContainer.Decompress(input, output);

  /// <summary>Compresses a safetensors file with the default settings (LittleBit-2, 0.55 bits per weight, residual compensation).</summary>
  public void Compress(Stream input, Stream output) => LittleBitContainer.Compress(input, output);

  /// <summary>Compresses a safetensors file; the method picks the variant, the format-specific options the rest.</summary>
  public void Compress(Stream input, Stream output, FormatCreateOptions options)
    => LittleBitContainer.Compress(input, output, ParseOptions(options));

  /// <summary>Translates <see cref="FormatCreateOptions"/> into container settings.</summary>
  public static LittleBitContainerOptions ParseOptions(FormatCreateOptions options) {
    ArgumentNullException.ThrowIfNull(options);
    var defaults = new LittleBitOptions();
    var variant = options.Method?.Trim().ToLowerInvariant() switch {
      null or "" or "littlebit2" or "littlebit-2" => LittleBitVariant.LittleBit2,
      "littlebit" or "littlebit1" or "littlebit-1" => LittleBitVariant.LittleBit,
      var other => throw new NotSupportedException($"LittleBit has no method '{other}'; use littlebit or littlebit2."),
    };

    var bpw = defaults.BitsPerWeight;
    if (options.GetString(BitsPerWeightOption) is { Length: > 0 } text
        && (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out bpw) || !(bpw > 0) || double.IsInfinity(bpw)))
      throw new ArgumentException($"LittleBit {BitsPerWeightOption} '{text}' is not a positive number.");

    var rank = options.GetOptionInt(RankOption, 0);
    var seed = options.GetOptionInt(SeedOption, 0);
    return new() {
      Quantizer = defaults with {
        Variant = variant,
        BitsPerWeight = bpw,
        Rank = rank > 0 ? rank : null,
        ResidualCompensation = options.GetOptionBool(ResidualOption, defaults.ResidualCompensation),
        OptimizationSteps = Math.Max(0, options.GetOptionInt(StepsOption, defaults.OptimizationSteps)),
        Seed = seed != 0 ? (ulong)(uint)seed : defaults.Seed,
      },
      MinElements = Math.Max(1, options.GetOptionInt(MinElementsOption, 65536)),
    };
  }
}
