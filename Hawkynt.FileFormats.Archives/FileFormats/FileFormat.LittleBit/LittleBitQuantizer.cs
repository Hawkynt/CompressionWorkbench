using static FileFormat.LittleBit.LittleBitLinearAlgebra;

namespace FileFormat.LittleBit;

/// <summary>How the gradient passes through <c>sign(x)</c> during the optimisation stage.</summary>
public enum LittleBitGradientEstimator {
  /// <summary>Straight-through estimator: the gradient of <c>sign(x)</c> is taken as 1.</summary>
  StraightThrough,

  /// <summary>
  /// SmoothSign (LittleBit §4.1, appendix B.2): the backward pass uses the derivative of
  /// <c>tanh(k·x)</c>, here with <c>x</c> measured in units of the factor's RMS.
  /// </summary>
  SmoothSign,
}

/// <summary>Settings for <see cref="LittleBitQuantizer"/>.</summary>
public sealed record LittleBitOptions {
  /// <summary>Gets the initialisation: LittleBit (Dual-SVID) or LittleBit-2 (Joint-ITQ, then Dual-SVID). Default LittleBit-2.</summary>
  public LittleBitVariant Variant { get; init; } = LittleBitVariant.LittleBit2;

  /// <summary>
  /// Gets the target effective bits per weight; the rank is the largest that stays within it
  /// (<see cref="LittleBitLayer.RankForBitsPerWeight"/>). Ignored when <see cref="Rank"/> is set.
  /// Default 0.55, the middle of the 0.3–0.55 range LittleBit names as the best trade-off.
  /// </summary>
  public double BitsPerWeight { get; init; } = 0.55;

  /// <summary>Gets an explicit latent rank per path, overriding <see cref="BitsPerWeight"/>.</summary>
  public int? Rank { get; init; }

  /// <summary>Gets whether a second, residual path is added (residual compensation). Default on, as in both papers.</summary>
  public bool ResidualCompensation { get; init; } = true;

  /// <summary>
  /// Gets the number of optimisation steps after initialisation: Adam with a cosine-decayed step
  /// on the latent factors and the three scales of every path, the sign passed through
  /// <see cref="GradientEstimator"/>. 0 keeps the Dual-SVID initialisation. Default 32.
  /// </summary>
  public int OptimizationSteps { get; init; } = 32;

  /// <summary>Gets the Adam step size, relative to the RMS of each parameter tensor at initialisation. Default 0.02.</summary>
  public double LearningRate { get; init; } = 0.02;

  /// <summary>Gets the sign gradient estimator. Default <see cref="LittleBitGradientEstimator.StraightThrough"/>.</summary>
  public LittleBitGradientEstimator GradientEstimator { get; init; } = LittleBitGradientEstimator.StraightThrough;

  /// <summary>Gets the SmoothSign sharpness <c>k</c> (per factor RMS). Default 100, the papers' value.</summary>
  public double SmoothSignSharpness { get; init; } = 100;

  /// <summary>Gets the Joint-ITQ alternations for LittleBit-2. Default 50, which the LittleBit-2 paper reports as converged.</summary>
  public int ItqIterations { get; init; } = 50;

  /// <summary>Gets the randomized-SVD oversampling (extra sampled columns). Default 10.</summary>
  public int SvdOversampling { get; init; } = 10;

  /// <summary>Gets the randomized-SVD power (subspace) iterations. Default 4.</summary>
  public int SvdPowerIterations { get; init; } = 4;

  /// <summary>Gets the seed of every random choice (SVD sketch, initial rotation), so a run is reproducible.</summary>
  public ulong Seed { get; init; } = 0x4C42_4954_5157_5631UL;
}

/// <summary>
/// LittleBit and LittleBit-2 weight compression for one matrix <c>W</c> (<c>d_out × d_in</c>):
/// <c>Ŵ = Σ_paths diag(h)·sign(U)·diag(l)·sign(V)ᵀ·diag(g)</c>. LOSSY by design — like JPEG or
/// MP3 the result approximates the original, at a fraction of a bit per weight.
/// </summary>
/// <remarks>
/// <para>Initialisation is Dual-SVID (LittleBit §3.2): a truncated SVD gives
/// <c>Û = U_r·Σ_r^½</c>, <c>V̂ = V_r·Σ_r^½</c>; the signs become the binary factors and rank-1
/// approximations <c>|Û| ≈ h·l_uᵀ</c>, <c>|V̂| ≈ g·l_vᵀ</c> give the scales, <c>l = l_u ⊙ l_v</c>.
/// LittleBit-2 (§4.3–4.4, algorithm 1) first rotates both factors by an orthogonal <c>R</c> found
/// by alternating <c>B = sign([Û; V̂]·R)</c> and the Procrustes update <c>R = Ψ·Φᵀ</c> from
/// <c>SVD(Bᵀ·[Û; V̂]) = Φ·Ω·Ψᵀ</c>, starting from a random rotation.</para>
/// <para>Residual compensation (LittleBit §3.3) initialises a second path the same way on
/// <c>W − Ŵ_primary</c>.</para>
/// <para>The optimisation stage stands in for the papers' quantisation-aware training at the
/// level of one layer: with no calibration input it minimises the relative weight error
/// <c>‖W − Ŵ‖²_F / ‖W‖²_F</c>; given calibration activations <c>X</c> it minimises the relative
/// output error <c>‖X·Wᵀ − X·Ŵᵀ‖²_F / ‖X·Wᵀ‖²_F</c>, layer-wise distillation with the original
/// layer as teacher. The best state seen is kept, so optimisation never ends worse than its start.
/// Whole-model distillation over a training corpus is out of scope: nothing here runs a model.</para>
/// </remarks>
public static class LittleBitQuantizer {

  /// <summary>Compresses a row-major <c>rows × cols</c> weight matrix, minimising the weight error.</summary>
  public static LittleBitLayer Quantize(ReadOnlySpan<float> weights, int rows, int cols, LittleBitOptions? options = null)
    => Quantize(weights, rows, cols, options, [], 0);

  /// <summary>
  /// Compresses a row-major <c>rows × cols</c> weight matrix. With calibration activations
  /// (<paramref name="calibrationRows"/> rows of <paramref name="cols"/> inputs each, row-major)
  /// the optimisation matches the layer's outputs on them instead of its weights.
  /// </summary>
  public static LittleBitLayer Quantize(ReadOnlySpan<float> weights, int rows, int cols, LittleBitOptions? options,
      ReadOnlySpan<float> calibration, int calibrationRows) {
    options ??= new();
    ArgumentOutOfRangeException.ThrowIfNegativeOrZero(rows);
    ArgumentOutOfRangeException.ThrowIfNegativeOrZero(cols);
    if (weights.Length != (long)rows * cols)
      throw new ArgumentException($"Expected {(long)rows * cols} weights for a {rows}×{cols} matrix, got {weights.Length}.", nameof(weights));
    ArgumentOutOfRangeException.ThrowIfNegative(calibrationRows);
    if (calibration.Length != (long)calibrationRows * cols)
      throw new ArgumentException($"Expected {calibrationRows}×{cols} calibration values, got {calibration.Length}.", nameof(calibration));
    ArgumentOutOfRangeException.ThrowIfNegative(options.OptimizationSteps);
    foreach (var value in weights)
      if (!float.IsFinite(value))
        throw new ArgumentException("The weight matrix contains a NaN or infinite value.", nameof(weights));

    var pathCount = options.ResidualCompensation ? 2 : 1;
    var rank = options.Rank is { } explicitRank
      ? Math.Clamp(explicitRank, 1, Math.Min(rows, cols))
      : LittleBitLayer.RankForBitsPerWeight(rows, cols, options.BitsPerWeight, pathCount);

    var w = new double[weights.Length];
    for (var i = 0; i < w.Length; ++i)
      w[i] = weights[i];

    var random = new LittleBitRandom(options.Seed);
    var paths = new List<PathState>(pathCount);
    var primary = Initialize(w, rows, cols, rank, options, random);
    paths.Add(primary);
    if (pathCount == 2) {
      var residual = (double[])w.Clone();
      var approx = new double[w.Length];
      primary.AccumulateInto(approx, rows, cols);
      for (var i = 0; i < residual.Length; ++i)
        residual[i] -= approx[i];
      paths.Add(Initialize(residual, rows, cols, rank, options, random));
    }

    if (options.OptimizationSteps > 0) {
      IObjective objective = calibrationRows > 0
        ? new OutputObjective(w, rows, cols, ToDouble(calibration), calibrationRows)
        : new WeightObjective(w, rows, cols);
      if (objective.IsTrivial)
        objective = new WeightObjective(w, rows, cols);
      if (!objective.IsTrivial)
        Optimize(paths, objective, options);
    }

    return new(rows, cols, options.Variant, [.. paths.Select(p => p.ToPath(rows, cols))]);
  }

  /// <summary>Relative Frobenius error <c>‖W − Ŵ‖_F / ‖W‖_F</c> (0 for an exact match, or when both are zero).</summary>
  public static double RelativeError(ReadOnlySpan<float> original, ReadOnlySpan<float> approximation) {
    if (original.Length != approximation.Length)
      throw new ArgumentException("The matrices differ in size.", nameof(approximation));

    double error = 0, energy = 0;
    for (var i = 0; i < original.Length; ++i) {
      double d = original[i] - approximation[i];
      error += d * d;
      energy += (double)original[i] * original[i];
    }

    return energy == 0 ? Math.Sqrt(error) : Math.Sqrt(error / energy);
  }

  /// <summary>
  /// Relative output error <c>‖X·Wᵀ − X·Ŵᵀ‖_F / ‖X·Wᵀ‖_F</c> of a <c>rows × cols</c> layer on
  /// <paramref name="inputRows"/> input rows <paramref name="inputs"/>.
  /// </summary>
  public static double RelativeOutputError(ReadOnlySpan<float> original, ReadOnlySpan<float> approximation, int rows, int cols,
      ReadOnlySpan<float> inputs, int inputRows) {
    if (original.Length != (long)rows * cols || approximation.Length != original.Length || inputs.Length != (long)inputRows * cols)
      throw new ArgumentException("The matrix or input sizes do not match the stated dimensions.");

    var x = ToDouble(inputs);
    var reference = MultiplyTransposedRight(x, ToDouble(original), inputRows, cols, rows);
    var approx = MultiplyTransposedRight(x, ToDouble(approximation), inputRows, cols, rows);
    double error = 0, energy = 0;
    for (var i = 0; i < reference.Length; ++i) {
      var d = reference[i] - approx[i];
      error += d * d;
      energy += reference[i] * reference[i];
    }

    return energy == 0 ? Math.Sqrt(error) : Math.Sqrt(error / energy);
  }

  private static double[] ToDouble(ReadOnlySpan<float> values) {
    var result = new double[values.Length];
    for (var i = 0; i < values.Length; ++i)
      result[i] = values[i];
    return result;
  }

  // ── initialisation ──────────────────────────────────────────────────

  private static PathState Initialize(double[] w, int rows, int cols, int rank, LittleBitOptions options, LittleBitRandom random) {
    var svd = TruncatedSvd(w, rows, cols, rank, options.SvdOversampling, options.SvdPowerIterations, random);
    var k = svd.K;
    var u = new double[rows * rank];
    var v = new double[cols * rank];
    for (var c = 0; c < k; ++c) {
      var root = Math.Sqrt(svd.S[c]);
      for (var i = 0; i < rows; ++i)
        u[i * rank + c] = svd.U[i * k + c] * root;
      for (var j = 0; j < cols; ++j)
        v[j * rank + c] = svd.V[j * k + c] * root;
    }

    if (options.Variant == LittleBitVariant.LittleBit2 && options.ItqIterations > 0)
      RotateForBinarization(u, v, rows, cols, rank, options.ItqIterations, random);

    var (h, lu) = DominantNonNegativePair(Abs(u), rows, rank);
    var (g, lv) = DominantNonNegativePair(Abs(v), cols, rank);
    var l = new double[rank];
    for (var c = 0; c < rank; ++c)
      l[c] = lu[c] * lv[c];
    return new(u, v, h, g, l, rank);
  }

  /// <summary>
  /// LittleBit-2 Joint-ITQ: finds an orthogonal <c>R</c> minimising <c>‖B − Z·R‖²</c> over
  /// <c>B ∈ {±1}</c> for <c>Z = [U; V]</c> and replaces <c>U, V</c> by <c>U·R, V·R</c>, which
  /// leaves <c>U·Vᵀ</c> unchanged.
  /// </summary>
  private static void RotateForBinarization(double[] u, double[] v, int rows, int cols, int rank, int iterations, LittleBitRandom random) {
    var total = rows + cols;
    var z = new double[total * rank];
    Array.Copy(u, z, u.Length);
    Array.Copy(v, 0, z, u.Length, v.Length);

    var r = RandomOrthogonal(rank, random);
    var b = new double[total * rank];
    for (var it = 0; it < iterations; ++it) {
      var zr = Multiply(z, r, total, rank, rank);
      for (var i = 0; i < zr.Length; ++i)
        b[i] = zr[i] >= 0 ? 1 : -1;
      var m = MultiplyTransposedLeft(b, z, total, rank, rank); // Bᵀ·Z = Φ·Ω·Ψᵀ
      var svd = JacobiSvd(m, rank, rank);
      r = MultiplyTransposedRight(svd.V, svd.U, rank, rank, rank); // R = Ψ·Φᵀ
    }

    var rotated = Multiply(z, r, total, rank, rank);
    Array.Copy(rotated, u, u.Length);
    Array.Copy(rotated, u.Length, v, 0, v.Length);
  }

  private static double[] Abs(double[] values) {
    var result = new double[values.Length];
    for (var i = 0; i < values.Length; ++i)
      result[i] = Math.Abs(values[i]);
    return result;
  }

  // ── optimisation ────────────────────────────────────────────────────

  /// <summary>Adam over every path's latent factors and scales with a cosine-decayed step.</summary>
  private static void Optimize(List<PathState> paths, IObjective objective, LittleBitOptions options) {
    const double beta1 = 0.9, beta2 = 0.999, epsilon = 1e-12;
    var parameters = paths.SelectMany(p => p.Parameters()).Select(p => new AdamSlot(p)).ToArray();
    var gradients = paths.Select(p => new PathGradient(p)).ToArray();

    var best = paths.Select(p => p.Clone()).ToArray();
    var bestLoss = double.PositiveInfinity;
    var steps = options.OptimizationSteps;
    for (var step = 0; step <= steps; ++step) {
      var loss = objective.Evaluate(paths, gradients, step < steps);
      if (loss < bestLoss) {
        bestLoss = loss;
        for (var p = 0; p < paths.Count; ++p)
          best[p] = paths[p].Clone();
      }

      if (step == steps)
        break;

      for (var p = 0; p < paths.Count; ++p)
        gradients[p].ThroughSign(paths[p], options);

      var rate = options.LearningRate * 0.5 * (1 + Math.Cos(Math.PI * step / steps));
      var correction1 = 1 - Math.Pow(beta1, step + 1);
      var correction2 = 1 - Math.Pow(beta2, step + 1);
      var slot = 0;
      foreach (var gradient in gradients)
        foreach (var g in gradient.All()) {
          var adam = parameters[slot++];
          var x = adam.Values;
          var stepSize = rate * adam.Scale;
          for (var i = 0; i < x.Length; ++i) {
            adam.M[i] = beta1 * adam.M[i] + (1 - beta1) * g[i];
            adam.V[i] = beta2 * adam.V[i] + (1 - beta2) * g[i] * g[i];
            var mHat = adam.M[i] / correction1;
            var vHat = adam.V[i] / correction2;
            x[i] -= stepSize * mHat / (Math.Sqrt(vHat) + epsilon);
          }
        }
    }

    for (var p = 0; p < paths.Count; ++p)
      paths[p] = best[p];
  }

  private sealed class AdamSlot(double[] values) {
    public double[] Values { get; } = values;
    public double[] M { get; } = new double[values.Length];
    public double[] V { get; } = new double[values.Length];
    public double Scale { get; } = Rms(values) is var rms && rms > 0 ? rms : 1e-3;
  }

  private static double Rms(double[] values) {
    if (values.Length == 0)
      return 0;

    var s = 0.0;
    foreach (var x in values)
      s += x * x;
    return Math.Sqrt(s / values.Length);
  }

  /// <summary>The trainable parameters of one path: latent factors and scales.</summary>
  private sealed class PathState(double[] u, double[] v, double[] h, double[] g, double[] l, int rank) {
    public double[] U { get; private set; } = u;
    public double[] V { get; private set; } = v;
    public double[] H { get; private set; } = h;
    public double[] G { get; private set; } = g;
    public double[] L { get; private set; } = l;
    public int Rank { get; } = rank;

    public IEnumerable<double[]> Parameters() => [this.U, this.V, this.H, this.G, this.L];

    public PathState Clone() => new((double[])this.U.Clone(), (double[])this.V.Clone(), (double[])this.H.Clone(),
      (double[])this.G.Clone(), (double[])this.L.Clone(), this.Rank);

    public static double[] Signs(double[] latent) {
      var b = new double[latent.Length];
      for (var i = 0; i < b.Length; ++i)
        b[i] = latent[i] >= 0 ? 1 : -1;
      return b;
    }

    /// <summary><c>P = Ub·diag(l)·Vbᵀ</c>, <c>rows × cols</c>.</summary>
    public double[] Core(int rows, int cols, out double[] ub, out double[] vb) {
      ub = Signs(this.U);
      vb = Signs(this.V);
      var left = new double[ub.Length];
      for (var i = 0; i < rows; ++i)
        for (var k = 0; k < this.Rank; ++k)
          left[i * this.Rank + k] = ub[i * this.Rank + k] * this.L[k];
      return MultiplyTransposedRight(left, vb, rows, this.Rank, cols);
    }

    public void AccumulateInto(double[] target, int rows, int cols) {
      var core = this.Core(rows, cols, out _, out _);
      for (var i = 0; i < rows; ++i)
        for (var j = 0; j < cols; ++j)
          target[i * cols + j] += this.H[i] * core[i * cols + j] * this.G[j];
    }

    /// <summary>
    /// Freezes the path: signs packed, scales rebalanced so <c>h</c>, <c>g</c> and <c>l</c> have
    /// equal RMS (the product is unchanged, the FP16 rounding is not lopsided) and stored as FP16.
    /// </summary>
    public LittleBitPath ToPath(int rows, int cols) {
      double rh = Rms(this.H), rg = Rms(this.G), rl = Rms(this.L);
      double fh = 1, fg = 1, fl = 1;
      if (rh > 0 && rg > 0 && rl > 0) {
        var target = Math.Cbrt(rh * rg * rl);
        fh = target / rh;
        fg = target / rg;
        fl = target / rl;
      }

      return new(rows, cols, this.Rank,
        ToHalf(this.H, fh), ToHalf(this.G, fg), ToHalf(this.L, fl),
        LittleBitSignPacking.Pack(SignBytes(this.U)), LittleBitSignPacking.Pack(SignBytes(this.V)));
    }

    private static sbyte[] SignBytes(double[] latent) {
      var signs = new sbyte[latent.Length];
      for (var i = 0; i < signs.Length; ++i)
        signs[i] = latent[i] >= 0 ? (sbyte)1 : (sbyte)-1;
      return signs;
    }

    private static Half[] ToHalf(double[] values, double factor) {
      var result = new Half[values.Length];
      for (var i = 0; i < values.Length; ++i)
        result[i] = (Half)(values[i] * factor);
      return result;
    }
  }

  /// <summary>Gradient buffers of one path, shaped like its parameters.</summary>
  private sealed class PathGradient(PathState state) {
    public double[] U { get; } = new double[state.U.Length];
    public double[] V { get; } = new double[state.V.Length];
    public double[] H { get; } = new double[state.H.Length];
    public double[] G { get; } = new double[state.G.Length];
    public double[] L { get; } = new double[state.L.Length];

    public IEnumerable<double[]> All() => [this.U, this.V, this.H, this.G, this.L];

    /// <summary>Turns <c>∂L/∂Ub</c>, <c>∂L/∂Vb</c> into gradients of the latent factors.</summary>
    public void ThroughSign(PathState path, LittleBitOptions options) {
      if (options.GradientEstimator != LittleBitGradientEstimator.SmoothSign)
        return;

      Apply(this.U, path.U, options.SmoothSignSharpness);
      Apply(this.V, path.V, options.SmoothSignSharpness);

      static void Apply(double[] gradient, double[] latent, double sharpness) {
        var rms = Rms(latent);
        var k = rms > 0 ? sharpness / rms : sharpness;
        for (var i = 0; i < gradient.Length; ++i) {
          var t = Math.Tanh(k * latent[i]);
          gradient[i] *= k * (1 - t * t) * rms;
        }
      }
    }
  }

  private interface IObjective {
    /// <summary>True when the target has no energy, so there is nothing to fit.</summary>
    bool IsTrivial { get; }

    /// <summary>Loss of the current paths; fills the gradients (with respect to the signs and scales) when asked.</summary>
    double Evaluate(List<PathState> paths, PathGradient[] gradients, bool withGradient);
  }

  /// <summary>Relative weight error <c>‖Ŵ − W‖²_F / ‖W‖²_F</c>.</summary>
  private sealed class WeightObjective(double[] w, int rows, int cols) : IObjective {
    private readonly double _energy = w.Sum(x => x * x);

    public bool IsTrivial => this._energy == 0;

    public double Evaluate(List<PathState> paths, PathGradient[] gradients, bool withGradient) {
      var cores = new double[paths.Count][];
      var ubs = new double[paths.Count][];
      var vbs = new double[paths.Count][];
      var approx = new double[rows * cols];
      for (var p = 0; p < paths.Count; ++p) {
        var path = paths[p];
        cores[p] = path.Core(rows, cols, out ubs[p], out vbs[p]);
        for (var i = 0; i < rows; ++i)
          for (var j = 0; j < cols; ++j)
            approx[i * cols + j] += path.H[i] * cores[p][i * cols + j] * path.G[j];
      }

      var loss = 0.0;
      var scale = 2 / this._energy;
      for (var i = 0; i < approx.Length; ++i) {
        var d = approx[i] - w[i];
        loss += d * d;
        approx[i] = d * scale; // now ∂L/∂Ŵ
      }

      if (!withGradient)
        return loss / this._energy;

      for (var p = 0; p < paths.Count; ++p)
        Backward(paths[p], gradients[p], approx, cores[p], ubs[p], vbs[p]);
      return loss / this._energy;
    }

    private void Backward(PathState path, PathGradient gradient, double[] dW, double[] core, double[] ub, double[] vb) {
      var r = path.Rank;
      var scaled = new double[rows * cols]; // ∂L/∂P = diag(h)·∂L/∂Ŵ·diag(g)
      Array.Clear(gradient.H);
      Array.Clear(gradient.G);
      for (var i = 0; i < rows; ++i) {
        var h = path.H[i];
        var dh = 0.0;
        for (var j = 0; j < cols; ++j) {
          var idx = i * cols + j;
          var g = path.G[j];
          dh += dW[idx] * core[idx] * g;
          gradient.G[j] += dW[idx] * h * core[idx];
          scaled[idx] = dW[idx] * h * g;
        }

        gradient.H[i] = dh;
      }

      var t = Multiply(scaled, vb, rows, cols, r);                    // ∂L/∂P·Vb
      var s = MultiplyTransposedLeft(scaled, ub, rows, cols, r);      // (∂L/∂P)ᵀ·Ub
      Array.Clear(gradient.L);
      for (var i = 0; i < rows; ++i)
        for (var k = 0; k < r; ++k) {
          gradient.U[i * r + k] = t[i * r + k] * path.L[k];
          gradient.L[k] += ub[i * r + k] * t[i * r + k];
        }

      for (var j = 0; j < cols; ++j)
        for (var k = 0; k < r; ++k)
          gradient.V[j * r + k] = s[j * r + k] * path.L[k];
    }
  }

  /// <summary>
  /// Relative output error <c>‖X·Ŵᵀ − X·Wᵀ‖²_F / ‖X·Wᵀ‖²_F</c>, evaluated in the factorised form
  /// <c>Y = ((((X ⊙ g)·Vb) ⊙ l)·Ubᵀ) ⊙ h</c> of LittleBit's proposition 1, so it costs
  /// <c>O(N·(d_in + d_out)·r)</c> per path.
  /// </summary>
  private sealed class OutputObjective : IObjective {
    private readonly double[] _x;
    private readonly double[] _y;
    private readonly int _n;
    private readonly int _rows;
    private readonly int _cols;
    private readonly double _energy;

    public OutputObjective(double[] w, int rows, int cols, double[] x, int n) {
      this._x = x;
      this._n = n;
      this._rows = rows;
      this._cols = cols;
      this._y = MultiplyTransposedRight(x, w, n, cols, rows);
      this._energy = this._y.Sum(v => v * v);
    }

    public bool IsTrivial => this._energy == 0;

    public double Evaluate(List<PathState> paths, PathGradient[] gradients, bool withGradient) {
      int n = this._n, rows = this._rows, cols = this._cols;
      var forward = new (double[] A, double[] B, double[] C, double[] D, double[] Ub, double[] Vb)[paths.Count];
      var yHat = new double[n * rows];
      for (var p = 0; p < paths.Count; ++p) {
        var path = paths[p];
        var r = path.Rank;
        var ub = PathState.Signs(path.U);
        var vb = PathState.Signs(path.V);
        var a = new double[n * cols];
        for (var s = 0; s < n; ++s)
          for (var j = 0; j < cols; ++j)
            a[s * cols + j] = this._x[s * cols + j] * path.G[j];
        var b = Multiply(a, vb, n, cols, r);
        var c = new double[b.Length];
        for (var s = 0; s < n; ++s)
          for (var k = 0; k < r; ++k)
            c[s * r + k] = b[s * r + k] * path.L[k];
        var d = MultiplyTransposedRight(c, ub, n, r, rows);
        for (var s = 0; s < n; ++s)
          for (var i = 0; i < rows; ++i)
            yHat[s * rows + i] += d[s * rows + i] * path.H[i];
        forward[p] = (a, b, c, d, ub, vb);
      }

      var loss = 0.0;
      var scale = 2 / this._energy;
      for (var i = 0; i < yHat.Length; ++i) {
        var diff = yHat[i] - this._y[i];
        loss += diff * diff;
        yHat[i] = diff * scale; // now ∂L/∂Ŷ
      }

      if (!withGradient)
        return loss / this._energy;

      for (var p = 0; p < paths.Count; ++p) {
        var path = paths[p];
        var gradient = gradients[p];
        var r = path.Rank;
        var (a, b, c, d, ub, vb) = forward[p];
        var dD = new double[n * rows];
        Array.Clear(gradient.H);
        for (var s = 0; s < n; ++s)
          for (var i = 0; i < rows; ++i) {
            var idx = s * rows + i;
            gradient.H[i] += yHat[idx] * d[idx];
            dD[idx] = yHat[idx] * path.H[i];
          }

        var dUb = MultiplyTransposedLeft(dD, c, n, rows, r);
        Array.Copy(dUb, gradient.U, dUb.Length);
        var dC = Multiply(dD, ub, n, rows, r);
        Array.Clear(gradient.L);
        for (var s = 0; s < n; ++s)
          for (var k = 0; k < r; ++k) {
            gradient.L[k] += dC[s * r + k] * b[s * r + k];
            dC[s * r + k] *= path.L[k]; // now ∂L/∂B
          }

        var dVb = MultiplyTransposedLeft(a, dC, n, cols, r);
        Array.Copy(dVb, gradient.V, dVb.Length);
        var dA = MultiplyTransposedRight(dC, vb, n, r, cols);
        Array.Clear(gradient.G);
        for (var s = 0; s < n; ++s)
          for (var j = 0; j < cols; ++j)
            gradient.G[j] += dA[s * cols + j] * this._x[s * cols + j];
      }

      return loss / this._energy;
    }
  }
}
