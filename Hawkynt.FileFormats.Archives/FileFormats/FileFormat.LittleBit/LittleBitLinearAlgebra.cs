namespace FileFormat.LittleBit;

/// <summary>
/// The dense linear algebra LittleBit needs: matrix products, Gram-Schmidt orthonormalisation,
/// a one-sided Jacobi SVD, a randomized truncated SVD built on it, the dominant singular pair of
/// a non-negative matrix and a deterministic Gaussian generator. Matrices are row-major
/// <see cref="double"/> arrays.
/// </summary>
/// <remarks>
/// The SVD is Hestenes' one-sided Jacobi method (pairwise column rotations until every column
/// pair is orthogonal), see Demmel and Veselić, "Jacobi's method is more accurate than QR",
/// SIAM J. Matrix Anal. Appl. 13(4), 1992. The randomized range finder with power iterations
/// follows Halko, Martinsson and Tropp, "Finding structure with randomness", SIAM Review 53(2),
/// 2011, algorithms 4.4 and 5.1.
/// </remarks>
internal static class LittleBitLinearAlgebra {

  private const int ParallelThreshold = 1 << 16;

  /// <summary>A thin singular value decomposition <c>A = U diag(S) Vᵀ</c>, singular values descending.</summary>
  /// <param name="U">Left singular vectors, <c>rows × k</c>.</param>
  /// <param name="S">Singular values, <c>k</c>.</param>
  /// <param name="V">Right singular vectors, <c>cols × k</c>.</param>
  /// <param name="K">Number of singular triplets kept.</param>
  internal readonly record struct Svd(double[] U, double[] S, double[] V, int K);

  /// <summary><c>C = A·B</c> with <c>A</c> <c>m × k</c>, <c>B</c> <c>k × n</c>.</summary>
  internal static double[] Multiply(double[] a, double[] b, int m, int k, int n) {
    var c = new double[m * n];
    void Row(int i) {
      var ci = c.AsSpan(i * n, n);
      for (var p = 0; p < k; ++p) {
        var aip = a[i * k + p];
        if (aip == 0)
          continue;

        var bp = b.AsSpan(p * n, n);
        for (var j = 0; j < n; ++j)
          ci[j] += aip * bp[j];
      }
    }

    For(m, (long)m * k * n, Row);
    return c;
  }

  /// <summary><c>C = Aᵀ·B</c> with <c>A</c> <c>k × m</c>, <c>B</c> <c>k × n</c>; the result is <c>m × n</c>.</summary>
  internal static double[] MultiplyTransposedLeft(double[] a, double[] b, int k, int m, int n) {
    var c = new double[m * n];
    void Row(int i) {
      var ci = c.AsSpan(i * n, n);
      for (var p = 0; p < k; ++p) {
        var api = a[p * m + i];
        if (api == 0)
          continue;

        var bp = b.AsSpan(p * n, n);
        for (var j = 0; j < n; ++j)
          ci[j] += api * bp[j];
      }
    }

    For(m, (long)m * k * n, Row);
    return c;
  }

  /// <summary><c>C = A·Bᵀ</c> with <c>A</c> <c>m × k</c>, <c>B</c> <c>n × k</c>; the result is <c>m × n</c>.</summary>
  internal static double[] MultiplyTransposedRight(double[] a, double[] b, int m, int k, int n) {
    var c = new double[m * n];
    void Row(int i) {
      var ai = a.AsSpan(i * k, k);
      for (var j = 0; j < n; ++j) {
        var bj = b.AsSpan(j * k, k);
        var sum = 0.0;
        for (var p = 0; p < k; ++p)
          sum += ai[p] * bj[p];
        c[i * n + j] = sum;
      }
    }

    For(m, (long)m * k * n, Row);
    return c;
  }

  /// <summary>Transposes an <c>m × n</c> matrix.</summary>
  internal static double[] Transpose(double[] a, int m, int n) {
    var t = new double[m * n];
    for (var i = 0; i < m; ++i)
      for (var j = 0; j < n; ++j)
        t[j * m + i] = a[i * n + j];
    return t;
  }

  /// <summary>
  /// Orthonormalises the columns of an <c>m × n</c> matrix in place by modified Gram-Schmidt,
  /// applied twice for numerical orthogonality. A column that is (numerically) dependent on the
  /// ones before it becomes zero.
  /// </summary>
  internal static void OrthonormalizeColumns(double[] a, int m, int n) {
    var column = new double[m];
    var norms = new double[n];
    for (var j = 0; j < n; ++j) {
      for (var i = 0; i < m; ++i)
        column[i] = a[i * n + j];
      var original = Norm(column);
      for (var pass = 0; pass < 2; ++pass)
        for (var p = 0; p < j; ++p) {
          if (norms[p] == 0)
            continue;

          var dot = 0.0;
          for (var i = 0; i < m; ++i)
            dot += a[i * n + p] * column[i];
          for (var i = 0; i < m; ++i)
            column[i] -= dot * a[i * n + p];
        }

      var norm = Norm(column);
      var keep = norm > 1e-12 * Math.Max(original, double.Epsilon) && norm > 0;
      norms[j] = keep ? 1 : 0;
      for (var i = 0; i < m; ++i)
        a[i * n + j] = keep ? column[i] / norm : 0;
    }
  }

  /// <summary>
  /// Full thin SVD of an <c>m × n</c> matrix by one-sided Jacobi rotations. Works on whichever
  /// orientation has fewer columns, so the cost is <c>O(max(m,n)·min(m,n)²)</c> per sweep.
  /// </summary>
  internal static Svd JacobiSvd(double[] a, int m, int n) {
    if (n > m) {
      var t = JacobiSvd(Transpose(a, m, n), n, m);
      return new(t.V, t.S, t.U, t.K);
    }

    // Columns of w are rotated until mutually orthogonal: A·V = W, W = U·diag(S).
    var w = (double[])a.Clone();
    var v = new double[n * n];
    for (var i = 0; i < n; ++i)
      v[i * n + i] = 1;

    var colNorms = new double[n];
    for (var j = 0; j < n; ++j) {
      var s = 0.0;
      for (var i = 0; i < m; ++i)
        s += w[i * n + j] * w[i * n + j];
      colNorms[j] = s;
    }

    const double tolerance = 1e-15;
    for (var sweep = 0; sweep < 60; ++sweep) {
      var rotated = false;
      for (var p = 0; p < n - 1; ++p)
        for (var q = p + 1; q < n; ++q) {
          var alpha = colNorms[p];
          var beta = colNorms[q];
          if (alpha == 0 || beta == 0)
            continue;

          var gamma = 0.0;
          for (var i = 0; i < m; ++i)
            gamma += w[i * n + p] * w[i * n + q];
          if (Math.Abs(gamma) <= tolerance * Math.Sqrt(alpha * beta))
            continue;

          rotated = true;
          var zeta = (beta - alpha) / (2 * gamma);
          var tan = Math.Sign(zeta == 0 ? 1 : zeta) / (Math.Abs(zeta) + Math.Sqrt(1 + zeta * zeta));
          var cos = 1 / Math.Sqrt(1 + tan * tan);
          var sin = cos * tan;
          for (var i = 0; i < m; ++i) {
            var wp = w[i * n + p];
            var wq = w[i * n + q];
            w[i * n + p] = cos * wp - sin * wq;
            w[i * n + q] = sin * wp + cos * wq;
          }

          for (var i = 0; i < n; ++i) {
            var vp = v[i * n + p];
            var vq = v[i * n + q];
            v[i * n + p] = cos * vp - sin * vq;
            v[i * n + q] = sin * vp + cos * vq;
          }

          colNorms[p] = alpha - tan * gamma;
          colNorms[q] = beta + tan * gamma;
        }

      // The running norms drift; refresh them once per sweep.
      for (var j = 0; j < n; ++j) {
        var s = 0.0;
        for (var i = 0; i < m; ++i)
          s += w[i * n + j] * w[i * n + j];
        colNorms[j] = s;
      }

      if (!rotated)
        break;
    }

    var order = Enumerable.Range(0, n).OrderByDescending(j => colNorms[j]).ThenBy(j => j).ToArray();
    var u = new double[m * n];
    var sv = new double[n];
    var vs = new double[n * n];
    // Columns at rounding level of the largest are a null space, not directions.
    var floor = Math.Sqrt(Math.Max(colNorms[order[0]], 0)) * 1e-13;
    for (var k = 0; k < n; ++k) {
      var j = order[k];
      var sigma = Math.Sqrt(Math.Max(colNorms[j], 0));
      if (sigma <= floor)
        sigma = 0;
      sv[k] = sigma;
      for (var i = 0; i < m; ++i)
        u[i * n + k] = sigma > 0 ? w[i * n + j] / sigma : 0;
      for (var i = 0; i < n; ++i)
        vs[i * n + k] = v[i * n + j];
    }

    CompleteZeroColumns(u, m, n, sv);
    return new(u, sv, vs, n);
  }

  /// <summary>
  /// Rank-<paramref name="rank"/> truncated SVD. Small problems (or a rank close to full) use
  /// <see cref="JacobiSvd"/> directly; larger ones a seeded randomized range finder with
  /// <paramref name="powerIterations"/> subspace iterations and <paramref name="oversampling"/>
  /// extra columns, then a Jacobi SVD of the projected matrix.
  /// </summary>
  internal static Svd TruncatedSvd(double[] a, int m, int n, int rank, int oversampling, int powerIterations, LittleBitRandom random) {
    var full = Math.Min(m, n);
    rank = Math.Clamp(rank, 1, full);
    var k = Math.Min(full, rank + Math.Max(oversampling, 0));
    Svd svd;
    if (full <= 64 || k * 2 >= full)
      svd = JacobiSvd(a, m, n);
    else {
      var omega = random.NextGaussianMatrix(n * k);
      var y = Multiply(a, omega, m, n, k);
      for (var it = 0; it < powerIterations; ++it) {
        OrthonormalizeColumns(y, m, k);
        var z = MultiplyTransposedLeft(a, y, m, n, k);
        OrthonormalizeColumns(z, n, k);
        y = Multiply(a, z, m, n, k);
      }

      OrthonormalizeColumns(y, m, k);
      var b = MultiplyTransposedLeft(y, a, m, k, n); // k × n
      var small = JacobiSvd(b, k, n);                 // B = Ub·S·Vbᵀ, Ub k × k
      svd = new(Multiply(y, small.U, m, k, small.K), small.S, small.V, small.K);
    }

    return Truncate(svd, m, n, rank);
  }

  /// <summary>
  /// Dominant singular pair of a non-negative <c>m × n</c> matrix as <c>A ≈ x·yᵀ</c> with the
  /// singular value split evenly (<c>x = √σ·u</c>, <c>y = √σ·v</c>). By Perron-Frobenius both
  /// vectors of a non-negative matrix can be taken non-negative; the power iteration starts from
  /// the all-ones vector and keeps them so.
  /// </summary>
  internal static (double[] Left, double[] Right) DominantNonNegativePair(double[] a, int m, int n) {
    var v = new double[n];
    Array.Fill(v, 1 / Math.Sqrt(Math.Max(n, 1)));
    var u = new double[m];
    var sigma = 0.0;
    for (var it = 0; it < 200; ++it) {
      Array.Clear(u);
      for (var i = 0; i < m; ++i) {
        var s = 0.0;
        for (var j = 0; j < n; ++j)
          s += a[i * n + j] * v[j];
        u[i] = s;
      }

      var un = Norm(u);
      if (un == 0)
        return (new double[m], new double[n]);

      for (var i = 0; i < m; ++i)
        u[i] /= un;

      var next = new double[n];
      for (var i = 0; i < m; ++i) {
        var ui = u[i];
        for (var j = 0; j < n; ++j)
          next[j] += a[i * n + j] * ui;
      }

      var vn = Norm(next);
      for (var j = 0; j < n; ++j)
        next[j] /= vn;

      var change = 0.0;
      for (var j = 0; j < n; ++j)
        change = Math.Max(change, Math.Abs(next[j] - v[j]));
      v = next;
      sigma = vn;
      if (change < 1e-12)
        break;
    }

    var root = Math.Sqrt(sigma);
    var left = new double[m];
    var right = new double[n];
    for (var i = 0; i < m; ++i)
      left[i] = Math.Abs(u[i]) * root;
    for (var j = 0; j < n; ++j)
      right[j] = Math.Abs(v[j]) * root;
    return (left, right);
  }

  /// <summary>A random orthogonal <c>n × n</c> matrix: Gram-Schmidt of a Gaussian matrix.</summary>
  internal static double[] RandomOrthogonal(int n, LittleBitRandom random) {
    var q = random.NextGaussianMatrix(n * n);
    OrthonormalizeColumns(q, n, n);
    CompleteZeroColumns(q, n, n, null);
    return q;
  }

  /// <summary>Euclidean norm of a vector.</summary>
  internal static double Norm(ReadOnlySpan<double> x) {
    var s = 0.0;
    foreach (var value in x)
      s += value * value;
    return Math.Sqrt(s);
  }

  /// <summary>Runs <paramref name="body"/> for <c>0..count-1</c>, in parallel when the work is large.</summary>
  internal static void For(int count, long work, Action<int> body) {
    if (work < ParallelThreshold || count < 2) {
      for (var i = 0; i < count; ++i)
        body(i);
      return;
    }

    Parallel.For(0, count, body);
  }

  private static Svd Truncate(Svd svd, int m, int n, int rank) {
    var k = Math.Min(rank, svd.K);
    var u = new double[m * k];
    var v = new double[n * k];
    for (var i = 0; i < m; ++i)
      Array.Copy(svd.U, i * svd.K, u, i * k, k);
    for (var i = 0; i < n; ++i)
      Array.Copy(svd.V, i * svd.K, v, i * k, k);
    return new(u, svd.S[..k], v, k);
  }

  /// <summary>
  /// Replaces zero columns of an <c>m × n</c> matrix with unit vectors orthogonal to the others,
  /// so a rank-deficient input still yields orthonormal singular vectors.
  /// </summary>
  private static void CompleteZeroColumns(double[] q, int m, int n, double[]? singular) {
    var column = new double[m];
    for (var j = 0; j < n; ++j) {
      var isZero = true;
      for (var i = 0; i < m && isZero; ++i)
        isZero = q[i * n + j] == 0;
      if (!isZero)
        continue;

      for (var e = 0; e < m; ++e) {
        Array.Clear(column);
        column[e] = 1;
        for (var p = 0; p < n; ++p) {
          if (p == j)
            continue;

          var dot = 0.0;
          for (var i = 0; i < m; ++i)
            dot += q[i * n + p] * column[i];
          for (var i = 0; i < m; ++i)
            column[i] -= dot * q[i * n + p];
        }

        var norm = Norm(column);
        if (norm < 1e-6)
          continue;

        for (var i = 0; i < m; ++i)
          q[i * n + j] = column[i] / norm;
        if (singular != null)
          singular[j] = 0;
        break;
      }
    }
  }
}

/// <summary>
/// Deterministic random source for LittleBit: SplitMix64 for uniform bits and the Box-Muller
/// transform for Gaussian samples, so a seed reproduces the same quantisation on every runtime.
/// </summary>
internal sealed class LittleBitRandom(ulong seed) {
  private ulong _state = seed;
  private double? _spare;

  /// <summary>Next 64 uniformly distributed bits (SplitMix64, Steele, Lea and Flood 2014).</summary>
  internal ulong NextUInt64() {
    var z = this._state += 0x9E3779B97F4A7C15UL;
    z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
    z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
    return z ^ (z >> 31);
  }

  /// <summary>Uniform double in <c>(0, 1]</c>.</summary>
  internal double NextUnit() => ((this.NextUInt64() >> 11) + 1) * (1.0 / (1UL << 53));

  /// <summary>Standard normal sample.</summary>
  internal double NextGaussian() {
    if (this._spare is { } spare) {
      this._spare = null;
      return spare;
    }

    var radius = Math.Sqrt(-2 * Math.Log(this.NextUnit()));
    var angle = 2 * Math.PI * this.NextUnit();
    this._spare = radius * Math.Sin(angle);
    return radius * Math.Cos(angle);
  }

  /// <summary>An array of <paramref name="count"/> standard normal samples.</summary>
  internal double[] NextGaussianMatrix(int count) {
    var result = new double[count];
    for (var i = 0; i < count; ++i)
      result[i] = this.NextGaussian();
    return result;
  }
}
