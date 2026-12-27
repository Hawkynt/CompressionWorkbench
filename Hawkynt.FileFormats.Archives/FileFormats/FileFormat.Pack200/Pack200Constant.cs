namespace FileFormat.Pack200;

/// <summary>The sixteen constant pools in their definition order (JSR-200 section 5.3).</summary>
internal enum Pack200ConstantKind {
  Utf8,
  Integer,
  Float,
  Long,
  Double,
  String,
  Class,
  Signature,
  Descriptor,
  Field,
  Method,
  InterfaceMethod,
  MethodHandle,
  MethodType,
  BootstrapMethod,
  InvokeDynamic,
}

/// <summary>One entry of a segment's constant pools, or one the decoder had to add for a class file.</summary>
internal sealed class Pack200Constant(Pack200ConstantKind kind, int order) {
  /// <summary>The order of constants the archive did not transmit.</summary>
  public const int NotTransmitted = int.MaxValue;

  public Pack200ConstantKind Kind => kind;

  /// <summary>The position in cp_All, which also orders the constants of a class file.</summary>
  public int Order => order;

  /// <summary>The characters of a string or signature; the name of a class.</summary>
  public string Text { get; init; } = string.Empty;

  /// <summary>The bits of a number, or the reference kind of a method handle.</summary>
  public long Bits { get; init; }

  /// <summary>The constants this one refers to, in the order the class file stores them.</summary>
  public Pack200Constant[] References { get; init; } = [];

  // ── State of the class file being written ─────────────────────────────────

  /// <summary>Which class file last asked for this constant.</summary>
  public int RequestedBy { get; set; }

  /// <summary>Which class file last referred to this constant with a single byte.</summary>
  public int ShortRequestedBy { get; set; }

  /// <summary>The index in the class file being written.</summary>
  public int Index { get; set; }

  /// <summary>Writes the entry as it stands in a class file's constant pool.</summary>
  public void WriteTo(Pack200ClassBuffer buffer) {
    switch (kind) {
      case Pack200ConstantKind.Utf8 or Pack200ConstantKind.Signature:
        buffer.U1(1);
        var lengthAt = buffer.Length;
        buffer.U2(0);
        WriteModifiedUtf8(buffer, this.Text);
        var length = buffer.Length - lengthAt - 2;
        if (length > ushort.MaxValue)
          throw new InvalidDataException("Pack200: a string is too long for a class file.");
        buffer.PatchU2(lengthAt, length);
        return;
      case Pack200ConstantKind.Integer or Pack200ConstantKind.Float:
        buffer.U1(kind == Pack200ConstantKind.Integer ? 3 : 4);
        buffer.U4((int)this.Bits);
        return;
      case Pack200ConstantKind.Long or Pack200ConstantKind.Double:
        buffer.U1(kind == Pack200ConstantKind.Long ? 5 : 6);
        buffer.U4((int)(this.Bits >> 32));
        buffer.U4((int)this.Bits);
        return;
      case Pack200ConstantKind.MethodHandle:
        buffer.U1(15);
        buffer.U1((int)this.Bits);
        break;
      default:
        buffer.U1(kind switch {
          Pack200ConstantKind.Class => 7,
          Pack200ConstantKind.String => 8,
          Pack200ConstantKind.Field => 9,
          Pack200ConstantKind.Method => 10,
          Pack200ConstantKind.InterfaceMethod => 11,
          Pack200ConstantKind.Descriptor => 12,
          Pack200ConstantKind.MethodType => 16,
          Pack200ConstantKind.InvokeDynamic => 18,
          _ => throw new InvalidDataException($"Pack200: {kind} is not a class file constant."),
        });
        break;
    }

    foreach (var reference in this.References)
      buffer.U2(reference.Index);
  }

  /// <summary>The class file's own variant: a zero in two bytes, surrogates encoded one by one.</summary>
  private static void WriteModifiedUtf8(Pack200ClassBuffer buffer, string text) {
    foreach (var c in text)
      switch (c) {
        case > '\0' and < '\u0080':
          buffer.U1(c);
          break;
        case < '\u0800':
          buffer.U1(0xC0 | (c >> 6));
          buffer.U1(0x80 | (c & 0x3F));
          break;
        default:
          buffer.U1(0xE0 | (c >> 12));
          buffer.U1(0x80 | ((c >> 6) & 0x3F));
          buffer.U1(0x80 | (c & 0x3F));
          break;
      }
  }
}
