namespace FileFormat.Pack200;

/// <summary>What an attribute belongs to; the values are those of attr_definition_headers.</summary>
internal enum Pack200Context {
  Class,
  Field,
  Method,
  Code,
}

/// <summary>An attribute name with its parsed layout and the bands the layout governs (JSR-200 section 5.5.2).</summary>
internal sealed class Pack200Layout {
  private const int MaxDepth = 64;

  private readonly string _text;
  private readonly List<Element> _body = [];
  private readonly List<Callable> _callables = [];
  private int _position;

  public Pack200Layout(string name, string text, bool isPredefined) {
    this.Name = name;
    this.IsPredefined = isPredefined;
    this._text = text;
    if (!text.StartsWith('[')) {
      this.ParseElements(this._body, null, 0);
      if (this._position != text.Length)
        throw this.Malformed();
      return;
    }

    while (this._position < text.Length) {
      this.Expect('[');
      var callable = new Callable(this._callables.Count);
      this._callables.Add(callable);
      this.ParseElements(callable.Body, callable, 0);
      this.Expect(']');
    }

    // A call names its target relative to the callable it stands in.
    foreach (var call in this._callables.SelectMany(static c => c.Calls)) {
      var target = call.Caller.Number + call.Distance;
      if (target < 0 || target >= this._callables.Count)
        throw this.Malformed();
      call.Target = this._callables[target];
      if (call.Distance <= 0)
        call.Target.IsBackward = true;
    }
  }

  public string Name { get; }

  /// <summary>Whether the format itself defines the layout, which some attributes attach extra rules to.</summary>
  public bool IsPredefined { get; }

  /// <summary>How often the segment uses the layout.</summary>
  public long Uses { get; set; }

  /// <summary>The number of call counts the archive transmits for the layout when it is used.</summary>
  public int BackwardCallables => this._callables.Count(static c => c.IsBackward);

  /// <summary>Reads the bands of the layout; <paramref name="callCounts"/> yields the counts of backward calls.</summary>
  public void ReadBands(Pack200BandReader reader, IEnumerator<int> callCounts) {
    ReadBands(reader, this._body, this.Uses);
    if (this._callables.Count == 0)
      return;

    if (this.Uses > 0)
      foreach (var callable in this._callables.Where(static c => c.IsBackward)) {
        if (!callCounts.MoveNext() || callCounts.Current < 0)
          throw new InvalidDataException("Pack200: a call count is missing.");
        callable.Entries = callCounts.Current;
      }

    // Forward calls add to the callables behind them, so each count is final when its turn comes.
    this._callables[0].Entries += this.Uses;
    foreach (var callable in this._callables)
      ReadBands(reader, callable.Body, callable.Entries);
  }

  /// <summary>Writes the next occurrence of the attribute's content.</summary>
  public void Write(Pack200AttributeWriter writer)
    => Write(writer, this._callables.Count > 0 ? this._callables[0].Body : this._body, 0);

  /// <summary>Takes the next value of a layout that is a single nullable reference.</summary>
  public Pack200Constant? NextReference(Pack200ConstantPool pool) {
    var element = (Value)this._body[0];
    return pool.Resolve(element.Pool, element.Next() - 1, null);
  }

  // ── Bands ─────────────────────────────────────────────────────────────────

  private static void ReadBands(Pack200BandReader reader, List<Element> elements, long count) {
    foreach (var element in elements)
      switch (element) {
        case Call call:
          if (call.Distance > 0)
            call.Target!.Entries += count;
          break;
        case Value value:
          value.Band = reader.ReadInts(value.Coding, count);
          switch (value) {
            case Replication replication:
              ReadBands(reader, replication.Body, Sum(value.Band));
              break;
            case Union union:
              foreach (var branch in union.Cases)
                ReadBands(reader, branch.Body, value.Band.Count(branch.Matches));
              ReadBands(reader, union.Default, value.Band.Count(tag => !union.Cases.Exists(c => c.Matches(tag))));
              break;
          }

          break;
      }
  }

  /// <summary>Adds up a band of counts.</summary>
  public static long Sum(int[] counts) {
    var sum = 0L;
    foreach (var count in counts)
      sum += count >= 0 ? count : throw new InvalidDataException("Pack200: a negative count.");
    return sum;
  }

  private static void Write(Pack200AttributeWriter writer, List<Element> elements, int depth) {
    if (depth > MaxDepth * 16)
      throw new InvalidDataException("Pack200: an attribute is nested too deeply.");

    foreach (var element in elements)
      switch (element) {
        case Call call:
          Write(writer, call.Target!.Body, depth + 1);
          break;
        case Value value: {
          var next = value.Next();
          writer.Write(value, next);
          switch (value) {
            case Replication replication:
              for (var i = 0; i < next; ++i)
                Write(writer, replication.Body, depth + 1);
              break;
            case Union union:
              Write(writer, union.Cases.Find(c => c.Matches(next))?.Body ?? union.Default, depth + 1);
              break;
          }

          break;
        }
      }
  }

  // ── Parser ────────────────────────────────────────────────────────────────

  private InvalidDataException Malformed() => new($"Pack200: malformed attribute layout '{this._text}'.");

  private char Take() => this._position < this._text.Length ? this._text[this._position++] : throw this.Malformed();

  private bool TryTake(char expected) {
    if (this._position >= this._text.Length || this._text[this._position] != expected)
      return false;
    ++this._position;
    return true;
  }

  private void Expect(char expected) {
    if (!this.TryTake(expected))
      throw this.Malformed();
  }

  private int TakeSize() => this.Take() switch {
    'B' => 1,
    'H' => 2,
    'I' => 4,
    'V' => 0,
    _ => throw this.Malformed(),
  };

  private int TakeNumber() {
    var negative = this.TryTake('-');
    var start = this._position;
    long value = 0;
    while (this._position < this._text.Length && char.IsAsciiDigit(this._text[this._position]))
      value = (value * 10 + this._text[this._position++] - '0') & uint.MaxValue;
    if (this._position == start)
      throw this.Malformed();
    return (int)(negative ? -value : value);
  }

  private void ParseElements(List<Element> target, Callable? caller, int depth) {
    if (depth > MaxDepth)
      throw this.Malformed();

    while (this._position < this._text.Length && this._text[this._position] != ']')
      target.Add(this.ParseElement(caller, depth));
  }

  private Value Integer(ValueKind kind, bool signed) {
    var size = this.TakeSize();
    return new(kind, size, kind switch {
      ValueKind.Offset or ValueKind.IndexOffset => Pack200Coding.Branch5,
      ValueKind.Index => Pack200Coding.Bci5,
      _ when signed => Pack200Coding.Signed5,
      _ when size == 1 => Pack200Coding.Byte1,
      _ => Pack200Coding.Unsigned5,
    });
  }

  private Element ParseElement(Callable? caller, int depth) {
    var type = this.Take();
    switch (type) {
      case 'B' or 'H' or 'I' or 'V':
        --this._position;
        return this.Integer(ValueKind.Integer, false);
      case 'F':
        return this.Integer(ValueKind.Integer, false);
      case 'S':
        return this.Integer(ValueKind.Integer, true);
      case 'P':
        return this.Integer(this.TryTake('O') ? ValueKind.IndexOffset : ValueKind.Index, false);
      case 'O':
        this.TryTake('S');
        return this.Integer(ValueKind.Offset, false);
      case 'N': {
        var result = new Replication(this.Integer(ValueKind.Integer, false));
        this.ParseBody(result.Body, caller, depth);
        return result;
      }
      case 'T': {
        var result = new Union(this.Integer(ValueKind.Integer, this.TryTake('S')));
        for (;;) {
          this.Expect('(');
          if (this.TryTake(')')) {
            this.ParseBody(result.Default, caller, depth);
            return result;
          }

          var branch = new UnionCase();
          do {
            var from = this.TakeNumber();
            branch.Tags.Add((from, this.TryTake('-') ? this.TakeNumber() : from));
          } while (this.TryTake(','));

          this.Expect(')');
          this.ParseBody(branch.Body, caller, depth);
          result.Cases.Add(branch);
        }
      }
      case '(': {
        var call = new Call(caller ?? throw this.Malformed(), this.TakeNumber());
        this.Expect(')');
        caller.Calls.Add(call);
        return call;
      }
      case 'K' or 'R': {
        var pool = (type, this.Take()) switch {
          ('K', 'I') => Pack200Pool.Integer,
          ('K', 'J') => Pack200Pool.Long,
          ('K', 'F') => Pack200Pool.Float,
          ('K', 'D') => Pack200Pool.Double,
          ('K', 'S') => Pack200Pool.String,
          ('K', 'Q') => Pack200Pool.FieldSpecific,
          ('K', 'M') => Pack200Pool.MethodHandle,
          ('K', 'T') => Pack200Pool.MethodType,
          ('K', 'L') => Pack200Pool.LoadableValue,
          ('R', 'C') => Pack200Pool.Class,
          ('R', 'S') => Pack200Pool.Signature,
          ('R', 'D') => Pack200Pool.Descriptor,
          ('R', 'F') => Pack200Pool.Field,
          ('R', 'M') => Pack200Pool.Method,
          ('R', 'I') => Pack200Pool.InterfaceMethod,
          ('R', 'U') => Pack200Pool.Utf8,
          ('R', 'Q') => Pack200Pool.All,
          ('R', 'Y') => Pack200Pool.InvokeDynamic,
          ('R', 'B') => Pack200Pool.BootstrapMethod,
          ('R', 'N') => Pack200Pool.AnyMember,
          _ => throw this.Malformed(),
        };
        var nullable = this.TryTake('N');
        return new Value(ValueKind.Reference, this.TakeSize(), Pack200Coding.Unsigned5) { Pool = pool, IsNullable = nullable };
      }
      default:
        throw this.Malformed();
    }
  }

  private void ParseBody(List<Element> target, Callable? caller, int depth) {
    this.Expect('[');
    this.ParseElements(target, caller, depth + 1);
    this.Expect(']');
  }

  // ── Elements ──────────────────────────────────────────────────────────────

  internal enum ValueKind {
    /// <summary>A plain number, flag, count or tag.</summary>
    Integer,

    /// <summary>A bytecode index ('P').</summary>
    Index,

    /// <summary>A bytecode index transmitted relative to the one before it ('PO').</summary>
    IndexOffset,

    /// <summary>A distance to the bytecode index before it ('O').</summary>
    Offset,

    /// <summary>A constant.</summary>
    Reference,
  }

  internal abstract class Element;

  /// <summary>An element with a band of its own.</summary>
  internal class Value(ValueKind kind, int size, Pack200Coding coding) : Element {
    private int _next;

    public ValueKind Kind => kind;
    public int Size => size;
    public Pack200Coding Coding => coding;
    public Pack200Pool Pool { get; init; }
    public bool IsNullable { get; init; }
    public int[] Band { get; set; } = [];

    public int Next() => this._next < this.Band.Length ? this.Band[this._next++] : throw new InvalidDataException("Pack200: an attribute band is too short.");
  }

  private sealed class Replication(Value count) : Value(count.Kind, count.Size, count.Coding) {
    public List<Element> Body { get; } = [];
  }

  private sealed class Union(Value tag) : Value(tag.Kind, tag.Size, tag.Coding) {
    public List<UnionCase> Cases { get; } = [];
    public List<Element> Default { get; } = [];
  }

  private sealed class UnionCase {
    public List<(int From, int To)> Tags { get; } = [];
    public List<Element> Body { get; } = [];
    public bool Matches(int tag) => this.Tags.Exists(t => tag >= t.From && tag <= t.To);
  }

  private sealed class Call(Callable caller, int distance) : Element {
    public Callable Caller => caller;
    public int Distance => distance;
    public Callable? Target { get; set; }
  }

  private sealed class Callable(int number) {
    public int Number => number;
    public List<Element> Body { get; } = [];
    public List<Call> Calls { get; } = [];
    public bool IsBackward { get; set; }
    public long Entries { get; set; }
  }
}
