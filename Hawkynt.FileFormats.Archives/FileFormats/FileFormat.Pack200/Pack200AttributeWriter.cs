namespace FileFormat.Pack200;

/// <summary>
/// Turns the band values of attribute layouts into class file bytes, with what the surrounding
/// field or method contributes: the type a constant value has and where instructions start.
/// </summary>
internal sealed class Pack200AttributeWriter(Pack200ClassBuffer buffer, Pack200ConstantPool pool, string? fieldType, Pack200InstructionMap? instructions) {
  private int _number;
  private int _index;

  public void Write(Pack200Layout.Value element, int value) {
    switch (element.Kind) {
      case Pack200Layout.ValueKind.Reference:
        buffer.Reference(pool.Resolve(element.Pool, element.IsNullable ? value - 1 : value, fieldType), element.Size);
        break;
      case Pack200Layout.ValueKind.Index:
        this.Move(value);
        buffer.Integer(this._index, element.Size);
        break;
      case Pack200Layout.ValueKind.IndexOffset:
        this.Move(this._number + value);
        buffer.Integer(this._index, element.Size);
        break;
      case Pack200Layout.ValueKind.Offset:
        var start = this._index;
        this.Move(this._number + value);
        buffer.Integer(this._index - start, element.Size);
        break;
      default:
        buffer.Integer(value, element.Size);
        break;
    }
  }

  private void Move(int number) {
    if (instructions == null)
      throw new InvalidDataException("Pack200: a bytecode index outside of a method body.");
    this._number = number;
    this._index = instructions.IndexOf(number);
  }
}

/// <summary>The instruction starts of a method body and the renumbering built on them (section 5.5.2).</summary>
internal sealed class Pack200InstructionMap(int[] boundaries) {
  /// <summary>
  /// The bytecode index with the given number. The starts of all instructions and the end of the
  /// code come first, then every index between them; numbers beyond the code stand for themselves.
  /// </summary>
  public int IndexOf(int number) {
    if (number < 0 || number > boundaries[^1])
      return number;
    if (number < boundaries.Length)
      return boundaries[number];

    // boundaries[i] - i counts the indexes inside instructions that come before boundary i.
    var inside = number - boundaries.Length;
    int low = 0, high = boundaries.Length - 1;
    while (low < high) {
      var middle = (low + high) / 2;
      if (boundaries[middle] - middle > inside)
        high = middle;
      else
        low = middle + 1;
    }

    return inside + low;
  }
}
