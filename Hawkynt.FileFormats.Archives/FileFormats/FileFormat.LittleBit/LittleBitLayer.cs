namespace FileFormat.LittleBit;

/// <summary>Which LittleBit initialisation produced a layer. Both decode the same way.</summary>
public enum LittleBitVariant : byte {
  /// <summary>
  /// LittleBit (Lee, Kim, You and Kim, NeurIPS 2025, arXiv:2506.13771): Dual-SVID
  /// initialisation straight from the truncated SVD factors.
  /// </summary>
  LittleBit = 1,

  /// <summary>
  /// LittleBit-2 (Lee and Kim, ICML 2026, arXiv:2603.00042): the SVD factors are first rotated
  /// by a shared orthogonal matrix found with joint iterative quantisation (Joint-ITQ), which
  /// aligns them with the binary hypercube before Dual-SVID extracts the scales.
  /// </summary>
  LittleBit2 = 2,
}

/// <summary>
/// One factorised path <c>diag(h) · Ub · diag(l) · Vbᵀ · diag(g)</c> of a LittleBit layer:
/// binary factors <c>Ub ∈ {±1}^(rows×rank)</c> and <c>Vb ∈ {±1}^(cols×rank)</c>, packed one bit
/// per sign, and FP16 row (<c>h</c>), column (<c>g</c>) and latent (<c>l</c>) scales.
/// </summary>
public sealed class LittleBitPath {
  /// <summary>Creates a path and checks that every array has the size its dimensions require.</summary>
  /// <param name="rows">Output dimension <c>d_out</c>.</param>
  /// <param name="cols">Input dimension <c>d_in</c>.</param>
  /// <param name="rank">Latent rank <c>r</c>.</param>
  /// <param name="rowScale">Row scale <c>h</c>, <paramref name="rows"/> values.</param>
  /// <param name="columnScale">Column scale <c>g</c>, <paramref name="cols"/> values.</param>
  /// <param name="latentScale">Latent scale <c>l</c>, <paramref name="rank"/> values.</param>
  /// <param name="rowSigns"><c>Ub</c> packed row-major by <see cref="LittleBitSignPacking.Pack"/>.</param>
  /// <param name="columnSigns"><c>Vb</c> packed row-major by <see cref="LittleBitSignPacking.Pack"/>.</param>
  public LittleBitPath(int rows, int cols, int rank, Half[] rowScale, Half[] columnScale, Half[] latentScale, byte[] rowSigns, byte[] columnSigns) {
    ArgumentOutOfRangeException.ThrowIfNegativeOrZero(rows);
    ArgumentOutOfRangeException.ThrowIfNegativeOrZero(cols);
    ArgumentOutOfRangeException.ThrowIfNegativeOrZero(rank);
    if (rowScale.Length != rows || columnScale.Length != cols || latentScale.Length != rank)
      throw new ArgumentException("A LittleBit scale vector does not match the layer dimensions.");
    if (rowSigns.Length != LittleBitSignPacking.PackedLength((long)rows * rank)
        || columnSigns.Length != LittleBitSignPacking.PackedLength((long)cols * rank))
      throw new ArgumentException("A LittleBit sign matrix does not match the layer dimensions.");

    this.Rows = rows;
    this.Cols = cols;
    this.Rank = rank;
    this.RowScale = rowScale;
    this.ColumnScale = columnScale;
    this.LatentScale = latentScale;
    this.RowSigns = rowSigns;
    this.ColumnSigns = columnSigns;
  }

  /// <summary>Gets the output dimension <c>d_out</c>.</summary>
  public int Rows { get; }
  /// <summary>Gets the input dimension <c>d_in</c>.</summary>
  public int Cols { get; }
  /// <summary>Gets the latent rank <c>r</c>.</summary>
  public int Rank { get; }
  /// <summary>Gets the row scale <c>h</c>.</summary>
  public Half[] RowScale { get; }
  /// <summary>Gets the column scale <c>g</c>.</summary>
  public Half[] ColumnScale { get; }
  /// <summary>Gets the latent scale <c>l</c>.</summary>
  public Half[] LatentScale { get; }
  /// <summary>Gets the packed signs of <c>Ub</c> (<c>rows × rank</c>, row-major).</summary>
  public byte[] RowSigns { get; }
  /// <summary>Gets the packed signs of <c>Vb</c> (<c>cols × rank</c>, row-major).</summary>
  public byte[] ColumnSigns { get; }

  /// <summary>Adds this path's effective weight to <paramref name="target"/> (<c>rows × cols</c>, row-major).</summary>
  internal void AccumulateInto(double[] target) {
    var r = this.Rank;
    var ub = LittleBitSignPacking.Unpack(this.RowSigns, (long)this.Rows * r);
    var vb = LittleBitSignPacking.Unpack(this.ColumnSigns, (long)this.Cols * r);
    var left = new double[this.Rows * r];
    for (var i = 0; i < this.Rows; ++i)
      for (var k = 0; k < r; ++k)
        left[i * r + k] = ub[i * r + k] * (double)this.LatentScale[k];
    var right = new double[this.Cols * r];
    for (var j = 0; j < this.Cols; ++j)
      for (var k = 0; k < r; ++k)
        right[j * r + k] = vb[j * r + k];

    var product = LittleBitLinearAlgebra.MultiplyTransposedRight(left, right, this.Rows, r, this.Cols);
    for (var i = 0; i < this.Rows; ++i) {
      var h = (double)this.RowScale[i];
      for (var j = 0; j < this.Cols; ++j)
        target[i * this.Cols + j] += h * product[i * this.Cols + j] * (double)this.ColumnScale[j];
    }
  }
}

/// <summary>
/// A weight matrix compressed by LittleBit: one primary path and, with residual compensation, a
/// second path of the same rank. The effective weight is the sum of the paths. The
/// representation is lossy: <see cref="Reconstruct"/> yields an approximation of the original.
/// </summary>
public sealed class LittleBitLayer {
  /// <summary>Creates a layer from its paths, which must all share the layer's dimensions and one rank.</summary>
  public LittleBitLayer(int rows, int cols, LittleBitVariant variant, IReadOnlyList<LittleBitPath> paths) {
    ArgumentNullException.ThrowIfNull(paths);
    if (paths.Count is < 1 or > 2)
      throw new ArgumentException("A LittleBit layer has one path, or two with residual compensation.", nameof(paths));
    foreach (var path in paths)
      if (path.Rows != rows || path.Cols != cols || path.Rank != paths[0].Rank)
        throw new ArgumentException("Every LittleBit path must share the layer's dimensions and rank.", nameof(paths));

    this.Rows = rows;
    this.Cols = cols;
    this.Variant = variant;
    this.Paths = paths;
  }

  /// <summary>Gets the output dimension <c>d_out</c>.</summary>
  public int Rows { get; }
  /// <summary>Gets the input dimension <c>d_in</c>.</summary>
  public int Cols { get; }
  /// <summary>Gets the latent rank of each path.</summary>
  public int Rank => this.Paths[0].Rank;
  /// <summary>Gets the initialisation that produced the layer.</summary>
  public LittleBitVariant Variant { get; }
  /// <summary>Gets the primary path and, with residual compensation, the residual path.</summary>
  public IReadOnlyList<LittleBitPath> Paths { get; }
  /// <summary>Gets whether the layer carries a residual-compensation path.</summary>
  public bool HasResidual => this.Paths.Count == 2;

  /// <summary>Gets the effective bits per weight by the papers' accounting (see <see cref="EffectiveBitsPerWeight"/>).</summary>
  public double BitsPerWeight => EffectiveBitsPerWeight(this.Rows, this.Cols, this.Rank, this.Paths.Count);

  /// <summary>Reconstructs the approximated weight matrix (<c>rows × cols</c>, row-major).</summary>
  public float[] Reconstruct() {
    var sum = new double[this.Rows * this.Cols];
    foreach (var path in this.Paths)
      path.AccumulateInto(sum);
    var result = new float[sum.Length];
    for (var i = 0; i < sum.Length; ++i)
      result[i] = (float)sum[i];
    return result;
  }

  /// <summary>
  /// Effective bits per weight as both papers count it (LittleBit appendix D, LittleBit-2
  /// appendix H.3): per path one bit for every sign of <c>Ub</c> and <c>Vb</c> and 16 bits for
  /// every FP16 scale, <c>paths · (r·(d_out + d_in) + 16·(d_out + d_in) + 16·r)</c>, divided by
  /// <c>d_out · d_in</c>.
  /// </summary>
  public static double EffectiveBitsPerWeight(int rows, int cols, int rank, int paths) {
    ArgumentOutOfRangeException.ThrowIfNegativeOrZero(rows);
    ArgumentOutOfRangeException.ThrowIfNegativeOrZero(cols);
    double sum = rows + cols;
    return paths * (rank * sum + 16 * sum + 16.0 * rank) / ((double)rows * cols);
  }

  /// <summary>
  /// The largest rank whose <see cref="EffectiveBitsPerWeight"/> does not exceed
  /// <paramref name="bitsPerWeight"/> (the inversion in LittleBit-2 eq. 26), at least 1 and at
  /// most <c>min(rows, cols)</c>. A budget too small for rank 1 still yields rank 1.
  /// </summary>
  public static int RankForBitsPerWeight(int rows, int cols, double bitsPerWeight, int paths) {
    ArgumentOutOfRangeException.ThrowIfNegativeOrZero(rows);
    ArgumentOutOfRangeException.ThrowIfNegativeOrZero(cols);
    ArgumentOutOfRangeException.ThrowIfNegativeOrZero(paths);
    if (!(bitsPerWeight > 0) || double.IsInfinity(bitsPerWeight))
      throw new ArgumentOutOfRangeException(nameof(bitsPerWeight), "Bits per weight must be a positive finite number.");

    double sum = rows + cols;
    var rank = Math.Floor((bitsPerWeight * rows * cols / paths - 16 * sum) / (sum + 16));
    return (int)Math.Clamp(rank, 1, Math.Min(rows, cols));
  }
}

/// <summary>
/// Packs sign matrices one bit per element, row-major, most significant bit first; a set bit is
/// <c>+1</c>, a clear bit <c>−1</c>. The last byte is padded with clear bits.
/// </summary>
public static class LittleBitSignPacking {
  /// <summary>Bytes needed for <paramref name="count"/> signs.</summary>
  public static int PackedLength(long count) => checked((int)((count + 7) / 8));

  /// <summary>Packs signs; any value <c>≥ 0</c> counts as <c>+1</c> (so <c>sign(0) = +1</c>).</summary>
  public static byte[] Pack(ReadOnlySpan<sbyte> signs) {
    var packed = new byte[PackedLength(signs.Length)];
    for (var i = 0; i < signs.Length; ++i)
      if (signs[i] >= 0)
        packed[i >> 3] |= (byte)(0x80 >> (i & 7));
    return packed;
  }

  /// <summary>Unpacks <paramref name="count"/> signs as <c>+1</c> / <c>−1</c>.</summary>
  public static sbyte[] Unpack(ReadOnlySpan<byte> packed, long count) {
    if (packed.Length < PackedLength(count))
      throw new ArgumentException("Packed sign data is shorter than the sign count requires.", nameof(packed));

    var signs = new sbyte[count];
    for (var i = 0; i < signs.Length; ++i)
      signs[i] = (packed[i >> 3] & (0x80 >> (i & 7))) != 0 ? (sbyte)1 : (sbyte)-1;
    return signs;
  }
}
