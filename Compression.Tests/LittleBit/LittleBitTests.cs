using System.Buffers.Binary;
using Compression.Lib;
using Compression.Registry;
using FileFormat.LittleBit;

namespace Compression.Tests.LittleBit;

/// <summary>
/// LittleBit / LittleBit-2 weight compression (lossy by design): the linear algebra under it, the
/// bit accounting of both papers, the reconstruction error bounds the method promises, the
/// safetensors reader and writer, and the container round trip.
/// </summary>
[TestFixture]
public class LittleBitTests {

  // ── fixtures ──────────────────────────────────────────────────────────

  private static double Gaussian(Random random)
    => Math.Sqrt(-2 * Math.Log(1 - random.NextDouble())) * Math.Cos(2 * Math.PI * random.NextDouble());

  /// <summary>
  /// A low-rank matrix with heavy-tailed (cubed Gaussian, so spiky) factors and a decaying
  /// spectrum, plus dense noise: the shape of the LLM weights both papers target.
  /// </summary>
  private static float[] SpikyLowRankPlusNoise(int rows, int cols, int seed, int rank = 12, double noise = 0.02) {
    var random = new Random(seed);
    var a = new double[rows * rank];
    var b = new double[cols * rank];
    for (var i = 0; i < a.Length; ++i)
      a[i] = Math.Pow(Gaussian(random), 3);
    for (var i = 0; i < b.Length; ++i)
      b[i] = Math.Pow(Gaussian(random), 3);
    var w = new float[rows * cols];
    for (var i = 0; i < rows; ++i)
      for (var j = 0; j < cols; ++j) {
        var s = 0.0;
        for (var c = 0; c < rank; ++c)
          s += a[i * rank + c] * b[j * rank + c] / (c + 1);
        w[i * cols + j] = (float)(s * 0.01 + noise * Gaussian(random));
      }

    return w;
  }

  private static float[] GaussianInputs(int count, int seed) {
    var random = new Random(seed);
    var x = new float[count];
    for (var i = 0; i < x.Length; ++i)
      x[i] = (float)Gaussian(random);
    return x;
  }

  private static double Error(float[] w, int rows, int cols, LittleBitOptions options)
    => LittleBitQuantizer.RelativeError(w, LittleBitQuantizer.Quantize(w, rows, cols, options).Reconstruct());

  private static double FrobeniusOfDifference(double[] a, double[] b) {
    var s = 0.0;
    for (var i = 0; i < a.Length; ++i)
      s += (a[i] - b[i]) * (a[i] - b[i]);
    return Math.Sqrt(s);
  }

  private static double[] Reassemble(LittleBitLinearAlgebra.Svd svd, int rows, int cols) {
    var result = new double[rows * cols];
    for (var i = 0; i < rows; ++i)
      for (var j = 0; j < cols; ++j)
        for (var k = 0; k < svd.K; ++k)
          result[i * cols + j] += svd.U[i * svd.K + k] * svd.S[k] * svd.V[j * svd.K + k];
    return result;
  }

  private static void AssertOrthonormalColumns(double[] q, int rows, int k) {
    for (var a = 0; a < k; ++a)
      for (var b = a; b < k; ++b) {
        var dot = 0.0;
        for (var i = 0; i < rows; ++i)
          dot += q[i * k + a] * q[i * k + b];
        Assert.That(dot, Is.EqualTo(a == b ? 1 : 0).Within(1e-9), $"columns {a},{b}");
      }
  }

  // ── linear algebra ────────────────────────────────────────────────────

  [Test, Category("HappyPath")]
  public void JacobiSvd_RecoversAKnownSpectrumAndReconstructs([Values(30, 20)] int rows, [Values(20, 30)] int cols) {
    var random = new LittleBitRandom(7);
    var k = Math.Min(rows, cols);
    var u = random.NextGaussianMatrix(rows * k);
    var v = random.NextGaussianMatrix(cols * k);
    LittleBitLinearAlgebra.OrthonormalizeColumns(u, rows, k);
    LittleBitLinearAlgebra.OrthonormalizeColumns(v, cols, k);
    var spectrum = Enumerable.Range(0, k).Select(i => 10.0 / (i + 1)).ToArray();
    var a = Reassemble(new(u, spectrum, v, k), rows, cols);

    var svd = LittleBitLinearAlgebra.JacobiSvd(a, rows, cols);

    Assert.That(svd.S, Is.EqualTo(spectrum).Within(1e-9).AsCollection);
    AssertOrthonormalColumns(svd.U, rows, svd.K);
    AssertOrthonormalColumns(svd.V, cols, svd.K);
    Assert.That(FrobeniusOfDifference(Reassemble(svd, rows, cols), a), Is.LessThan(1e-9));
  }

  [Test, Category("EdgeCase")]
  public void JacobiSvd_RankDeficientInput_StillYieldsOrthonormalFactors() {
    var a = new double[12 * 8];
    for (var i = 0; i < 12; ++i)
      for (var j = 0; j < 8; ++j)
        a[i * 8 + j] = (i + 1) * (j % 3 == 0 ? 1.0 : 2.0); // rank 1
    var svd = LittleBitLinearAlgebra.JacobiSvd(a, 12, 8);

    Assert.That(svd.S.Skip(1), Has.All.LessThan(1e-9));
    AssertOrthonormalColumns(svd.U, 12, svd.K);
    Assert.That(FrobeniusOfDifference(Reassemble(svd, 12, 8), a), Is.LessThan(1e-9));
  }

  [Test, Category("HappyPath")]
  public void TruncatedSvd_RandomizedPath_FindsTheDominantSubspace() {
    const int rows = 200, cols = 150, rank = 8;
    var random = new LittleBitRandom(3);
    var u = random.NextGaussianMatrix(rows * rank);
    var v = random.NextGaussianMatrix(cols * rank);
    LittleBitLinearAlgebra.OrthonormalizeColumns(u, rows, rank);
    LittleBitLinearAlgebra.OrthonormalizeColumns(v, cols, rank);
    var spectrum = Enumerable.Range(0, rank).Select(i => 100.0 - 10 * i).ToArray();
    var a = Reassemble(new(u, spectrum, v, rank), rows, cols);
    var noise = random.NextGaussianMatrix(rows * cols);
    for (var i = 0; i < a.Length; ++i)
      a[i] += 1e-3 * noise[i];

    var svd = LittleBitLinearAlgebra.TruncatedSvd(a, rows, cols, rank, 10, 4, new LittleBitRandom(11));

    Assert.That(svd.K, Is.EqualTo(rank));
    Assert.That(svd.S, Is.EqualTo(spectrum).Within(0.05).AsCollection);
    AssertOrthonormalColumns(svd.U, rows, rank);
    var exact = Reassemble(new(u, spectrum, v, rank), rows, cols);
    Assert.That(FrobeniusOfDifference(Reassemble(svd, rows, cols), exact), Is.LessThan(0.1));
  }

  [Test, Category("HappyPath")]
  public void DominantNonNegativePair_FitsAnExactOuterProduct() {
    double[] x = [1, 2, 3, 4], y = [0.5, 1, 2];
    var a = new double[12];
    for (var i = 0; i < 4; ++i)
      for (var j = 0; j < 3; ++j)
        a[i * 3 + j] = x[i] * y[j];
    var (left, right) = LittleBitLinearAlgebra.DominantNonNegativePair(a, 4, 3);
    for (var i = 0; i < 4; ++i)
      for (var j = 0; j < 3; ++j)
        Assert.That(left[i] * right[j], Is.EqualTo(a[i * 3 + j]).Within(1e-9));
    Assert.That(left.Concat(right), Has.All.GreaterThanOrEqualTo(0));
  }

  // ── sign packing ──────────────────────────────────────────────────────

  [Test, Category("RoundTrip")]
  public void SignPacking_RoundTrips([Values(1, 7, 8, 9, 64, 1001)] int count) {
    var random = new Random(count);
    var signs = Enumerable.Range(0, count).Select(_ => random.Next(2) == 0 ? (sbyte)-1 : (sbyte)1).ToArray();
    var packed = LittleBitSignPacking.Pack(signs);
    Assert.That(packed, Has.Length.EqualTo((count + 7) / 8));
    Assert.That(LittleBitSignPacking.Unpack(packed, count), Is.EqualTo(signs).AsCollection);
  }

  [Test, Category("Spec")]
  public void SignPacking_IsMsbFirstWithSetBitsForPlusOneAndZeroCountingAsPlus() {
    sbyte[] signs = [1, -1, -1, 0, -1, -1, -1, 1, 1];
    Assert.That(LittleBitSignPacking.Pack(signs), Is.EqualTo(new byte[] { 0b1001_0001, 0b1000_0000 }).AsCollection);
  }

  // ── bit accounting ────────────────────────────────────────────────────

  [Test, Category("Spec")]
  public void BitsPerWeight_FollowsThePapersAccounting() {
    // LittleBit appendix D: 2r(d_out + d_in) + 32(d_out + d_in) + 32r bits with residual compensation.
    Assert.That(LittleBitLayer.EffectiveBitsPerWeight(4096, 4096, 546, 2),
      Is.EqualTo((2.0 * 546 * 8192 + 32 * 8192 + 32 * 546) / (4096.0 * 4096)).Within(1e-12));
    Assert.That(LittleBitLayer.EffectiveBitsPerWeight(4096, 11008, 100, 1),
      Is.EqualTo((100.0 * 15104 + 16 * 15104 + 16 * 100) / (4096.0 * 11008)).Within(1e-12));
  }

  [TestCase(4096, 4096, 0.55, 2, 546)]
  [TestCase(4096, 4096, 0.1, 2, 86)]
  [TestCase(4096, 4096, 1.0, 2, 1006)]
  [TestCase(4096, 4096, 0.1, 1, 188)]
  [TestCase(64, 64, 0.001, 2, 1)]
  [TestCase(8, 8, 100, 2, 8)]
  [Category("Spec")]
  public void RankForBitsPerWeight_IsTheLargestRankWithinBudget(int rows, int cols, double bpw, int paths, int expected) {
    var rank = LittleBitLayer.RankForBitsPerWeight(rows, cols, bpw, paths);
    Assert.That(rank, Is.EqualTo(expected));
    if (rank > 1 && rank < Math.Min(rows, cols)) {
      Assert.That(LittleBitLayer.EffectiveBitsPerWeight(rows, cols, rank, paths), Is.LessThanOrEqualTo(bpw));
      Assert.That(LittleBitLayer.EffectiveBitsPerWeight(rows, cols, rank + 1, paths), Is.GreaterThan(bpw));
    }
  }

  [Test, Category("Spec")]
  public void QuantizedLayer_ReportsAndStoresWhatItsBitBudgetAllows() {
    const int rows = 96, cols = 64;
    var w = SpikyLowRankPlusNoise(rows, cols, 1);
    var layer = LittleBitQuantizer.Quantize(w, rows, cols, new() { BitsPerWeight = 1.0, OptimizationSteps = 0 });

    Assert.That(layer.Rank, Is.EqualTo(LittleBitLayer.RankForBitsPerWeight(rows, cols, 1.0, 2)));
    Assert.That(layer.HasResidual, Is.True);
    Assert.That(layer.BitsPerWeight, Is.LessThanOrEqualTo(1.0));
    var storedBits = layer.Paths.Sum(p => 8L * (p.RowSigns.Length + p.ColumnSigns.Length)
      + 16L * (p.RowScale.Length + p.ColumnScale.Length + p.LatentScale.Length));
    // Only the byte padding of the two sign matrices per path separates storage from the formula.
    Assert.That(storedBits / (double)(rows * cols), Is.EqualTo(layer.BitsPerWeight).Within(2 * 2 * 8.0 / (rows * cols)));
  }

  // ── reconstruction quality ────────────────────────────────────────────

  [Test, Category("HappyPath")]
  public void LittleBit2_ErrorFallsAsTheRankGrows() {
    const int rows = 96, cols = 64;
    var w = SpikyLowRankPlusNoise(rows, cols, 2);
    var errors = new[] { 2, 8, 32 }
      .Select(r => Error(w, rows, cols, new() { Variant = LittleBitVariant.LittleBit2, Rank = r, OptimizationSteps = 0 }))
      .ToArray();
    Assert.That(errors, Is.Ordered.Descending);
    Assert.That(errors[^1], Is.LessThan(0.3));
  }

  [Test, Category("HappyPath")]
  public void LittleBit2_IsNotWorseThanLittleBit([Values(4, 16)] int rank) {
    const int rows = 96, cols = 64;
    var w = SpikyLowRankPlusNoise(rows, cols, 3);
    var lb1 = Error(w, rows, cols, new() { Variant = LittleBitVariant.LittleBit, Rank = rank, OptimizationSteps = 0 });
    var lb2 = Error(w, rows, cols, new() { Variant = LittleBitVariant.LittleBit2, Rank = rank, OptimizationSteps = 0 });
    Assert.That(lb2, Is.LessThanOrEqualTo(lb1));
  }

  [Test, Category("HappyPath")]
  public void ResidualCompensation_ImprovesOnThePrimaryPathAlone() {
    const int rows = 96, cols = 64;
    var w = SpikyLowRankPlusNoise(rows, cols, 4);
    var single = Error(w, rows, cols, new() { Rank = 8, ResidualCompensation = false, OptimizationSteps = 0 });
    var dual = Error(w, rows, cols, new() { Rank = 8, ResidualCompensation = true, OptimizationSteps = 0 });
    Assert.That(dual, Is.LessThan(single));
  }

  [Test, Category("HappyPath")]
  public void Optimization_ReducesTheErrorOfTheDualSvidStart(
      [Values(LittleBitVariant.LittleBit, LittleBitVariant.LittleBit2)] LittleBitVariant variant,
      [Values(LittleBitGradientEstimator.StraightThrough, LittleBitGradientEstimator.SmoothSign)] LittleBitGradientEstimator estimator) {
    const int rows = 96, cols = 64;
    var w = SpikyLowRankPlusNoise(rows, cols, 5);
    var start = Error(w, rows, cols, new() { Variant = variant, Rank = 8, OptimizationSteps = 0 });
    var trained = Error(w, rows, cols, new() { Variant = variant, Rank = 8, OptimizationSteps = 40, GradientEstimator = estimator });
    Assert.That(trained, Is.LessThan(start));
  }

  [Test, Category("HappyPath")]
  public void Calibration_DistillsTheLayerOutputsBetterThanWeightFitting() {
    const int rows = 96, cols = 64, samples = 48;
    var w = SpikyLowRankPlusNoise(rows, cols, 6);
    var x = GaussianInputs(samples * cols, 60);
    // Activations concentrated on a few input channels, as in real hidden states.
    for (var s = 0; s < samples; ++s)
      for (var j = 0; j < cols; ++j)
        x[s * cols + j] *= j < 8 ? 8 : 1;
    var options = new LittleBitOptions { Rank = 8, OptimizationSteps = 40 };

    var start = LittleBitQuantizer.Quantize(w, rows, cols, options with { OptimizationSteps = 0 }).Reconstruct();
    var weightFit = LittleBitQuantizer.Quantize(w, rows, cols, options).Reconstruct();
    var distilled = LittleBitQuantizer.Quantize(w, rows, cols, options, x, samples).Reconstruct();

    var startError = LittleBitQuantizer.RelativeOutputError(w, start, rows, cols, x, samples);
    var weightFitError = LittleBitQuantizer.RelativeOutputError(w, weightFit, rows, cols, x, samples);
    var distilledError = LittleBitQuantizer.RelativeOutputError(w, distilled, rows, cols, x, samples);
    Assert.That(distilledError, Is.LessThan(startError));
    Assert.That(distilledError, Is.LessThan(weightFitError));
  }

  [Test, Category("HappyPath")]
  public void Quantize_IsDeterministicForASeed() {
    const int rows = 80, cols = 70;
    var w = SpikyLowRankPlusNoise(rows, cols, 7);
    var options = new LittleBitOptions { Rank = 6, OptimizationSteps = 5 };
    var a = LittleBitQuantizer.Quantize(w, rows, cols, options).Reconstruct();
    var b = LittleBitQuantizer.Quantize(w, rows, cols, options).Reconstruct();
    Assert.That(a, Is.EqualTo(b).AsCollection);
  }

  [Test, Category("EdgeCase")]
  public void Quantize_AllZeroMatrix_ReconstructsZero() {
    var layer = LittleBitQuantizer.Quantize(new float[32 * 32], 32, 32, new() { Rank = 4 });
    Assert.That(layer.Reconstruct(), Has.All.EqualTo(0f));
  }

  [Test, Category("Exception")]
  public void Quantize_RejectsMismatchedOrNonFiniteInput() {
    Assert.Throws<ArgumentException>(() => LittleBitQuantizer.Quantize(new float[10], 3, 4));
    var w = new float[16];
    w[3] = float.NaN;
    Assert.Throws<ArgumentException>(() => LittleBitQuantizer.Quantize(w, 4, 4));
    Assert.Throws<ArgumentException>(() => LittleBitQuantizer.Quantize(new float[16], 4, 4, null, new float[5], 2));
  }

  // ── safetensors ───────────────────────────────────────────────────────

  [Test, Category("RoundTrip")]
  public void SafeTensors_WriteThenRead_KeepsNamesShapesOffsetsAndMetadata() {
    using var ms = new MemoryStream();
    SafeTensors.Write(ms, [
      ("a", "F32", [2, 3], new byte[24]),
      ("b.bias", "BF16", [5], new byte[10]),
      ("c", "I64", [1], [1, 2, 3, 4, 5, 6, 7, 8]),
    ], new Dictionary<string, string> { ["format"] = "pt" });
    var bytes = ms.ToArray();
    Assert.That(BinaryPrimitives.ReadUInt64LittleEndian(bytes) % 8, Is.Zero, "header padded to 8 bytes");

    ms.Position = 0;
    var header = SafeTensors.ReadHeader(ms);
    Assert.That(header.Tensors.Select(t => t.Name), Is.EqualTo(new[] { "a", "b.bias", "c" }).AsCollection);
    Assert.That(header.Tensors[0].Shape, Is.EqualTo(new long[] { 2, 3 }).AsCollection);
    Assert.That(header.Tensors[1].Begin, Is.EqualTo(24));
    Assert.That(header.Tensors[2].End, Is.EqualTo(42));
    Assert.That(header.DataLength, Is.EqualTo(42));
    Assert.That(header.Metadata["format"], Is.EqualTo("pt"));
    Assert.That(ms.Length - ms.Position, Is.EqualTo(42));
  }

  [Test, Category("Exception")]
  public void SafeTensors_RejectsInconsistentHeaders() {
    static SafeTensorsHeader Parse(string json) => SafeTensors.ParseHeader(System.Text.Encoding.UTF8.GetBytes(json));
    Assert.Throws<InvalidDataException>(() => Parse("[1]"));
    Assert.Throws<InvalidDataException>(() => Parse("{\"a\":{\"dtype\":\"F32\",\"shape\":[2],\"data_offsets\":[0,4]}}"));
    Assert.Throws<InvalidDataException>(() => Parse(
      "{\"a\":{\"dtype\":\"F32\",\"shape\":[2],\"data_offsets\":[0,8]},\"b\":{\"dtype\":\"F32\",\"shape\":[1],\"data_offsets\":[4,8]}}"));
    Assert.Throws<InvalidDataException>(() => Parse("{\"a\":{\"dtype\":\"F32\",\"shape\":[-1],\"data_offsets\":[0,0]}}"));
    Assert.Throws<InvalidDataException>(() => Parse(
      "{\"a\":{\"dtype\":\"F32\",\"shape\":[1],\"data_offsets\":[0,4]},\"a\":{\"dtype\":\"F32\",\"shape\":[1],\"data_offsets\":[4,8]}}"));
  }

  [Test, Category("Spec")]
  public void FloatConversions_RoundTripAndRoundToNearestEven() {
    float[] values = [0f, 1f, -2.5f, 3.14159f, 65504f, 1e-3f];
    Assert.That(SafeTensors.ToSingle(SafeTensors.FromSingle(values, "F32"), "F32"), Is.EqualTo(values).AsCollection);
    Assert.That(SafeTensors.ToSingle(SafeTensors.FromSingle(values, "F16"), "F16"),
      Is.EqualTo(values.Select(v => (float)(Half)v)).AsCollection);
    // bfloat16 keeps the top 16 bits: 1 + 2^-8 is a tie and rounds to even (1.0); 1 + 3·2^-8 rounds up.
    Assert.That(SafeTensors.ToBFloat16(1f + 1f / 256), Is.EqualTo(0x3F80));
    Assert.That(SafeTensors.ToBFloat16(1f + 3f / 256), Is.EqualTo(0x3F82));
    Assert.That(SafeTensors.ToSingle(SafeTensors.FromSingle([-2.5f, 1f], "BF16"), "BF16"), Is.EqualTo(new[] { -2.5f, 1f }).AsCollection);
  }

  // ── container ─────────────────────────────────────────────────────────

  private static byte[] Checkpoint(out Dictionary<string, (string DType, long[] Shape, byte[] Data)> tensors) {
    var proj = SpikyLowRankPlusNoise(96, 64, 8);
    var up = SpikyLowRankPlusNoise(64, 80, 9);
    var down = SpikyLowRankPlusNoise(80, 64, 10);
    var embed = SpikyLowRankPlusNoise(100, 64, 11);
    var bias = new float[96];
    for (var i = 0; i < bias.Length; ++i)
      bias[i] = i * 0.01f;
    tensors = new() {
      ["model.embed_tokens.weight"] = ("F32", [100, 64], SafeTensors.FromSingle(embed, "F32")),
      ["layers.0.q_proj.weight"] = ("F32", [96, 64], SafeTensors.FromSingle(proj, "F32")),
      ["layers.0.q_proj.bias"] = ("F32", [96], SafeTensors.FromSingle(bias, "F32")),
      ["layers.0.up_proj.weight"] = ("F16", [64, 80], SafeTensors.FromSingle(up, "F16")),
      ["layers.0.down_proj.weight"] = ("BF16", [80, 64], SafeTensors.FromSingle(down, "BF16")),
      ["layers.0.step"] = ("I64", [1], [42, 0, 0, 0, 0, 0, 0, 0]),
    };
    using var ms = new MemoryStream();
    SafeTensors.Write(ms, tensors.Select(t => (t.Key, t.Value.DType, t.Value.Shape, t.Value.Data)),
      new Dictionary<string, string> { ["format"] = "pt" });
    return ms.ToArray();
  }

  private static readonly LittleBitContainerOptions SmallTensors = new() {
    MinElements = 1024,
    Quantizer = new() { BitsPerWeight = 2.0, OptimizationSteps = 8 },
  };

  private static byte[] Compress(byte[] safetensors, LittleBitContainerOptions? options = null) {
    using var input = new MemoryStream(safetensors);
    using var output = new MemoryStream();
    LittleBitContainer.Compress(input, output, options ?? SmallTensors);
    return output.ToArray();
  }

  private static byte[] Decompress(byte[] container) {
    using var input = new MemoryStream(container);
    using var output = new MemoryStream();
    LittleBitContainer.Decompress(input, output);
    return output.ToArray();
  }

  [Test, Category("RoundTrip")]
  public void Container_RoundTrip_KeepsTheLayoutAndUntouchedTensorsAndApproximatesTheRest() {
    var original = Checkpoint(out var tensors);
    var container = Compress(original);
    var restored = Decompress(container);

    Assert.That(restored, Has.Length.EqualTo(original.Length));
    using var originalStream = new MemoryStream(original);
    using var restoredStream = new MemoryStream(restored);
    var before = SafeTensors.ReadHeader(originalStream);
    var after = SafeTensors.ReadHeader(restoredStream);
    Assert.That(after.HeaderJson, Is.EqualTo(before.HeaderJson).AsCollection, "header verbatim");
    var dataStart = 8 + before.HeaderJson.Length;

    foreach (var t in before.Tensors) {
      var originalBytes = original.AsSpan(dataStart + (int)t.Begin, (int)t.Length).ToArray();
      var restoredBytes = restored.AsSpan(dataStart + (int)t.Begin, (int)t.Length).ToArray();
      var quantized = t.Name is "layers.0.q_proj.weight" or "layers.0.up_proj.weight" or "layers.0.down_proj.weight";
      if (!quantized) {
        Assert.That(restoredBytes, Is.EqualTo(originalBytes).AsCollection, $"{t.Name} byte-exact");
        continue;
      }

      var error = LittleBitQuantizer.RelativeError(SafeTensors.ToSingle(originalBytes, t.DType), SafeTensors.ToSingle(restoredBytes, t.DType));
      Assert.That(error, Is.GreaterThan(0).And.LessThan(0.5), $"{t.Name} is approximated (lossy)");
    }

    Assert.That(tensors, Has.Count.EqualTo(before.Tensors.Count));
  }

  [Test, Category("Spec")]
  public void Container_Describe_ReportsWhatWasQuantisedAndAtWhichRate() {
    var container = Compress(Checkpoint(out _));
    using var input = new MemoryStream(container);
    var summary = LittleBitContainer.Describe(input).ToDictionary(s => s.Name);

    Assert.That(summary.Values.Where(s => s.Quantized).Select(s => s.Name),
      Is.EquivalentTo(new[] { "layers.0.q_proj.weight", "layers.0.up_proj.weight", "layers.0.down_proj.weight" }));
    Assert.That(summary["model.embed_tokens.weight"].Quantized, Is.False, "embeddings stay full precision");
    var q = summary["layers.0.up_proj.weight"];
    Assert.That(q.DType, Is.EqualTo("F16"));
    Assert.That(q.Shape, Is.EqualTo(new long[] { 64, 80 }).AsCollection);
    Assert.That(q.Paths, Is.EqualTo(2));
    Assert.That(q.Variant, Is.EqualTo(LittleBitVariant.LittleBit2));
    Assert.That(q.Rank, Is.EqualTo(LittleBitLayer.RankForBitsPerWeight(64, 80, 2.0, 2)));
    Assert.That(q.BitsPerWeight, Is.LessThanOrEqualTo(2.0));
  }

  [Test, Category("HappyPath")]
  public void Container_IsSmallerThanTheCheckpointWhenWeightsDominate() {
    var original = Checkpoint(out _);
    var container = Compress(original, SmallTensors with { ExcludedNames = [] });
    Assert.That(container.Length, Is.LessThan(original.Length / 4));
  }

  [Test, Category("Exception")]
  public void Container_DetectsCorruptionAndTruncation() {
    var container = Compress(Checkpoint(out _));
    var flipped = (byte[])container.Clone();
    flipped[flipped.Length / 2] ^= 0x10;
    Assert.That(() => Decompress(flipped), Throws.InstanceOf<InvalidDataException>());
    Assert.That(() => Decompress(container[..^10]), Throws.InstanceOf<InvalidDataException>());
    var badMagic = (byte[])container.Clone();
    badMagic[0] = (byte)'X';
    Assert.That(() => Decompress(badMagic), Throws.InstanceOf<InvalidDataException>());
  }

  [Test, Category("Spec")]
  public void Container_StartsWithTheDocumentedPreamble() {
    var container = Compress(Checkpoint(out _));
    Assert.That(container[..8], Is.EqualTo(new byte[] { 0x4C, 0x42, 0x49, 0x54, 0x1A, 0x0A, 1, 0 }).AsCollection);
  }

  // ── registration ──────────────────────────────────────────────────────

  [Test, Category("HappyPath")]
  public void Descriptor_IsRegisteredDetectedAndRoundTripsThroughTheStreamOperations() {
    FormatRegistration.EnsureInitialized();
    Assert.That(FormatRegistry.GetById("LittleBit"), Is.InstanceOf<LittleBitFormatDescriptor>());
    var ops = FormatRegistry.GetStreamOps("LittleBit");
    Assert.That(ops, Is.Not.Null);
    Assert.That(FormatDetector.DetectByExtension("model.lbit").ToString(), Is.EqualTo("LittleBit"));

    var original = Checkpoint(out _);
    using var compressed = new MemoryStream();
    ops!.Compress(new MemoryStream(original), compressed, new FormatCreateOptions("littlebit") {
      FormatSpecific = new() { ["BitsPerWeight"] = "2.0", ["Steps"] = "4", ["MinElements"] = "1024" },
    });
    Assert.That(FormatDetector.DetectByMagic(compressed.ToArray()).ToString(), Is.EqualTo("LittleBit"));

    compressed.Position = 0;
    var summary = LittleBitContainer.Describe(compressed);
    Assert.That(summary.Where(s => s.Quantized).Select(s => s.Variant), Has.All.EqualTo(LittleBitVariant.LittleBit));

    compressed.Position = 0;
    using var restored = new MemoryStream();
    ops.Decompress(compressed, restored);
    Assert.That(restored.Length, Is.EqualTo(original.Length));
  }

  [Test, Category("Exception")]
  public void Descriptor_RejectsUnknownMethodsAndBadBudgets() {
    Assert.Throws<NotSupportedException>(() => LittleBitFormatDescriptor.ParseOptions(new("gzip")));
    Assert.Throws<ArgumentException>(() => LittleBitFormatDescriptor.ParseOptions(new() { FormatSpecific = new() { ["BitsPerWeight"] = "-1" } }));
    Assert.That(LittleBitFormatDescriptor.ParseOptions(new()).Quantizer.Variant, Is.EqualTo(LittleBitVariant.LittleBit2));
  }
}
