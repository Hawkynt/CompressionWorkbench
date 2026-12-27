namespace FileFormat.Pack200;

/// <summary>
/// A Pack200 (JSR-200) band coding, described by its (B, H, S, D) parameters.
/// </summary>
/// <remarks>
/// <para>
/// Pack200 encodes each band of integers with a variable-length "BHSD" coding as
/// defined in the JSR-200 specification, section 5.4:
/// </para>
/// <list type="bullet">
///   <item><description><b>B</b> — maximum number of bytes per value (1..5).</description></item>
///   <item><description><b>H</b> — the "high" radix (1..256); <c>L = 256 - H</c> byte values act as terminators.</description></item>
///   <item><description><b>S</b> — signedness (0 = unsigned, 1 or 2 = number of low sign bits).</description></item>
///   <item><description><b>D</b> — delta flag (0 = literal values, 1 = running sum of the coded deltas).</description></item>
/// </list>
/// </remarks>
/// <param name="B">Maximum bytes per value.</param>
/// <param name="H">High radix.</param>
/// <param name="S">Signedness (0, 1 or 2).</param>
/// <param name="D">Delta flag (0 or 1).</param>
public readonly record struct Pack200Coding(int B, int H, int S, int D) {

  /// <summary>Number of low byte values (0..L-1) that terminate a coded value.</summary>
  public int L => 256 - this.H;

  // ── Canonical codings used by the archive header and default band layout ──

  /// <summary>UNSIGNED5 (B=5, H=64, S=0, D=0): the default coding for most count/index bands.</summary>
  public static readonly Pack200Coding Unsigned5 = new(5, 64, 0, 0);

  /// <summary>SIGNED5 (B=5, H=64, S=1, D=0): signed literal values.</summary>
  public static readonly Pack200Coding Signed5 = new(5, 64, 1, 0);

  /// <summary>DELTA5 (B=5, H=64, S=1, D=1): signed running-delta references (e.g. cp_Utf8_prefix, class_this).</summary>
  public static readonly Pack200Coding Delta5 = new(5, 64, 1, 1);

  /// <summary>UDELTA5 (B=5, H=64, S=0, D=1): unsigned running-delta references (e.g. cp_Class, cp_String).</summary>
  public static readonly Pack200Coding Udelta5 = new(5, 64, 0, 1);

  /// <summary>BYTE1 (B=1, H=256, S=0, D=0): a single raw byte.</summary>
  public static readonly Pack200Coding Byte1 = new(1, 256, 0, 0);

  /// <summary>CHAR3 (B=3, H=128, S=0, D=0): the default coding for cp_Utf8 characters.</summary>
  public static readonly Pack200Coding Char3 = new(3, 128, 0, 0);

  /// <summary>BCI5 (B=5, H=4, S=0, D=0): renumbered bytecode indexes.</summary>
  public static readonly Pack200Coding Bci5 = new(5, 4, 0, 0);

  /// <summary>BRANCH5 (B=5, H=4, S=2, D=0): differences of renumbered bytecode indexes.</summary>
  public static readonly Pack200Coding Branch5 = new(5, 4, 2, 0);

  /// <summary>MDELTA5 (B=5, H=64, S=2, D=1): mostly ascending references (method_descr).</summary>
  public static readonly Pack200Coding Mdelta5 = new(5, 64, 2, 1);

  /// <summary>The 115 canonical codings of section 6.7.4; index 0 of this list is canonical coding 1.</summary>
  internal static IReadOnlyList<Pack200Coding> Canonical { get; } = BuildCanonical();

  /// <summary>Card(B,H) of section 6.1.2: how many whole numbers the coding can express.</summary>
  internal long Cardinality {
    get {
      long card = 0, power = 1;
      for (var i = 0; i < this.B; ++i, power *= this.H)
        card += this.L * power;
      return card + power;
    }
  }

  private static Pack200Coding[] BuildCanonical() {
    var result = new List<Pack200Coding>(115);
    for (var b = 1; b <= 4; ++b)
      result.AddRange([new(b, 256, 0, 0), new(b, 256, 1, 0), new(b, 256, 0, 1), new(b, 256, 1, 1)]);

    for (var d = 0; d <= 1; ++d)
      foreach (var h in (int[])[4, 16, 32, 64, 128])
        for (var s = 0; s <= 2; ++s)
          result.Add(new(5, h, s, d));

    for (var b = 2; b <= 4; ++b) {
      foreach (var h in (int[])[192, 224, 240, 248, 252])
        result.Add(new(b, h, 0, 0));
      foreach (var h in (int[])[8, 16, 32, 64, 128, 192, 224, 240, 248])
        result.AddRange([new(b, h, 0, 1), new(b, h, 1, 1)]);
    }

    return [.. result];
  }
}
