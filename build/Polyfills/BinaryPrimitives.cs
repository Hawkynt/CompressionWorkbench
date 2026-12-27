// System.Buffers.Binary.BinaryPrimitives for .NET Framework 3.5 and 4.0, where neither the
// framework nor FrameworkExtensions.Backports provides it (Backports covers 4.5 and newer through
// System.Memory). Same names, signatures and results as the real type; byte-by-byte, because these
// frameworks have no faster primitive to build on. Compiled only for net35 and net40.

#if !NET45_OR_GREATER && !NETSTANDARD && !NETCOREAPP

namespace System.Buffers.Binary;

internal static class BinaryPrimitives {

  public static short ReverseEndianness(short value) => (short)(ushort)((ushort)value >> 8 | (ushort)value << 8);

  public static short ReadInt16LittleEndian(ReadOnlySpan<byte> source) {
    if (source.Length < 2)
      throw new ArgumentOutOfRangeException(nameof(source));

    return (short)(((ushort)source[0] << 0) | ((ushort)source[1] << 8));
  }

  public static void WriteInt16LittleEndian(Span<byte> destination, short value) {
    if (destination.Length < 2)
      throw new ArgumentOutOfRangeException(nameof(destination));

    var v = (ushort)value;
    destination[0] = (byte)(v >> 0);
    destination[1] = (byte)(v >> 8);
  }

  public static bool TryReadInt16LittleEndian(ReadOnlySpan<byte> source, out short value) {
    if (source.Length < 2) {
      value = 0;
      return false;
    }

    value = ReadInt16LittleEndian(source);
    return true;
  }

  public static bool TryWriteInt16LittleEndian(Span<byte> destination, short value) {
    if (destination.Length < 2)
      return false;

    WriteInt16LittleEndian(destination, value);
    return true;
  }

  public static short ReadInt16BigEndian(ReadOnlySpan<byte> source) {
    if (source.Length < 2)
      throw new ArgumentOutOfRangeException(nameof(source));

    return (short)(((ushort)source[1] << 0) | ((ushort)source[0] << 8));
  }

  public static void WriteInt16BigEndian(Span<byte> destination, short value) {
    if (destination.Length < 2)
      throw new ArgumentOutOfRangeException(nameof(destination));

    var v = (ushort)value;
    destination[1] = (byte)(v >> 0);
    destination[0] = (byte)(v >> 8);
  }

  public static bool TryReadInt16BigEndian(ReadOnlySpan<byte> source, out short value) {
    if (source.Length < 2) {
      value = 0;
      return false;
    }

    value = ReadInt16BigEndian(source);
    return true;
  }

  public static bool TryWriteInt16BigEndian(Span<byte> destination, short value) {
    if (destination.Length < 2)
      return false;

    WriteInt16BigEndian(destination, value);
    return true;
  }

  public static ushort ReverseEndianness(ushort value) => (ushort)(ushort)((ushort)value >> 8 | (ushort)value << 8);

  public static ushort ReadUInt16LittleEndian(ReadOnlySpan<byte> source) {
    if (source.Length < 2)
      throw new ArgumentOutOfRangeException(nameof(source));

    return (ushort)(((ushort)source[0] << 0) | ((ushort)source[1] << 8));
  }

  public static void WriteUInt16LittleEndian(Span<byte> destination, ushort value) {
    if (destination.Length < 2)
      throw new ArgumentOutOfRangeException(nameof(destination));

    var v = (ushort)value;
    destination[0] = (byte)(v >> 0);
    destination[1] = (byte)(v >> 8);
  }

  public static bool TryReadUInt16LittleEndian(ReadOnlySpan<byte> source, out ushort value) {
    if (source.Length < 2) {
      value = 0;
      return false;
    }

    value = ReadUInt16LittleEndian(source);
    return true;
  }

  public static bool TryWriteUInt16LittleEndian(Span<byte> destination, ushort value) {
    if (destination.Length < 2)
      return false;

    WriteUInt16LittleEndian(destination, value);
    return true;
  }

  public static ushort ReadUInt16BigEndian(ReadOnlySpan<byte> source) {
    if (source.Length < 2)
      throw new ArgumentOutOfRangeException(nameof(source));

    return (ushort)(((ushort)source[1] << 0) | ((ushort)source[0] << 8));
  }

  public static void WriteUInt16BigEndian(Span<byte> destination, ushort value) {
    if (destination.Length < 2)
      throw new ArgumentOutOfRangeException(nameof(destination));

    var v = (ushort)value;
    destination[1] = (byte)(v >> 0);
    destination[0] = (byte)(v >> 8);
  }

  public static bool TryReadUInt16BigEndian(ReadOnlySpan<byte> source, out ushort value) {
    if (source.Length < 2) {
      value = 0;
      return false;
    }

    value = ReadUInt16BigEndian(source);
    return true;
  }

  public static bool TryWriteUInt16BigEndian(Span<byte> destination, ushort value) {
    if (destination.Length < 2)
      return false;

    WriteUInt16BigEndian(destination, value);
    return true;
  }

  public static int ReverseEndianness(int value) {
    var v = (uint)value;
    return (int)((v >> 24) | ((v >> 8) & 0xFF00u) | ((v << 8) & 0xFF0000u) | (v << 24));
  }

  public static int ReadInt32LittleEndian(ReadOnlySpan<byte> source) {
    if (source.Length < 4)
      throw new ArgumentOutOfRangeException(nameof(source));

    return (int)(((uint)source[0] << 0) | ((uint)source[1] << 8) | ((uint)source[2] << 16) | ((uint)source[3] << 24));
  }

  public static void WriteInt32LittleEndian(Span<byte> destination, int value) {
    if (destination.Length < 4)
      throw new ArgumentOutOfRangeException(nameof(destination));

    var v = (uint)value;
    destination[0] = (byte)(v >> 0);
    destination[1] = (byte)(v >> 8);
    destination[2] = (byte)(v >> 16);
    destination[3] = (byte)(v >> 24);
  }

  public static bool TryReadInt32LittleEndian(ReadOnlySpan<byte> source, out int value) {
    if (source.Length < 4) {
      value = 0;
      return false;
    }

    value = ReadInt32LittleEndian(source);
    return true;
  }

  public static bool TryWriteInt32LittleEndian(Span<byte> destination, int value) {
    if (destination.Length < 4)
      return false;

    WriteInt32LittleEndian(destination, value);
    return true;
  }

  public static int ReadInt32BigEndian(ReadOnlySpan<byte> source) {
    if (source.Length < 4)
      throw new ArgumentOutOfRangeException(nameof(source));

    return (int)(((uint)source[3] << 0) | ((uint)source[2] << 8) | ((uint)source[1] << 16) | ((uint)source[0] << 24));
  }

  public static void WriteInt32BigEndian(Span<byte> destination, int value) {
    if (destination.Length < 4)
      throw new ArgumentOutOfRangeException(nameof(destination));

    var v = (uint)value;
    destination[3] = (byte)(v >> 0);
    destination[2] = (byte)(v >> 8);
    destination[1] = (byte)(v >> 16);
    destination[0] = (byte)(v >> 24);
  }

  public static bool TryReadInt32BigEndian(ReadOnlySpan<byte> source, out int value) {
    if (source.Length < 4) {
      value = 0;
      return false;
    }

    value = ReadInt32BigEndian(source);
    return true;
  }

  public static bool TryWriteInt32BigEndian(Span<byte> destination, int value) {
    if (destination.Length < 4)
      return false;

    WriteInt32BigEndian(destination, value);
    return true;
  }

  public static uint ReverseEndianness(uint value) {
    var v = (uint)value;
    return (uint)((v >> 24) | ((v >> 8) & 0xFF00u) | ((v << 8) & 0xFF0000u) | (v << 24));
  }

  public static uint ReadUInt32LittleEndian(ReadOnlySpan<byte> source) {
    if (source.Length < 4)
      throw new ArgumentOutOfRangeException(nameof(source));

    return (uint)(((uint)source[0] << 0) | ((uint)source[1] << 8) | ((uint)source[2] << 16) | ((uint)source[3] << 24));
  }

  public static void WriteUInt32LittleEndian(Span<byte> destination, uint value) {
    if (destination.Length < 4)
      throw new ArgumentOutOfRangeException(nameof(destination));

    var v = (uint)value;
    destination[0] = (byte)(v >> 0);
    destination[1] = (byte)(v >> 8);
    destination[2] = (byte)(v >> 16);
    destination[3] = (byte)(v >> 24);
  }

  public static bool TryReadUInt32LittleEndian(ReadOnlySpan<byte> source, out uint value) {
    if (source.Length < 4) {
      value = 0;
      return false;
    }

    value = ReadUInt32LittleEndian(source);
    return true;
  }

  public static bool TryWriteUInt32LittleEndian(Span<byte> destination, uint value) {
    if (destination.Length < 4)
      return false;

    WriteUInt32LittleEndian(destination, value);
    return true;
  }

  public static uint ReadUInt32BigEndian(ReadOnlySpan<byte> source) {
    if (source.Length < 4)
      throw new ArgumentOutOfRangeException(nameof(source));

    return (uint)(((uint)source[3] << 0) | ((uint)source[2] << 8) | ((uint)source[1] << 16) | ((uint)source[0] << 24));
  }

  public static void WriteUInt32BigEndian(Span<byte> destination, uint value) {
    if (destination.Length < 4)
      throw new ArgumentOutOfRangeException(nameof(destination));

    var v = (uint)value;
    destination[3] = (byte)(v >> 0);
    destination[2] = (byte)(v >> 8);
    destination[1] = (byte)(v >> 16);
    destination[0] = (byte)(v >> 24);
  }

  public static bool TryReadUInt32BigEndian(ReadOnlySpan<byte> source, out uint value) {
    if (source.Length < 4) {
      value = 0;
      return false;
    }

    value = ReadUInt32BigEndian(source);
    return true;
  }

  public static bool TryWriteUInt32BigEndian(Span<byte> destination, uint value) {
    if (destination.Length < 4)
      return false;

    WriteUInt32BigEndian(destination, value);
    return true;
  }

  public static long ReverseEndianness(long value) {
    var v = (ulong)value;
    v = ((v >> 8) & 0x00FF00FF00FF00FFUL) | ((v & 0x00FF00FF00FF00FFUL) << 8);
    v = ((v >> 16) & 0x0000FFFF0000FFFFUL) | ((v & 0x0000FFFF0000FFFFUL) << 16);
    return (long)((v >> 32) | (v << 32));
  }

  public static long ReadInt64LittleEndian(ReadOnlySpan<byte> source) {
    if (source.Length < 8)
      throw new ArgumentOutOfRangeException(nameof(source));

    return (long)(((ulong)source[0] << 0) | ((ulong)source[1] << 8) | ((ulong)source[2] << 16) | ((ulong)source[3] << 24) | ((ulong)source[4] << 32) | ((ulong)source[5] << 40) | ((ulong)source[6] << 48) | ((ulong)source[7] << 56));
  }

  public static void WriteInt64LittleEndian(Span<byte> destination, long value) {
    if (destination.Length < 8)
      throw new ArgumentOutOfRangeException(nameof(destination));

    var v = (ulong)value;
    destination[0] = (byte)(v >> 0);
    destination[1] = (byte)(v >> 8);
    destination[2] = (byte)(v >> 16);
    destination[3] = (byte)(v >> 24);
    destination[4] = (byte)(v >> 32);
    destination[5] = (byte)(v >> 40);
    destination[6] = (byte)(v >> 48);
    destination[7] = (byte)(v >> 56);
  }

  public static bool TryReadInt64LittleEndian(ReadOnlySpan<byte> source, out long value) {
    if (source.Length < 8) {
      value = 0;
      return false;
    }

    value = ReadInt64LittleEndian(source);
    return true;
  }

  public static bool TryWriteInt64LittleEndian(Span<byte> destination, long value) {
    if (destination.Length < 8)
      return false;

    WriteInt64LittleEndian(destination, value);
    return true;
  }

  public static long ReadInt64BigEndian(ReadOnlySpan<byte> source) {
    if (source.Length < 8)
      throw new ArgumentOutOfRangeException(nameof(source));

    return (long)(((ulong)source[7] << 0) | ((ulong)source[6] << 8) | ((ulong)source[5] << 16) | ((ulong)source[4] << 24) | ((ulong)source[3] << 32) | ((ulong)source[2] << 40) | ((ulong)source[1] << 48) | ((ulong)source[0] << 56));
  }

  public static void WriteInt64BigEndian(Span<byte> destination, long value) {
    if (destination.Length < 8)
      throw new ArgumentOutOfRangeException(nameof(destination));

    var v = (ulong)value;
    destination[7] = (byte)(v >> 0);
    destination[6] = (byte)(v >> 8);
    destination[5] = (byte)(v >> 16);
    destination[4] = (byte)(v >> 24);
    destination[3] = (byte)(v >> 32);
    destination[2] = (byte)(v >> 40);
    destination[1] = (byte)(v >> 48);
    destination[0] = (byte)(v >> 56);
  }

  public static bool TryReadInt64BigEndian(ReadOnlySpan<byte> source, out long value) {
    if (source.Length < 8) {
      value = 0;
      return false;
    }

    value = ReadInt64BigEndian(source);
    return true;
  }

  public static bool TryWriteInt64BigEndian(Span<byte> destination, long value) {
    if (destination.Length < 8)
      return false;

    WriteInt64BigEndian(destination, value);
    return true;
  }

  public static ulong ReverseEndianness(ulong value) {
    var v = (ulong)value;
    v = ((v >> 8) & 0x00FF00FF00FF00FFUL) | ((v & 0x00FF00FF00FF00FFUL) << 8);
    v = ((v >> 16) & 0x0000FFFF0000FFFFUL) | ((v & 0x0000FFFF0000FFFFUL) << 16);
    return (ulong)((v >> 32) | (v << 32));
  }

  public static ulong ReadUInt64LittleEndian(ReadOnlySpan<byte> source) {
    if (source.Length < 8)
      throw new ArgumentOutOfRangeException(nameof(source));

    return (ulong)(((ulong)source[0] << 0) | ((ulong)source[1] << 8) | ((ulong)source[2] << 16) | ((ulong)source[3] << 24) | ((ulong)source[4] << 32) | ((ulong)source[5] << 40) | ((ulong)source[6] << 48) | ((ulong)source[7] << 56));
  }

  public static void WriteUInt64LittleEndian(Span<byte> destination, ulong value) {
    if (destination.Length < 8)
      throw new ArgumentOutOfRangeException(nameof(destination));

    var v = (ulong)value;
    destination[0] = (byte)(v >> 0);
    destination[1] = (byte)(v >> 8);
    destination[2] = (byte)(v >> 16);
    destination[3] = (byte)(v >> 24);
    destination[4] = (byte)(v >> 32);
    destination[5] = (byte)(v >> 40);
    destination[6] = (byte)(v >> 48);
    destination[7] = (byte)(v >> 56);
  }

  public static bool TryReadUInt64LittleEndian(ReadOnlySpan<byte> source, out ulong value) {
    if (source.Length < 8) {
      value = 0;
      return false;
    }

    value = ReadUInt64LittleEndian(source);
    return true;
  }

  public static bool TryWriteUInt64LittleEndian(Span<byte> destination, ulong value) {
    if (destination.Length < 8)
      return false;

    WriteUInt64LittleEndian(destination, value);
    return true;
  }

  public static ulong ReadUInt64BigEndian(ReadOnlySpan<byte> source) {
    if (source.Length < 8)
      throw new ArgumentOutOfRangeException(nameof(source));

    return (ulong)(((ulong)source[7] << 0) | ((ulong)source[6] << 8) | ((ulong)source[5] << 16) | ((ulong)source[4] << 24) | ((ulong)source[3] << 32) | ((ulong)source[2] << 40) | ((ulong)source[1] << 48) | ((ulong)source[0] << 56));
  }

  public static void WriteUInt64BigEndian(Span<byte> destination, ulong value) {
    if (destination.Length < 8)
      throw new ArgumentOutOfRangeException(nameof(destination));

    var v = (ulong)value;
    destination[7] = (byte)(v >> 0);
    destination[6] = (byte)(v >> 8);
    destination[5] = (byte)(v >> 16);
    destination[4] = (byte)(v >> 24);
    destination[3] = (byte)(v >> 32);
    destination[2] = (byte)(v >> 40);
    destination[1] = (byte)(v >> 48);
    destination[0] = (byte)(v >> 56);
  }

  public static bool TryReadUInt64BigEndian(ReadOnlySpan<byte> source, out ulong value) {
    if (source.Length < 8) {
      value = 0;
      return false;
    }

    value = ReadUInt64BigEndian(source);
    return true;
  }

  public static bool TryWriteUInt64BigEndian(Span<byte> destination, ulong value) {
    if (destination.Length < 8)
      return false;

    WriteUInt64BigEndian(destination, value);
    return true;
  }

  public static float ReadSingleLittleEndian(ReadOnlySpan<byte> source) {
    var bits = ReadInt32LittleEndian(source);
    return BitConverter.ToSingle(BitConverter.GetBytes(bits), 0);
  }

  public static void WriteSingleLittleEndian(Span<byte> destination, float value) => WriteInt32LittleEndian(destination, BitConverter.ToInt32(BitConverter.GetBytes(value), 0));

  public static float ReadSingleBigEndian(ReadOnlySpan<byte> source) {
    var bits = ReadInt32BigEndian(source);
    return BitConverter.ToSingle(BitConverter.GetBytes(bits), 0);
  }

  public static void WriteSingleBigEndian(Span<byte> destination, float value) => WriteInt32BigEndian(destination, BitConverter.ToInt32(BitConverter.GetBytes(value), 0));

  public static double ReadDoubleLittleEndian(ReadOnlySpan<byte> source) => BitConverter.Int64BitsToDouble(ReadInt64LittleEndian(source));

  public static void WriteDoubleLittleEndian(Span<byte> destination, double value) => WriteInt64LittleEndian(destination, BitConverter.DoubleToInt64Bits(value));

  public static double ReadDoubleBigEndian(ReadOnlySpan<byte> source) => BitConverter.Int64BitsToDouble(ReadInt64BigEndian(source));

  public static void WriteDoubleBigEndian(Span<byte> destination, double value) => WriteInt64BigEndian(destination, BitConverter.DoubleToInt64Bits(value));

  public static byte ReverseEndianness(byte value) => value;
  public static sbyte ReverseEndianness(sbyte value) => value;
}

#endif
