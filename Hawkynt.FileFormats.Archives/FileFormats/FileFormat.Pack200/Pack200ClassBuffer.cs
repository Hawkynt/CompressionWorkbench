using System.Buffers.Binary;

namespace FileFormat.Pack200;

/// <summary>
/// The big-endian output of a class file. References to constants are noted while the body is
/// written and filled in once the constant pool has its order.
/// </summary>
internal sealed class Pack200ClassBuffer(int serial) {
  private readonly List<(int Position, int Size, Pack200Constant Constant)> _references = [];
  private byte[] _data = new byte[1024];

  /// <summary>The number of the class file, which marks the constants it asks for.</summary>
  public int Serial => serial;

  public int Length { get; private set; }

  /// <summary>The constants the class file needs so far, each once.</summary>
  public List<Pack200Constant> Constants { get; } = [];

  public ReadOnlySpan<byte> Written => this._data.AsSpan(0, this.Length);

  private Span<byte> Reserve(int count) {
    if (this.Length + count > this._data.Length)
      Array.Resize(ref this._data, Math.Max(this._data.Length * 2, this.Length + count));
    var result = this._data.AsSpan(this.Length, count);
    this.Length += count;
    return result;
  }

  public void U1(int value) => this.Reserve(1)[0] = (byte)value;
  public void U2(int value) => BinaryPrimitives.WriteUInt16BigEndian(this.Reserve(2), (ushort)value);
  public void U4(int value) => BinaryPrimitives.WriteInt32BigEndian(this.Reserve(4), value);
  public void Append(ReadOnlySpan<byte> bytes) => bytes.CopyTo(this.Reserve(bytes.Length));

  /// <summary>Writes an integer in <paramref name="size"/> bytes; zero bytes write nothing.</summary>
  public void Integer(int value, int size) {
    switch (size) {
      case 0: break;
      case 1: this.U1(value); break;
      case 2: this.U2(value); break;
      case 4: this.U4(value); break;
      default: throw new InvalidDataException($"Pack200: an integer of {size} bytes.");
    }
  }

  public void PatchU2(int position, int value) => BinaryPrimitives.WriteUInt16BigEndian(this._data.AsSpan(position), (ushort)value);
  public void PatchU4(int position, int value) => BinaryPrimitives.WriteInt32BigEndian(this._data.AsSpan(position), value);

  /// <summary>Writes a reference to a constant, or zero for none.</summary>
  public void Reference(Pack200Constant? constant, int size = 2) {
    if (constant != null) {
      this.Request(constant);
      if (size == 1)
        constant.ShortRequestedBy = serial;
      if (size != 0)
        this._references.Add((this.Length, size, constant));
    }

    this.Integer(0, size);
  }

  /// <summary>Adds a constant and everything it refers to.</summary>
  public void Request(Pack200Constant constant) {
    if (constant.RequestedBy == serial)
      return;
    constant.RequestedBy = serial;
    this.Constants.Add(constant);
    foreach (var reference in constant.References)
      this.Request(reference);
  }

  /// <summary>Fills in the noted references from the final indexes.</summary>
  public void ResolveReferences() {
    foreach (var (position, size, constant) in this._references)
      switch (size) {
        case 1 when constant.Index > byte.MaxValue:
          throw new InvalidDataException("Pack200: a one-byte constant reference is out of reach.");
        case 1: this._data[position] = (byte)constant.Index; break;
        case 2: this.PatchU2(position, constant.Index); break;
        default: this.PatchU4(position, constant.Index); break;
      }
  }
}
