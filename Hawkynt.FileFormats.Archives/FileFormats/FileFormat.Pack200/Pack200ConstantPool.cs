using System.Runtime.InteropServices;
using System.Text;

namespace FileFormat.Pack200;

/// <summary>A constant pool or group of pools an index can refer to.</summary>
internal enum Pack200Pool {
  // The first sixteen follow Pack200ConstantKind.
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

  /// <summary>Every constant (cp_All).</summary>
  All,

  /// <summary>What an ldc can load (cp_LoadableValue).</summary>
  LoadableValue,

  /// <summary>Fields, methods and interface methods (cp_AnyMember).</summary>
  AnyMember,

  /// <summary>The pool that fits the type of the current field.</summary>
  FieldSpecific,
}

/// <summary>The constant pools of one segment (JSR-200 section 5.3).</summary>
internal sealed class Pack200ConstantPool {
  /// <summary>The longest string a class file can hold, which every string of the pool goes into.</summary>
  private const int MaxStringLength = ushort.MaxValue;

  /// <summary>Shared prefixes let a small archive describe a lot of text; this bounds the total.</summary>
  private const long MaxTotalLength = 1L << 29;

  private readonly Pack200Constant[][] _pools = new Pack200Constant[16][];
  private readonly Pack200Constant[] _all;
  private readonly Pack200Constant[] _loadable;
  private readonly Pack200Constant[] _members;
  private readonly Dictionary<string, Pack200Constant> _strings = new(StringComparer.Ordinal);
  private readonly Dictionary<string, Pack200Constant> _classes = new(StringComparer.Ordinal);
  private readonly Dictionary<(Pack200ConstantKind Kind, Pack200Constant Class), List<Pack200Constant>> _byClass = [];
  private readonly Dictionary<Pack200Constant, List<Pack200Constant>> _constructors = [];
  private int _order;

  /// <summary>Reads the constant pool bands; <paramref name="counts"/> has a count per kind.</summary>
  public Pack200ConstantPool(Pack200BandReader reader, int[] counts) {
    var ud = Pack200Coding.Udelta5;
    var d = Pack200Coding.Delta5;

    this.ReadStrings(reader, counts[0]);
    this.ReadNumbers(reader, Pack200ConstantKind.Integer, counts, false);
    this.ReadNumbers(reader, Pack200ConstantKind.Float, counts, false);
    this.ReadNumbers(reader, Pack200ConstantKind.Long, counts, true);
    this.ReadNumbers(reader, Pack200ConstantKind.Double, counts, true);
    this.ReadSingles(reader, Pack200ConstantKind.String, counts, Pack200Pool.Utf8);
    this.ReadSingles(reader, Pack200ConstantKind.Class, counts, Pack200Pool.Utf8);
    foreach (var entry in this._pools[(int)Pack200ConstantKind.Class])
      this._classes.TryAdd(entry.Text, entry);
    this.ReadSignatures(reader, counts[(int)Pack200ConstantKind.Signature]);
    this.ReadPairs(reader, Pack200ConstantKind.Descriptor, counts, Pack200Pool.Utf8, Pack200Pool.Signature);
    this.ReadPairs(reader, Pack200ConstantKind.Field, counts, Pack200Pool.Class, Pack200Pool.Descriptor);
    this.ReadPairs(reader, Pack200ConstantKind.Method, counts, Pack200Pool.Class, Pack200Pool.Descriptor);
    this.ReadPairs(reader, Pack200ConstantKind.InterfaceMethod, counts, Pack200Pool.Class, Pack200Pool.Descriptor);
    this._members = [
      .. this._pools[(int)Pack200ConstantKind.Field],
      .. this._pools[(int)Pack200ConstantKind.Method],
      .. this._pools[(int)Pack200ConstantKind.InterfaceMethod],
    ];

    var handles = counts[(int)Pack200ConstantKind.MethodHandle];
    var kinds = reader.ReadInts(d, handles);
    var members = reader.ReadInts(ud, handles);
    this.Fill(Pack200ConstantKind.MethodHandle, handles, (i, order) => new(Pack200ConstantKind.MethodHandle, order) {
      Bits = kinds[i],
      References = [this.Get(Pack200Pool.AnyMember, members[i])],
    });
    this.ReadSingles(reader, Pack200ConstantKind.MethodType, counts, Pack200Pool.Signature);
    this._loadable = [
      .. this._pools[(int)Pack200ConstantKind.Integer],
      .. this._pools[(int)Pack200ConstantKind.Float],
      .. this._pools[(int)Pack200ConstantKind.Long],
      .. this._pools[(int)Pack200ConstantKind.Double],
      .. this._pools[(int)Pack200ConstantKind.String],
      .. this._pools[(int)Pack200ConstantKind.Class],
      .. this._pools[(int)Pack200ConstantKind.MethodHandle],
      .. this._pools[(int)Pack200ConstantKind.MethodType],
    ];

    var bootstraps = counts[(int)Pack200ConstantKind.BootstrapMethod];
    var methods = reader.ReadInts(d, bootstraps);
    var argumentCounts = reader.ReadInts(ud, bootstraps);
    var arguments = reader.ReadInts(d, Pack200Layout.Sum(argumentCounts));
    var next = 0;
    this.Fill(Pack200ConstantKind.BootstrapMethod, bootstraps, (i, order) => {
      var references = new Pack200Constant[argumentCounts[i] + 1];
      references[0] = this.Get(Pack200Pool.MethodHandle, methods[i]);
      for (var a = 1; a < references.Length; ++a)
        references[a] = this.Get(Pack200Pool.LoadableValue, arguments[next++]);
      return new(Pack200ConstantKind.BootstrapMethod, order) { References = references };
    });
    this.ReadPairs(reader, Pack200ConstantKind.InvokeDynamic, counts, Pack200Pool.BootstrapMethod, Pack200Pool.Descriptor);

    this._all = [.. this._pools.SelectMany(static p => p)];
    foreach (var member in this._members) {
      var owner = member.References[0];
      Append(this._byClass, (member.Kind, owner), member);
      if (member.Kind == Pack200ConstantKind.Method && member.References[1].References[0].Text == "<init>")
        Append(this._constructors, owner, member);
    }

    static void Append<TKey>(Dictionary<TKey, List<Pack200Constant>> target, TKey key, Pack200Constant value) where TKey : notnull
      => (CollectionsMarshal.GetValueRefOrAddDefault(target, key, out _) ??= []).Add(value);
  }

  /// <summary>The constant at an index, which has to exist.</summary>
  public Pack200Constant Get(Pack200Pool pool, int index)
    => this.Resolve(pool, index, null) ?? throw new InvalidDataException($"Pack200: a null reference to {pool}.");

  /// <summary>The constant at an index; -1 stands for none.</summary>
  public Pack200Constant? Resolve(Pack200Pool pool, int index, string? fieldType) {
    if (index == -1)
      return null;
    var entries = pool switch {
      Pack200Pool.All => this._all,
      Pack200Pool.LoadableValue => this._loadable,
      Pack200Pool.AnyMember => this._members,
      Pack200Pool.FieldSpecific => this._pools[(int)PoolOf(fieldType)],
      _ => this._pools[(int)pool],
    };
    return (uint)index < (uint)entries.Length
      ? entries[index]
      : throw new InvalidDataException($"Pack200: index {index} is outside of {pool}.");
  }

  /// <summary>The member of <paramref name="owner"/> with the given number among its fields or methods.</summary>
  public Pack200Constant MemberOf(Pack200ConstantKind kind, Pack200Constant owner, int index)
    => At(this._byClass.GetValueOrDefault((kind, owner)), index);

  /// <summary>The constructor of <paramref name="owner"/> with the given number.</summary>
  public Pack200Constant ConstructorOf(Pack200Constant owner, int index)
    => At(this._constructors.GetValueOrDefault(owner), index);

  private static Pack200Constant At(List<Pack200Constant>? members, int index)
    => members != null && (uint)index < (uint)members.Count ? members[index] : throw new InvalidDataException("Pack200: an unknown class member.");

  /// <summary>The string with this spelling, added when the archive did not transmit it.</summary>
  public Pack200Constant StringOf(string text) {
    ref var entry = ref CollectionsMarshal.GetValueRefOrAddDefault(this._strings, text, out _);
    return entry ??= new(Pack200ConstantKind.Utf8, Pack200Constant.NotTransmitted) { Text = text };
  }

  /// <summary>The class with this name, added when the archive did not transmit it.</summary>
  public Pack200Constant ClassOf(string name) {
    ref var entry = ref CollectionsMarshal.GetValueRefOrAddDefault(this._classes, name, out _);
    return entry ??= new(Pack200ConstantKind.Class, Pack200Constant.NotTransmitted) { Text = name, References = [this.StringOf(name)] };
  }

  private static Pack200ConstantKind PoolOf(string? fieldType) => fieldType switch {
    "B" or "S" or "C" or "Z" or "I" => Pack200ConstantKind.Integer,
    "J" => Pack200ConstantKind.Long,
    "F" => Pack200ConstantKind.Float,
    "D" => Pack200ConstantKind.Double,
    "Ljava/lang/Class;" => Pack200ConstantKind.Class,
    "Ljava/lang/String;" => Pack200ConstantKind.String,
    _ => throw new InvalidDataException($"Pack200: a field of type '{fieldType}' has no constant value."),
  };

  // ── Bands ─────────────────────────────────────────────────────────────────

  private void Fill(Pack200ConstantKind kind, int count, Func<int, int, Pack200Constant> create) {
    var entries = new Pack200Constant[count];
    for (var i = 0; i < count; ++i)
      entries[i] = create(i, this._order++);
    this._pools[(int)kind] = entries;
  }

  private void ReadStrings(Pack200BandReader reader, int count) {
    var prefixes = reader.ReadInts(Pack200Coding.Delta5, Math.Max(0, count - 2));
    var suffixes = reader.ReadInts(Pack200Coding.Unsigned5, Math.Max(0, count - 1));
    var characters = reader.ReadInts(Pack200Coding.Char3, Pack200Layout.Sum(suffixes));
    var bigSuffixes = reader.ReadInts(Pack200Coding.Delta5, suffixes.Count(static s => s == 0));
    Pack200Layout.Sum(bigSuffixes);
    var bigCharacters = Array.ConvertAll(bigSuffixes, length => reader.ReadInts(Pack200Coding.Delta5, length));

    int next = 0, nextBig = 0;
    var total = 0L;
    var text = new StringBuilder();
    this.Fill(Pack200ConstantKind.Utf8, count, (i, order) => {
      if (i > 0) {
        var prefix = i == 1 ? 0 : prefixes[i - 2];
        if ((uint)prefix > (uint)text.Length)
          throw new InvalidDataException("Pack200: a string prefix is longer than the string before it.");
        text.Length = prefix;
        var suffix = suffixes[i - 1] == 0 ? bigCharacters[nextBig++] : characters.AsSpan(next, suffixes[i - 1]);
        if (suffixes[i - 1] != 0)
          next += suffix.Length;
        foreach (var c in suffix)
          text.Append((char)c);
        total += text.Length;
        if (text.Length > MaxStringLength || total > MaxTotalLength)
          throw new InvalidDataException("Pack200: the string pool is too large.");
      }

      Pack200Constant result = new(Pack200ConstantKind.Utf8, order) { Text = text.ToString() };
      this._strings.TryAdd(result.Text, result);
      return result;
    });
  }

  private void ReadNumbers(Pack200BandReader reader, Pack200ConstantKind kind, int[] counts, bool isWide) {
    var count = counts[(int)kind];
    var high = reader.ReadInts(Pack200Coding.Udelta5, count);
    var low = isWide ? reader.ReadInts(Pack200Coding.Delta5, count) : null;
    this.Fill(kind, count, (i, order) => new(kind, order) { Bits = low == null ? high[i] : ((long)high[i] << 32) | (uint)low[i] });
  }

  private void ReadSingles(Pack200BandReader reader, Pack200ConstantKind kind, int[] counts, Pack200Pool target) {
    var references = reader.ReadInts(Pack200Coding.Udelta5, counts[(int)kind]);
    this.Fill(kind, references.Length, (i, order) => {
      var reference = this.Get(target, references[i]);
      return new(kind, order) { Text = reference.Text, References = [reference] };
    });
  }

  private void ReadPairs(Pack200BandReader reader, Pack200ConstantKind kind, int[] counts, Pack200Pool first, Pack200Pool second) {
    var a = reader.ReadInts(Pack200Coding.Delta5, counts[(int)kind]);
    var b = reader.ReadInts(Pack200Coding.Udelta5, counts[(int)kind]);
    this.Fill(kind, a.Length, (i, order) => new(kind, order) { References = [this.Get(first, a[i]), this.Get(second, b[i])] });
  }

  /// <summary>
  /// A signature is a form in which every 'L' is followed by the name of a class. In a class file it is
  /// a string like any other, so one with the spelling of a transmitted string is that string.
  /// </summary>
  private void ReadSignatures(Pack200BandReader reader, int count) {
    var forms = Array.ConvertAll(reader.ReadInts(Pack200Coding.Delta5, count), index => this.Get(Pack200Pool.Utf8, index).Text);
    var classes = reader.ReadInts(Pack200Coding.Udelta5, forms.Sum(static f => (long)f.AsSpan().Count('L')));
    var next = 0;
    var total = 0L;
    var text = new StringBuilder();
    this.Fill(Pack200ConstantKind.Signature, count, (i, order) => {
      text.Clear();
      foreach (var c in forms[i]) {
        text.Append(c);
        if (c != 'L')
          continue;
        text.Append(this.Get(Pack200Pool.Class, classes[next++]).Text);
        if (text.Length > MaxStringLength)
          throw new InvalidDataException("Pack200: a signature is too long.");
      }

      total += text.Length;
      if (total > MaxTotalLength)
        throw new InvalidDataException("Pack200: the signature pool is too large.");

      Pack200Constant result = new(Pack200ConstantKind.Signature, order) { Text = text.ToString() };
      return this._strings.TryAdd(result.Text, result) ? result : this._strings[result.Text];
    });
  }
}
