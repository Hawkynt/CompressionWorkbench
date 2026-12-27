namespace FileFormat.Pack200;

/// <summary>
/// Decodes one segment. All bands are read first, because their sizes depend on one another; the
/// class files are then written one by one, each taking the next values of every band.
/// </summary>
/// <remarks>Implemented from the JSR-200 specification; section numbers refer to it.</remarks>
internal sealed class Pack200SegmentDecoder {
  // #archive_options (section 5.2.1)
  private const int HaveSpecialFormats = 1 << 0;
  private const int HaveNumbers = 1 << 1;
  private const int HaveAllCodeFlags = 1 << 2;
  private const int HaveExtraCounts = 1 << 3;
  private const int HaveFileHeaders = 1 << 4;
  private const int HaveFileTimes = 1 << 6;
  private const int HaveFileOptions = 1 << 7;
  private const int HaveFileSizeHigh = 1 << 8;
  private const int HaveClassFlagsHigh = 1 << 9;

  /// <summary>The flag bit that announces attributes listed by index, or an explicit nested class name.</summary>
  private const int Overflow = 16;

  private const int IsStatic = 1 << 3;
  private const int IsClassStub = 1 << 1;

  // Predefined attributes with rules of their own (section 5.5.1).
  private const int SourceFileIndex = 17;
  private const int CodeIndex = 17;
  private const int InnerClassesIndex = 23;
  private const int VersionIndex = 24;

  private const string Annotations = "[NH[(1)]]" + Annotation;
  private const string Annotation = "[RSHNH[RUH(1)]]" + ElementValue;
  private const string ElementValue =
    "[TB(66,67,73,83,90)[KIH](68)[KDH](70)[KFH](74)[KJH](99)[RSH](101)[RSHRUH](115)[RUH](91)[NH[(0)]](64)[RSHNH[RUH(0)]]()[]]";
  private const string ParameterAnnotations = "[NB[(1)]]" + Annotations;
  private const string TypeAnnotations =
    "[NH[(1)(2)(3)]][TB(0-1)[B](16)[FH](17-18)[BB](19-21)[](22)[B](23)[H](64-65)[NH[PHOHH]](66)[H](67-70)[PH](71-75)[PHB]()[]][NB[BB]]" + Annotation;
  private const string StackMap =
    "[NH[(1)]][TB(64-127)[(2)](247)[(1)(2)](248-251)[(1)](252)[(1)(2)](253)[(1)(2)(2)](254)[(1)(2)(2)(2)](255)[(1)NH[(2)]NH[(2)]]()[]][H][TB(7)[RCH](8)[PH]()[]]";

  private readonly Pack200BandReader _reader;
  private readonly int _options;
  private readonly long _end;
  private readonly int _attributeDefinitions;
  private readonly int[] _constantCounts = new int[16];
  private readonly int _nestedClassCount;
  private readonly int _fileCount;

  private readonly AttributeSet[] _attributes = new AttributeSet[4];
  private Pack200ConstantPool _pool = null!;
  private NestedClass[] _nested = [];
  private readonly Dictionary<Pack200Constant, NestedClass> _nestedByClass = [];
  private ILookup<Pack200Constant, NestedClass> _nestedByOuter = null!;
  private Pack200Constant[] _thisClass = [];
  private Pack200Constant[] _superClass = [];
  private int[] _interfaceCounts = [];
  private int[] _interfaces = [];
  private int[] _fieldCounts = [];
  private int[] _methodCounts = [];
  private int[] _fieldDescriptors = [];
  private int[] _methodDescriptors = [];
  private readonly Queue<List<NestedClass>> _localNested = new();
  private int[] _minorVersions = [];
  private int[] _majorVersions = [];
  private CodeHeader[] _codes = [];
  private readonly int[][] _handlers = new int[4][];
  private Pack200Bytecode _bytecode = null!;

  private int _nextInterface, _nextField, _nextMethod, _nextVersion, _nextCode, _nextHandler;

  /// <summary>Reads the segment header at the reader's position.</summary>
  public Pack200SegmentDecoder(Pack200BandReader reader) {
    this._reader = reader;
    foreach (var expected in Pack200Reader.Magic)
      if (reader.ReadByte() != expected)
        throw new InvalidDataException("Pack200: missing 0xCAFED00D magic.");

    this.MinVersion = Number();
    this.MajVersion = Number();
    this._options = Number();
    this._end = -1;
    if (this.Has(HaveFileHeaders)) {
      var size = (long)(uint)Raw() << 32 | (uint)Raw();
      if (size != 0) {
        this._end = reader.Position + size;
        if (size < 0 || this._end > reader.Length)
          throw new InvalidDataException("Pack200: the archive is shorter than its header says.");
      }

      Raw(); // #archive_next_count, a hint for progress displays
      this.ModTime = (uint)Raw();
      this._fileCount = Number();
    }

    var bandHeaders = 0;
    if (this.Has(HaveSpecialFormats)) {
      bandHeaders = Number();
      this._attributeDefinitions = Number();
    }

    var counts = this._constantCounts;
    counts[0] = Number();
    if (this.Has(HaveNumbers))
      ReadCounts(Pack200ConstantKind.Integer, Pack200ConstantKind.Double);
    ReadCounts(Pack200ConstantKind.String, Pack200ConstantKind.InterfaceMethod);
    if (this.Has(HaveExtraCounts))
      ReadCounts(Pack200ConstantKind.MethodHandle, Pack200ConstantKind.InvokeDynamic);

    this._nestedClassCount = Number();
    this.DefaultClassMinVersion = Number();
    this.DefaultClassMajVersion = Number();
    this.ClassCount = Number();
    reader.BandHeaders = reader.ReadBytes(bandHeaders);

    int Raw() => (int)reader.ReadValue(Pack200Coding.Unsigned5);

    int Number() => Raw() is var value and >= 0 ? value : throw new InvalidDataException("Pack200: a header field is out of range.");

    void ReadCounts(Pack200ConstantKind first, Pack200ConstantKind last) {
      for (var kind = first; kind <= last; ++kind)
        counts[(int)kind] = Number();
    }
  }

  public int MinVersion { get; }
  public int MajVersion { get; }
  public int Options => this._options;
  public int DefaultClassMinVersion { get; }
  public int DefaultClassMajVersion { get; }
  public int ClassCount { get; }
  public long ModTime { get; }
  public int Utf8Count => this._constantCounts[(int)Pack200ConstantKind.Utf8];
  public int ClassPoolCount => this._constantCounts[(int)Pack200ConstantKind.Class];

  /// <summary>The number of files stored as they were.</summary>
  public int ResourceFileCount { get; private set; }

  /// <summary>The internal names of the classes, known once the bands are read.</summary>
  public IReadOnlyList<string> ClassNames => Array.ConvertAll(this._thisClass, static c => c.Text);

  private bool Has(int option) => (this._options & option) != 0;

  // ── Bands ─────────────────────────────────────────────────────────────────

  /// <summary>Reads all bands and returns the files of the segment in their order.</summary>
  public List<Pack200File> ReadFiles() {
    this._pool = new(this._reader, this._constantCounts);
    this.ReadAttributeDefinitions();
    this.ReadNestedClasses();
    this.ReadClasses();
    this.ReadCodeHeaders();
    this._bytecode = new(this._reader, this._pool, this._codes.Length);
    var files = this.ReadFileBands();
    if (this._end >= 0) {
      if (this._reader.Position > this._end)
        throw new InvalidDataException("Pack200: the segment is longer than its header says.");
      this._reader.Seek((int)this._end);
    }

    return files;
  }

  private int[] Unsigned(long count) => this._reader.ReadInts(Pack200Coding.Unsigned5, count);
  private int[] Delta(long count) => this._reader.ReadInts(Pack200Coding.Delta5, count);

  private void ReadAttributeDefinitions() {
    (int Index, string Name, string Layout)[] shared = [
      (19, "Signature", "RSH"),
      (20, "Deprecated", ""),
      (21, "RuntimeVisibleAnnotations", Annotations),
      (22, "RuntimeInvisibleAnnotations", Annotations),
      (27, "RuntimeVisibleTypeAnnotations", TypeAnnotations),
      (28, "RuntimeInvisibleTypeAnnotations", TypeAnnotations),
    ];
    this._attributes[(int)Pack200Context.Class] = Create(Pack200Context.Class, [
      .. shared, (SourceFileIndex, "SourceFile", "RUNH"), (18, "EnclosingMethod", "RCHRDNH"),
      (InnerClassesIndex, "InnerClasses", ""), (VersionIndex, "class-file version", ""),
    ]);
    this._attributes[(int)Pack200Context.Field] = Create(Pack200Context.Field, [.. shared, (17, "ConstantValue", "KQH")]);
    this._attributes[(int)Pack200Context.Method] = Create(Pack200Context.Method, [
      .. shared, (CodeIndex, "Code", ""), (18, "Exceptions", "NH[RCH]"),
      (23, "RuntimeVisibleParameterAnnotations", ParameterAnnotations),
      (24, "RuntimeInvisibleParameterAnnotations", ParameterAnnotations),
      (25, "AnnotationDefault", ElementValue), (26, "MethodParameters", "NB[RUNHFH]"),
    ]);
    this._attributes[(int)Pack200Context.Code] = Create(Pack200Context.Code, [
      (0, "StackMapTable", StackMap), (1, "LineNumberTable", "NH[PHH]"),
      (2, "LocalVariableTable", "NH[PHOHRUHRSHH]"), (3, "LocalVariableTypeTable", "NH[PHOHRUHRSHH]"),
      .. shared[4..],
    ]);

    var headers = this._reader.ReadInts(Pack200Coding.Byte1, this._attributeDefinitions);
    var names = this.Unsigned(this._attributeDefinitions);
    var layouts = this.Unsigned(this._attributeDefinitions);
    for (var i = 0; i < headers.Length; ++i)
      this._attributes[headers[i] & 3].Define(
        (headers[i] >> 2) - 1,
        new(this._pool.Get(Pack200Pool.Utf8, names[i]).Text, this._pool.Get(Pack200Pool.Utf8, layouts[i]).Text, false));

    AttributeSet Create(Pack200Context context, ReadOnlySpan<(int Index, string Name, string Layout)> predefined) {
      var result = new AttributeSet(this.Has(HaveClassFlagsHigh << (int)context));
      foreach (var (index, name, layout) in predefined)
        result.Layouts[index] = new(name, layout, true);
      return result;
    }
  }

  private void ReadNestedClasses() {
    var classes = this._reader.ReadInts(Pack200Coding.Udelta5, this._nestedClassCount);
    var flags = this.Unsigned(classes.Length);
    var explicitCount = flags.Count(static f => (f & 1 << Overflow) != 0);
    var outers = this.Delta(explicitCount);
    var names = this.Delta(explicitCount);
    this._nested = new NestedClass[classes.Length];
    var next = 0;
    for (var i = 0; i < classes.Length; ++i) {
      var inner = this._pool.Get(Pack200Pool.Class, classes[i]);
      Pack200Constant? outer, name;
      if ((flags[i] & 1 << Overflow) != 0) {
        outer = this._pool.Resolve(Pack200Pool.Class, outers[next] - 1, null);
        name = this._pool.Resolve(Pack200Pool.Utf8, names[next++] - 1, null);
      } else
        (outer, name) = this.PredictNestedClass(inner.Text);

      this._nested[i] = new(inner, flags[i] & 0xFFFF, outer, name, i);
      this._nestedByClass.TryAdd(inner, this._nested[i]);
    }

    this._nestedByOuter = this._nested.Where(static n => n.Outer != null).ToLookup(static n => n.Outer!);
  }

  /// <summary>Takes the outer class and the simple name from the name of a nested class (section 5.7).</summary>
  private (Pack200Constant? Outer, Pack200Constant? Name) PredictNestedClass(string text) {
    var package = text.AsSpan().LastIndexOfAny('/', '.') + 1;
    var local = text.AsSpan(package);
    var separator = local.LastIndexOfAnyInRange('\0', '-');
    if (separator < 0 || separator == local.Length - 1 || local[separator + 1] <= '9')
      return (null, null);

    var name = this._pool.StringOf(local[(separator + 1)..].ToString());
    var before = local[..separator];
    var number = before[(before.LastIndexOfAnyInRange('\0', '-') + 1)..];
    if (number.Length < before.Length && number.Length > 0 && !number.ContainsAnyExceptInRange('0', '9'))
      return (null, name);

    return before.IsEmpty ? (null, null) : (this._pool.ClassOf(text[..(package + separator)]), name);
  }

  private void ReadClasses() {
    var count = this.ClassCount;
    this._thisClass = Array.ConvertAll(this.Delta(count), i => this._pool.Get(Pack200Pool.Class, i));
    this._superClass = Array.ConvertAll(this.Delta(count), i => this._pool.Get(Pack200Pool.Class, i));
    this._interfaceCounts = this.Delta(count);
    this._interfaces = this.Delta(Pack200Layout.Sum(this._interfaceCounts));
    this._fieldCounts = this.Delta(count);
    this._methodCounts = this.Delta(count);

    this._fieldDescriptors = this.Delta(Pack200Layout.Sum(this._fieldCounts));
    var fields = this._attributes[(int)Pack200Context.Field];
    fields.ReadFlags(this._reader, this._fieldDescriptors.Length);
    fields.ReadBands(this._reader);

    this._methodDescriptors = this._reader.ReadInts(Pack200Coding.Mdelta5, Pack200Layout.Sum(this._methodCounts));
    var methods = this._attributes[(int)Pack200Context.Method];
    methods.ReadFlags(this._reader, this._methodDescriptors.Length);
    methods.ReadBands(this._reader);

    var classes = this._attributes[(int)Pack200Context.Class];
    classes.ReadFlags(this._reader, count);
    classes.ReadBands(this._reader, index => {
      switch (index) {
        case InnerClassesIndex:
          this.ReadLocalNestedClasses(classes.Layouts[index].Uses);
          break;
        case VersionIndex:
          this._minorVersions = this.Unsigned(classes.Layouts[index].Uses);
          this._majorVersions = this.Unsigned(classes.Layouts[index].Uses);
          break;
      }
    });
  }

  private void ReadLocalNestedClasses(long uses) {
    var counts = this.Unsigned(uses);
    var classes = this.Unsigned(Pack200Layout.Sum(counts));
    var flags = this.Unsigned(classes.Length);
    var explicitCount = flags.Length - flags.Count(0);
    var outers = this.Unsigned(explicitCount);
    var names = this.Unsigned(explicitCount);
    int next = 0, nextExplicit = 0;
    foreach (var count in counts) {
      var tuples = new List<NestedClass>(count);
      for (var i = 0; i < count; ++i, ++next) {
        var inner = this._pool.Get(Pack200Pool.Class, classes[next]);
        if (flags[next] == 0)
          tuples.Add(this._nestedByClass.GetValueOrDefault(inner)
            ?? throw new InvalidDataException("Pack200: an unknown nested class."));
        else
          tuples.Add(new(
            inner, flags[next] & 0xFFFF,
            this._pool.Resolve(Pack200Pool.Class, outers[nextExplicit] - 1, null),
            this._pool.Resolve(Pack200Pool.Utf8, names[nextExplicit++] - 1, null), -1));
      }

      this._localNested.Enqueue(tuples);
    }
  }

  private void ReadCodeHeaders() {
    var headers = this._reader.ReadInts(Pack200Coding.Byte1, this._attributes[(int)Pack200Context.Method].Layouts[CodeIndex].Uses);
    var explicitCount = headers.Count(0);
    var stacks = this.Unsigned(explicitCount);
    var locals = this.Unsigned(explicitCount);
    var handlers = this.Unsigned(explicitCount);
    this._codes = new CodeHeader[headers.Length];
    var next = 0;
    for (var i = 0; i < headers.Length; ++i)
      this._codes[i] = headers[i] switch {
        0 => new(stacks[next], locals[next], handlers[next++], true),
        < 145 => new((headers[i] - 1) % 12, (headers[i] - 1) / 12, 0, this.Has(HaveAllCodeFlags)),
        < 209 => new((headers[i] - 145) % 8, (headers[i] - 145) / 8, 1, this.Has(HaveAllCodeFlags)),
        _ => new((headers[i] - 209) % 7, (headers[i] - 209) / 7, 2, this.Has(HaveAllCodeFlags)),
      };

    var total = Pack200Layout.Sum(Array.ConvertAll(this._codes, static c => c.Handlers));
    this._handlers[0] = this._reader.ReadInts(Pack200Coding.Bci5, total);
    this._handlers[1] = this._reader.ReadInts(Pack200Coding.Branch5, total);
    this._handlers[2] = this._reader.ReadInts(Pack200Coding.Branch5, total);
    this._handlers[3] = this.Unsigned(total);

    var codes = this._attributes[(int)Pack200Context.Code];
    codes.ReadFlags(this._reader, this._codes.Count(static c => c.HasFlags));
    codes.ReadBands(this._reader);
  }

  private List<Pack200File> ReadFileBands() {
    var count = this._fileCount;
    var names = this.Unsigned(count);
    var high = this.Unsigned(this.Has(HaveFileSizeHigh) ? count : 0);
    var low = this.Unsigned(count);
    var times = this.Delta(this.Has(HaveFileTimes) ? count : 0);
    var options = this.Unsigned(this.Has(HaveFileOptions) ? count : 0);

    var files = new List<Pack200File>();
    var nextClass = 0;
    for (var i = 0; i < count; ++i) {
      var name = this._pool.Get(Pack200Pool.Utf8, names[i]).Text;
      var size = (high.Length > 0 ? (long)high[i] << 32 : 0) | (uint)low[i];
      var time = this.ModTime + (times.Length > 0 ? times[i] : 0);
      if (options.Length > 0 && (options[i] & IsClassStub) != 0) {
        if (size != 0 || nextClass >= this.ClassCount)
          throw new InvalidDataException("Pack200: a class stub without a class.");
        AddClass(name, time);
      } else {
        ++this.ResourceFileCount;
        files.Add(new(name, this._reader.ReadBytes(size), time, false));
      }
    }

    // Classes without a stub follow under their own names.
    while (nextClass < this.ClassCount)
      AddClass(string.Empty, this.ModTime);
    return files;

    void AddClass(string name, long time) {
      var index = nextClass++;
      files.Add(new(name.Length > 0 ? name : this._thisClass[index].Text + ".class", this.WriteClass(index), time, true));
    }
  }

  // ── Class files ───────────────────────────────────────────────────────────

  private byte[] WriteClass(int index) {
    var buffer = new Pack200ClassBuffer(index + 1);
    var thisClass = this._thisClass[index];
    var superClass = this._superClass[index] == thisClass ? null : this._superClass[index];
    var attributes = this._attributes[(int)Pack200Context.Class];

    buffer.U2(attributes.AccessFlags(index));
    buffer.Reference(thisClass);
    buffer.Reference(superClass);
    buffer.U2(this._interfaceCounts[index]);
    for (var i = 0; i < this._interfaceCounts[index]; ++i)
      buffer.Reference(this._pool.Get(Pack200Pool.Class, this._interfaces[this._nextInterface++]));

    buffer.U2(this._fieldCounts[index]);
    for (var i = 0; i < this._fieldCounts[index]; ++i)
      this.WriteField(buffer);
    buffer.U2(this._methodCounts[index]);
    for (var i = 0; i < this._methodCounts[index]; ++i)
      this.WriteMethod(buffer, thisClass, superClass);

    var countAt = buffer.Length;
    var count = 0;
    var minor = this.DefaultClassMinVersion;
    var major = this.DefaultClassMajVersion;
    List<NestedClass>? local = null;
    buffer.U2(0);
    var writer = new Pack200AttributeWriter(buffer, this._pool, null, null);
    foreach (var layout in attributes.Of(index)) {
      if (layout == attributes.Layouts[InnerClassesIndex] && layout.IsPredefined)
        local = this._localNested.Dequeue();
      else if (layout == attributes.Layouts[VersionIndex] && layout.IsPredefined) {
        minor = this._minorVersions[this._nextVersion];
        major = this._majorVersions[this._nextVersion++];
      } else {
        ++count;
        this.WriteAttribute(buffer, writer, layout, thisClass);
      }
    }

    var bootstrapMethods = buffer.Constants.Where(static c => c.Kind == Pack200ConstantKind.BootstrapMethod).OrderBy(static c => c.Order).ToList();
    if (bootstrapMethods.Count > 0) {
      ++count;
      this.WriteBootstrapMethods(buffer, bootstrapMethods);
    }

    if (this.SelectNestedClasses(buffer, thisClass, local) is { } nested) {
      ++count;
      this.WriteNestedClasses(buffer, nested);
    }

    buffer.PatchU2(countAt, count);
    return Assemble(buffer, minor, major);
  }

  private void WriteField(Pack200ClassBuffer buffer) {
    var index = this._nextField++;
    var descriptor = this._pool.Get(Pack200Pool.Descriptor, this._fieldDescriptors[index]);
    var writer = new Pack200AttributeWriter(buffer, this._pool, descriptor.References[1].Text, null);
    this.WriteMember(buffer, this._attributes[(int)Pack200Context.Field], index, descriptor, layout => this.WriteAttribute(buffer, writer, layout, null));
  }

  private void WriteMethod(Pack200ClassBuffer buffer, Pack200Constant thisClass, Pack200Constant? superClass) {
    var index = this._nextMethod++;
    var attributes = this._attributes[(int)Pack200Context.Method];
    var descriptor = this._pool.Get(Pack200Pool.Descriptor, this._methodDescriptors[index]);
    var writer = new Pack200AttributeWriter(buffer, this._pool, null, null);
    this.WriteMember(buffer, attributes, index, descriptor, layout => {
      if (layout != attributes.Layouts[CodeIndex] || !layout.IsPredefined) {
        this.WriteAttribute(buffer, writer, layout, null);
        return;
      }

      var slots = Pack200Bytecode.ArgumentSlots(descriptor.References[1].Text) + ((attributes.AccessFlags(index) & IsStatic) != 0 ? 0 : 1);
      var instructions = this.WriteCode(buffer, thisClass, superClass, slots);
      writer = new(buffer, this._pool, null, instructions);
    });
  }

  private void WriteMember(Pack200ClassBuffer buffer, AttributeSet attributes, int index, Pack200Constant descriptor, Action<Pack200Layout> write) {
    buffer.U2(attributes.AccessFlags(index));
    buffer.Reference(descriptor.References[0]);
    buffer.Reference(descriptor.References[1]);
    var countAt = buffer.Length;
    var count = 0;
    buffer.U2(0);
    foreach (var layout in attributes.Of(index)) {
      ++count;
      write(layout);
    }

    buffer.PatchU2(countAt, count);
  }

  private int BeginAttribute(Pack200ClassBuffer buffer, string name) {
    buffer.Reference(this._pool.StringOf(name));
    buffer.U4(0);
    return buffer.Length;
  }

  private static void EndAttribute(Pack200ClassBuffer buffer, int start) => buffer.PatchU4(start - 4, buffer.Length - start);

  private void WriteAttribute(Pack200ClassBuffer buffer, Pack200AttributeWriter writer, Pack200Layout layout, Pack200Constant? thisClass) {
    var start = this.BeginAttribute(buffer, layout.Name);
    // A null in the predefined SourceFile layout stands for the obvious name (section 5.6).
    if (thisClass != null && layout.IsPredefined && layout == this._attributes[(int)Pack200Context.Class].Layouts[SourceFileIndex])
      buffer.Reference(layout.NextReference(this._pool) ?? this._pool.StringOf(SourceFileOf(thisClass.Text)));
    else
      layout.Write(writer);
    EndAttribute(buffer, start);
  }

  private static string SourceFileOf(string className) {
    var name = className.AsSpan()[(className.AsSpan().LastIndexOfAny('/', '.') + 1)..];
    var end = name.IndexOfAnyInRange('\0', '-');
    return string.Concat(end < 0 ? name : name[..end], ".java");
  }

  private Pack200InstructionMap WriteCode(Pack200ClassBuffer buffer, Pack200Constant thisClass, Pack200Constant? superClass, int argumentSlots) {
    var header = this._codes[this._nextCode++];
    var start = this.BeginAttribute(buffer, "Code");
    buffer.U2(header.Stack);
    buffer.U2(header.Locals + argumentSlots);
    buffer.U4(0);
    var codeStart = buffer.Length;
    var instructions = this._bytecode.Write(buffer, thisClass, superClass);
    EndAttribute(buffer, codeStart);

    buffer.U2(header.Handlers);
    for (var i = 0; i < header.Handlers; ++i) {
      var handler = this._nextHandler++;
      var number = 0;
      for (var part = 0; part < 3; ++part) {
        number += this._handlers[part][handler];
        buffer.U2(instructions.IndexOf(number));
      }

      buffer.Reference(this._pool.Resolve(Pack200Pool.Class, this._handlers[3][handler] - 1, null));
    }

    var countAt = buffer.Length;
    var count = 0;
    buffer.U2(0);
    if (header.HasFlags) {
      var writer = new Pack200AttributeWriter(buffer, this._pool, null, instructions);
      var attributes = this._attributes[(int)Pack200Context.Code];
      foreach (var layout in attributes.Of(attributes.NextEntity++)) {
        ++count;
        this.WriteAttribute(buffer, writer, layout, null);
      }
    }

    buffer.PatchU2(countAt, count);
    EndAttribute(buffer, start);
    return instructions;
  }

  private void WriteBootstrapMethods(Pack200ClassBuffer buffer, List<Pack200Constant> methods) {
    var start = this.BeginAttribute(buffer, "BootstrapMethods");
    buffer.U2(methods.Count);
    for (var i = 0; i < methods.Count; ++i) {
      methods[i].Index = i;
      buffer.Reference(methods[i].References[0]);
      buffer.U2(methods[i].References.Length - 1);
      foreach (var argument in methods[i].References.AsSpan(1))
        buffer.Reference(argument);
    }

    EndAttribute(buffer, start);
  }

  /// <summary>
  /// The nested classes the class file has to describe: those its constants mention with everything
  /// around them, adjusted by what the archive lists for the class (section 7.2).
  /// </summary>
  private List<NestedClass>? SelectNestedClasses(Pack200ClassBuffer buffer, Pack200Constant thisClass, List<NestedClass>? local) {
    if (local is { Count: 0 })
      return null;

    var relevant = new SortedSet<NestedClass>(Comparer<NestedClass>.Create(static (a, b) => a.Order.CompareTo(b.Order)));
    foreach (var member in this._nestedByOuter[thisClass])
      relevant.Add(member);
    foreach (var constant in buffer.Constants)
      for (var c = constant; c is { Kind: Pack200ConstantKind.Class } && this._nestedByClass.TryGetValue(c, out var nested) && relevant.Add(nested);)
        c = nested.Outer;

    if (local == null)
      return relevant.Count == 0 ? null : [.. relevant];

    // The specification names the local rows first, but both unpackers of the JDK write them last.
    return [
      .. relevant.Where(r => !local.Exists(r.IsSameAs)),
      .. local.Where(l => !relevant.Any(l.IsSameAs)),
    ];
  }

  private void WriteNestedClasses(Pack200ClassBuffer buffer, List<NestedClass> nested) {
    var start = this.BeginAttribute(buffer, "InnerClasses");
    buffer.U2(nested.Count);
    foreach (var tuple in nested) {
      buffer.Reference(tuple.Inner);
      buffer.Reference(tuple.Outer);
      buffer.Reference(tuple.Name);
      buffer.U2(tuple.Flags);
    }

    EndAttribute(buffer, start);
  }

  /// <summary>Orders the constant pool as section 7.2 demands and puts it in front of the body.</summary>
  private static byte[] Assemble(Pack200ClassBuffer body, int minor, int major) {
    var constants = body.Constants
      .Where(static c => c.Kind != Pack200ConstantKind.BootstrapMethod)
      .OrderBy(c => c.ShortRequestedBy == body.Serial ? 0 : 1)
      .ThenBy(static c => c.Order)
      .ThenBy(static c => c.Kind)
      .ThenBy(static c => c.Text, StringComparer.Ordinal)
      .ToList();
    var index = 1;
    foreach (var constant in constants) {
      constant.Index = index;
      index += constant.Kind is Pack200ConstantKind.Long or Pack200ConstantKind.Double ? 2 : 1;
    }

    if (index > ushort.MaxValue)
      throw new InvalidDataException("Pack200: a class file has too many constants.");

    body.ResolveReferences();
    var result = new Pack200ClassBuffer(0);
    result.U4(unchecked((int)0xCAFEBABE));
    result.U2(minor);
    result.U2(major);
    result.U2(index);
    foreach (var constant in constants)
      constant.WriteTo(result);
    result.Append(body.Written);
    return result.Written.ToArray();
  }

  private readonly record struct CodeHeader(int Stack, int Locals, int Handlers, bool HasFlags);

  /// <summary>A row of an InnerClasses attribute; <paramref name="Order"/> is its place in the segment's list.</summary>
  private sealed record NestedClass(Pack200Constant Inner, int Flags, Pack200Constant? Outer, Pack200Constant? Name, int Order) {
    public bool IsSameAs(NestedClass other)
      => this.Inner == other.Inner && this.Flags == other.Flags && this.Outer == other.Outer && this.Name == other.Name;
  }

  /// <summary>The attributes of one context: their layouts by index and which class, field, method or code has which.</summary>
  private sealed class AttributeSet(bool hasHighFlags) {
    private long[] _flags = [];
    private long _ownFlagBits;
    private int[] _overflowCounts = [];
    private int[] _overflow = [];
    private int[] _overflowStart = [];
    private int _nextIndex = hasHighFlags ? 63 : 32;

    public SortedDictionary<int, Pack200Layout> Layouts { get; } = [];

    /// <summary>The entity whose attributes come next, for contexts in which not every entity has flags.</summary>
    public int NextEntity { get; set; }

    /// <summary>Adds a layout the archive defines; a negative bit makes it an overflow attribute.</summary>
    public void Define(int bit, Pack200Layout layout) {
      if (bit == Overflow)
        throw new InvalidDataException("Pack200: flag bit 16 cannot carry an attribute.");
      if (bit is >= 0 and < Overflow)
        this._ownFlagBits |= 1L << bit;
      this.Layouts[bit >= 0 ? bit : this._nextIndex++] = layout;
    }

    public int AccessFlags(int entity) => (int)(this._flags[entity] & 0xFFFF & ~this._ownFlagBits);

    public void ReadFlags(Pack200BandReader reader, int count) {
      var high = hasHighFlags ? reader.ReadInts(Pack200Coding.Unsigned5, count) : null;
      var low = reader.ReadInts(Pack200Coding.Unsigned5, count);
      this._flags = new long[count];
      for (var i = 0; i < count; ++i)
        this._flags[i] = (high == null ? 0 : (long)high[i] << 32) | (uint)low[i];

      this._overflowCounts = reader.ReadInts(Pack200Coding.Unsigned5, this._flags.Count(static f => (f & 1 << Overflow) != 0));
      this._overflow = reader.ReadInts(Pack200Coding.Unsigned5, Pack200Layout.Sum(this._overflowCounts));
      this._overflowStart = new int[count];
      int next = 0, start = 0;
      for (var i = 0; i < count; ++i) {
        this._overflowStart[i] = start;
        if ((this._flags[i] & 1 << Overflow) != 0)
          start += this._overflowCounts[next++];
      }

      foreach (var index in this._overflow)
        ++this.Layout(index).Uses;
      foreach (var (index, layout) in this.Layouts)
        if (index < 63)
          layout.Uses += this._flags.Count(f => (f >> index & 1) != 0);
    }

    /// <summary>Reads call counts and bands: first the predefined layouts, then the archive's own, both by index.</summary>
    public void ReadBands(Pack200BandReader reader, Action<int>? special = null) {
      var ordered = this.Layouts.OrderBy(static l => l.Value.IsPredefined ? 0 : 1).ToList();
      var calls = reader.ReadInts(Pack200Coding.Unsigned5, ordered.Where(static l => l.Value.Uses > 0).Sum(static l => (long)l.Value.BackwardCallables));
      var next = ((IEnumerable<int>)calls).GetEnumerator();
      foreach (var (index, layout) in ordered) {
        if (layout.IsPredefined)
          special?.Invoke(index);
        layout.ReadBands(reader, next);
      }
    }

    private Pack200Layout Layout(int index)
      => this.Layouts.GetValueOrDefault(index) ?? throw new InvalidDataException($"Pack200: attribute {index} has no layout.");

    /// <summary>The attributes of an entity: those its flags name by bit, then the listed ones (section 7.1).</summary>
    public IEnumerable<Pack200Layout> Of(int entity) {
      var flags = this._flags[entity];
      foreach (var (index, layout) in this.Layouts)
        if (index < 63 && (flags >> index & 1) != 0)
          yield return layout;

      var end = entity + 1 < this._overflowStart.Length ? this._overflowStart[entity + 1] : this._overflow.Length;
      for (var i = this._overflowStart[entity]; i < end; ++i)
        yield return this.Layout(this._overflow[i]);
    }
  }
}
