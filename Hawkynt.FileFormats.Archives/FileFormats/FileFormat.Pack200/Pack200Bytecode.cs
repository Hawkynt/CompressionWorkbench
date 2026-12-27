namespace FileFormat.Pack200;

/// <summary>The bytecode bands of a segment and their way back into method bodies (JSR-200 section 5.10).</summary>
internal sealed class Pack200Bytecode {
  private const int Aload0 = 42;
  private const int Iinc = 132;
  private const int TableSwitch = 170;
  private const int LookupSwitch = 171;
  private const int GetStatic = 178;
  private const int PutField = 181;
  private const int InvokeSpecial = 183;
  private const int InvokeStatic = 184;
  private const int InvokeInterface = 185;
  private const int InvokeDynamic = 186;
  private const int New = 187;
  private const int Wide = 196;
  private const int MultiANewArray = 197;
  private const int FirstMemberForm = 202;
  private const int FirstConstructorForm = 230;
  private const int ReferenceEscape = 253;
  private const int ByteEscape = 254;
  private const int EndMarker = 255;

  /// <summary>The operand bands in transmission order, from bc_case_count to bc_escbyte.</summary>
  private enum Band {
    CaseCount, CaseValue, Byte, Short, Local, Label, IntRef, FloatRef, LongRef, DoubleRef, StringRef, LoadableRef, ClassRef,
    FieldRef, MethodRef, InterfaceMethodRef, DynamicRef, ThisField, SuperField, ThisMethod, SuperMethod, ConstructorRef,
    EscapeRef, EscapeRefSize, EscapeSize, EscapeByte, None,
  }

  private static Pack200Coding CodingOf(Band band) => band switch {
    Band.Byte or Band.EscapeByte => Pack200Coding.Byte1,
    Band.Label => Pack200Coding.Branch5,
    Band.CaseCount or Band.Local or Band.ClassRef or Band.MethodRef or >= Band.ThisField => Pack200Coding.Unsigned5,
    _ => Pack200Coding.Delta5,
  };

  private readonly ReadOnlyMemory<byte> _codes;
  private readonly int[][] _bands = new int[(int)Band.None][];
  private readonly int[] _next = new int[(int)Band.None];
  private readonly Pack200ConstantPool _pool;
  private int _position;

  public Pack200Bytecode(Pack200BandReader reader, Pack200ConstantPool pool, int methods) {
    this._pool = pool;
    this._codes = FindCodes(reader, methods);

    var counts = new long[(int)Band.None];
    var tables = new List<bool>();
    var isWide = false;
    foreach (var code in this._codes.Span) {
      switch (code) {
        case Wide:
          isWide = true;
          continue;
        case TableSwitch or LookupSwitch:
          tables.Add(code == TableSwitch);
          ++counts[(int)Band.CaseCount];
          break;
        case Iinc:
          ++counts[(int)Band.Local];
          ++counts[(int)(isWide ? Band.Short : Band.Byte)];
          break;
        case MultiANewArray:
          ++counts[(int)Band.ClassRef];
          ++counts[(int)Band.Byte];
          break;
        case ReferenceEscape:
          ++counts[(int)Band.EscapeRef];
          ++counts[(int)Band.EscapeRefSize];
          break;
        case ByteEscape:
          ++counts[(int)Band.EscapeSize];
          break;
        default:
          if (OperandOf(code) is var operand and not Band.None)
            ++counts[(int)operand];
          break;
      }

      isWide = false;
    }

    for (var band = Band.CaseCount; band < Band.None; ++band) {
      this._bands[(int)band] = reader.ReadInts(CodingOf(band), counts[(int)band]);
      switch (band) {
        case Band.CaseCount:
          var cases = this._bands[(int)band];
          counts[(int)Band.Label] += tables.Count + Pack200Layout.Sum(cases);
          for (var i = 0; i < cases.Length; ++i)
            counts[(int)Band.CaseValue] += tables[i] ? 1 : cases[i];
          break;
        case Band.EscapeSize:
          counts[(int)Band.EscapeByte] = Pack200Layout.Sum(this._bands[(int)band]);
          break;
      }
    }
  }

  /// <summary>The bytes up to the end marker of the last method; operands are never among them.</summary>
  private static ReadOnlyMemory<byte> FindCodes(Pack200BandReader reader, int methods) {
    var start = reader.Position;
    var rest = reader.ReadBytes(reader.Length - start);
    var length = 0;
    for (var i = 0; i < methods; ++i) {
      var end = rest.Span[length..].IndexOf((byte)EndMarker);
      if (end < 0)
        throw new InvalidDataException("Pack200: a method body has no end.");
      length += end + 1;
    }

    reader.Seek(start + length);
    return rest[..length];
  }

  private static Band OperandOf(int code) => code switch {
    16 or 188 => Band.Byte,
    17 => Band.Short,
    18 or 19 => Band.StringRef,
    20 => Band.LongRef,
    (>= 21 and <= 25) or (>= 54 and <= 58) or 169 => Band.Local,
    (>= 153 and <= 168) or (>= 198 and <= 201) => Band.Label,
    >= GetStatic and <= PutField => Band.FieldRef,
    > PutField and <= InvokeStatic => Band.MethodRef,
    InvokeInterface or 242 or 243 => Band.InterfaceMethodRef,
    InvokeDynamic => Band.DynamicRef,
    New or 189 or 192 or 193 or 233 or 236 => Band.ClassRef,
    >= FirstMemberForm and < FirstConstructorForm => ((code - FirstMemberForm) / 14, (code - FirstMemberForm) % 7 < 4) switch {
      (0, true) => Band.ThisField,
      (0, false) => Band.ThisMethod,
      (_, true) => Band.SuperField,
      _ => Band.SuperMethod,
    },
    >= FirstConstructorForm and <= 232 => Band.ConstructorRef,
    234 or 237 => Band.IntRef,
    235 or 238 => Band.FloatRef,
    239 => Band.DoubleRef,
    240 or 241 => Band.LoadableRef,
    > 243 and < EndMarker => throw new InvalidDataException($"Pack200: unknown instruction {code}."),
    _ => Band.None,
  };

  private int Next(Band band) => this._next[(int)band] < this._bands[(int)band].Length
    ? this._bands[(int)band][this._next[(int)band]++]
    : throw new InvalidDataException("Pack200: a bytecode band is too short.");

  private Pack200Constant Constant(Band band, Pack200Pool pool) => this._pool.Get(pool, this.Next(band));

  /// <summary>Writes the instructions of the next method body and returns where each of them starts.</summary>
  public Pack200InstructionMap Write(Pack200ClassBuffer buffer, Pack200Constant thisClass, Pack200Constant? superClass) {
    var start = buffer.Length;
    var boundaries = new List<int>();
    var labels = new List<(int Position, int Size, int Instruction, int Distance)>();
    Pack200Constant? newClass = null;

    for (;;) {
      int code = this._codes.Span[this._position++];
      if (code == EndMarker)
        break;

      var at = buffer.Length;
      boundaries.Add(at - start);
      switch (code) {
        case Wide:
          code = this._codes.Span[this._position++];
          if (code != Iinc && OperandOf(code) != Band.Local)
            throw new InvalidDataException($"Pack200: instruction {code} has no wide form.");
          buffer.U1(Wide);
          buffer.U1(code);
          buffer.U2(this.Next(Band.Local));
          if (code == Iinc)
            buffer.U2(this.Next(Band.Short));
          break;
        case TableSwitch or LookupSwitch:
          buffer.U1(code);
          while ((buffer.Length - start & 3) != 0)
            buffer.U1(0);
          var cases = this.Next(Band.CaseCount);
          Label(4);
          if (code == TableSwitch) {
            var low = this.Next(Band.CaseValue);
            buffer.U4(low);
            buffer.U4(low + cases - 1);
            for (var i = 0; i < cases; ++i)
              Label(4);
          } else {
            buffer.U4(cases);
            for (var i = 0; i < cases; ++i) {
              buffer.U4(this.Next(Band.CaseValue));
              Label(4);
            }
          }

          break;
        case Iinc:
          buffer.U1(code);
          buffer.U1(this.Next(Band.Local));
          buffer.U1(this.Next(Band.Byte));
          break;
        case MultiANewArray:
          buffer.U1(code);
          buffer.Reference(ClassOperand());
          buffer.U1(this.Next(Band.Byte));
          break;
        case InvokeInterface:
          var method = this.Constant(Band.InterfaceMethodRef, Pack200Pool.InterfaceMethod);
          buffer.U1(code);
          buffer.Reference(method);
          buffer.U1(1 + ArgumentSlots(method.References[1].References[1].Text));
          buffer.U1(0);
          break;
        case InvokeDynamic:
          buffer.U1(code);
          buffer.Reference(this.Constant(Band.DynamicRef, Pack200Pool.InvokeDynamic));
          buffer.U2(0);
          break;
        case ReferenceEscape:
          var size = this.Next(Band.EscapeRefSize);
          buffer.Reference(this._pool.Resolve(Pack200Pool.All, this.Next(Band.EscapeRef), null), size);
          break;
        case ByteEscape:
          for (var count = this.Next(Band.EscapeSize); count > 0; --count)
            buffer.U1(this.Next(Band.EscapeByte));
          break;
        case >= FirstMemberForm and < FirstConstructorForm:
          var form = code - FirstMemberForm;
          var owner = form < 14 ? thisClass : superClass ?? throw new InvalidDataException("Pack200: a member of a missing superclass.");
          if (form % 14 >= 7) {
            buffer.U1(Aload0);
            boundaries.Add(buffer.Length - start);
          }

          var original = GetStatic + form % 7;
          buffer.U1(original);
          buffer.Reference(this._pool.MemberOf(
            original <= PutField ? Pack200ConstantKind.Field : Pack200ConstantKind.Method, owner, this.Next(OperandOf(code))));
          break;
        case >= FirstConstructorForm and <= 232:
          var created = (code - FirstConstructorForm) switch { 0 => thisClass, 1 => superClass, _ => newClass };
          buffer.U1(InvokeSpecial);
          buffer.Reference(this._pool.ConstructorOf(
            created ?? throw new InvalidDataException("Pack200: a constructor of an unknown class."), this.Next(Band.ConstructorRef)));
          break;
        case 18 or (>= 233 and <= 235) or 240:
          buffer.U1(18);
          buffer.Reference(LoadOperand(), 1);
          break;
        case 19 or (>= 236 and <= 238) or 241:
          buffer.U1(19);
          buffer.Reference(LoadOperand());
          break;
        case 20 or 239:
          buffer.U1(20);
          buffer.Reference(LoadOperand());
          break;
        case 242 or 243:
          buffer.U1(code == 242 ? InvokeSpecial : InvokeStatic);
          buffer.Reference(this.Constant(Band.InterfaceMethodRef, Pack200Pool.InterfaceMethod));
          break;
        default:
          buffer.U1(code);
          switch (OperandOf(code)) {
            case Band.None: break;
            case Band.Byte: buffer.U1(this.Next(Band.Byte)); break;
            case Band.Short: buffer.U2(this.Next(Band.Short)); break;
            case Band.Local: buffer.U1(this.Next(Band.Local)); break;
            case Band.Label: Label(code >= 200 ? 4 : 2); break;
            case Band.FieldRef: buffer.Reference(this.Constant(Band.FieldRef, Pack200Pool.Field)); break;
            case Band.MethodRef: buffer.Reference(this.Constant(Band.MethodRef, Pack200Pool.Method)); break;
            default:
              var type = ClassOperand();
              if (code == New)
                newClass = type;
              buffer.Reference(type);
              break;
          }

          break;
      }

      void Label(int size) {
        labels.Add((buffer.Length, size, boundaries.Count - 1, this.Next(Band.Label)));
        buffer.Integer(0, size);
      }

      Pack200Constant ClassOperand() {
        var index = this.Next(Band.ClassRef);
        return index == 0 ? thisClass : this._pool.Get(Pack200Pool.Class, index - 1);
      }

      Pack200Constant LoadOperand() => OperandOf(code) switch {
        Band.StringRef => this.Constant(Band.StringRef, Pack200Pool.String),
        Band.IntRef => this.Constant(Band.IntRef, Pack200Pool.Integer),
        Band.FloatRef => this.Constant(Band.FloatRef, Pack200Pool.Float),
        Band.LongRef => this.Constant(Band.LongRef, Pack200Pool.Long),
        Band.DoubleRef => this.Constant(Band.DoubleRef, Pack200Pool.Double),
        Band.LoadableRef => this.Constant(Band.LoadableRef, Pack200Pool.LoadableValue),
        _ => ClassOperand(),
      };
    }

    boundaries.Add(buffer.Length - start);
    var result = new Pack200InstructionMap([.. boundaries]);
    foreach (var (position, size, instruction, distance) in labels) {
      var offset = result.IndexOf(instruction + distance) - boundaries[instruction];
      if (size == 2)
        buffer.PatchU2(position, offset);
      else
        buffer.PatchU4(position, offset);
    }

    return result;
  }

  /// <summary>The number of local variable slots the arguments of a method take.</summary>
  public static int ArgumentSlots(string signature) {
    var slots = 0;
    var i = 1;
    while (i < signature.Length && signature[i] != ')') {
      var isWide = signature[i] is 'J' or 'D';
      while (i < signature.Length && signature[i] == '[')
        ++i;
      if (i < signature.Length && signature[i] == 'L')
        i = signature.IndexOf(';', i) is var end and >= 0 ? end : throw new InvalidDataException("Pack200: malformed method signature.");
      ++i;
      slots += isWide ? 2 : 1;
    }

    return slots;
  }
}
