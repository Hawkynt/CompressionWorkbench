namespace Compression.Core.Image.Ccitt;

/// <summary>Decodes CCITT Group 3 1D (Modified Huffman, ITU-T T.4) compressed data to raw 1bpp scanlines.</summary>
/// <remarks>
/// End-of-line markers are optional and may carry any amount of fill in front of them; the make-up
/// codes for runs of 1792 and longer that both colours share are understood, so pages wider than a
/// fax line decode too.
/// </remarks>
public static class CcittG3Decoder {

  /// <summary>Decodes Group 3 1D compressed bytes to 1bpp pixel data.</summary>
  /// <param name="compressedData">The coded rows, first bit of the coding in the top bit of each byte.</param>
  /// <param name="width">Pixels across.</param>
  /// <param name="height">The most rows to decode; the result is sized for this many.</param>
  /// <returns>Packed rows, most significant bit first, a set bit being ink; rows the coding did not reach stay white.</returns>
  public static byte[] Decode(byte[] compressedData, int width, int height)
    => Decode(compressedData, width, height, out _);

  /// <summary>Decodes, reporting how many rows the coding actually held.</summary>
  /// <param name="compressedData">The coded rows, first bit of the coding in the top bit of each byte.</param>
  /// <param name="width">Pixels across.</param>
  /// <param name="height">The most rows to decode; the result is sized for this many.</param>
  /// <param name="rowsDecoded">How many rows the coding held before it ran out or broke off.</param>
  /// <returns>Packed rows, most significant bit first, a set bit being ink.</returns>
  /// <remarks>
  /// A bare fax stream carries no page size, so the only way to learn its height is to decode until
  /// the coding runs out. Callers that already know the height can ignore the count.
  /// </remarks>
  public static byte[] Decode(byte[] compressedData, int width, int height, out int rowsDecoded) {
    var bytesPerRow = (width + 7) / 8;
    var pixelData = new byte[bytesPerRow * height];
    var bitReader = new _BitReader(compressedData);

    rowsDecoded = 0;

    // A stream commonly opens with a marker, and one sits between rows; skipping before each row
    // rather than only after handles both, since a stream without them is left alone.
    for (var row = 0; row < height; ++row) {
      _SkipEol(bitReader);

      var rowOffset = row * bytesPerRow;
      var x = 0;
      var isWhite = true;
      var ranOut = false;

      while (x < width) {
        var runLength = _DecodeRunLength(bitReader, isWhite);
        if (runLength < 0) {
          ranOut = true;
          break;
        }

        runLength = Math.Min(runLength, width - x);

        if (!isWhite)
          _SetBlackPixels(pixelData, rowOffset, x, runLength);

        x += runLength;
        isWhite = !isWhite;
      }

      // A row that ran out mid-way is not a row; it is where the coding stopped.
      if (ranOut && x == 0)
        break;

      rowsDecoded = row + 1;
      if (ranOut)
        break;

    }

    return pixelData;
  }

/// <summary>
  /// Measures how wide a line is by adding up the runs of the first one.
  /// </summary>
  /// <remarks>
  /// A bare Group 3 stream states no size anywhere, so the width had to be assumed — and the fax
  /// scan line, 1728, is only the commonest of several. It need not be assumed at all: every line's
  /// runs add up to exactly the width, and a line ends with a marker that is not a run code, so
  /// adding them until the run decoder refuses gives the width the coder used.
  /// </remarks>
  /// <param name="compressedData">The coded rows.</param>
  /// <returns>The width the first line adds up to, or zero if it cannot be read.</returns>
  public static int MeasureWidth(byte[] compressedData) {
    var reader = new _BitReader(compressedData);
    _SkipEol(reader);

    var total = 0;
    var isWhite = true;
    while (total <= _WIDEST_LINE) {
      var run = _DecodeRunLength(reader, isWhite);
      if (run < 0)
        break;

      total += run;
      isWhite = !isWhite;
    }

    return total is > 0 and <= _WIDEST_LINE ? total : 0;
  }

  /// <summary>Wider than any page a fax machine or scanner produces.</summary>
  private const int _WIDEST_LINE = 30000;

  private static int _DecodeRunLength(_BitReader reader, bool isWhite) {
    var totalRun = 0;

    // Read make-up codes (run >= 64)
    while (true) {
      var code = _DecodeNextCode(reader, isWhite);
      if (code < 0)
        return totalRun > 0 ? totalRun : -1;

      totalRun += code;
      if (code < 64)
        break;
    }

    return totalRun;
  }

  private static int _DecodeNextCode(in _BitReader reader, bool isWhite) {
    var termTable = isWhite ? CcittHuffmanTable.WhiteTerminating : CcittHuffmanTable.BlackTerminating;
    var makeUpTable = isWhite ? CcittHuffmanTable.WhiteMakeUp : CcittHuffmanTable.BlackMakeUp;

    var accumulated = 0;
    var bitsRead = 0;
    var maxBits = 13; // Longest code in the tables

    while (bitsRead < maxBits) {
      var bit = reader.ReadBit();
      if (bit < 0)
        return -1;

      accumulated = (accumulated << 1) | bit;
      ++bitsRead;

      // Check terminating codes
      for (var i = 0; i < termTable.Length; ++i)
        if (termTable[i].BitLength == bitsRead && termTable[i].Code == accumulated)
          return i;

      // Check make-up codes
      for (var i = 0; i < makeUpTable.Length; ++i)
        if (makeUpTable[i].BitLength == bitsRead && makeUpTable[i].Code == accumulated)
          return (i + 1) * 64;

      // Runs of 1792 and longer are coded the same way whatever the colour; without these a page
      // wider than about 1800 pixels cannot be read at all.
      for (var i = 0; i < CcittHuffmanTable.SharedMakeUp.Length; ++i)
        if (CcittHuffmanTable.SharedMakeUp[i].BitLength == bitsRead && CcittHuffmanTable.SharedMakeUp[i].Code == accumulated)
          return CcittHuffmanTable.SharedMakeUp[i].RunLength;
    }

    return -1;
  }

  /// <summary>Steps over an end-of-line marker and any fill bits before it, if one is there.</summary>
  /// <remarks>
  /// This used to swallow twelve bits whichever they were, so a stream without markers lost the
  /// first twelve bits of every row after the first. A marker is padded on its left with as many
  /// zero bits as the sender liked, so the fill has to be walked past one bit at a time — and only
  /// while a marker is still ahead, or the walk eats a legitimate run of zeros.
  /// </remarks>
  private static void _SkipEol(_BitReader reader) {
    if (reader.AtEnd)
      return;

    // The marker is eleven zeros and a one, and a sender may pad in front of it with more zeros.
    // Nothing else in the coding has a run of zeros that long, so counting them first tells a marker
    // from a run code without consuming anything — which matters, because most run codes start with
    // a zero and taking those for fill destroys them.
    const int zerosInMarker = CcittHuffmanTable.EolBitLength - 1;
    var zeros = reader.PeekZeroRun(_MaximumFillBits);
    if (zeros < zerosInMarker || zeros >= _MaximumFillBits)
      return;

    for (var i = 0; i <= zeros; ++i)
      reader.ReadBit();
  }

  /// <summary>How much padding to tolerate in front of a marker before giving up on finding one.</summary>
  private const int _MaximumFillBits = 4096;

  private static void _SetBlackPixels(byte[] pixelData, int rowOffset, int x, int count) {
    for (var i = 0; i < count; ++i) {
      var px = x + i;
      var byteIndex = rowOffset + (px >> 3);
      var bitIndex = 7 - (px & 7);
      pixelData[byteIndex] |= (byte)(1 << bitIndex);
    }
  }

  private sealed class _BitReader(byte[] data) {
    private int _bytePos;
    private int _bitPos = 7;

    /// <summary>How many zero bits come next, without consuming anything. Stops at a given limit.</summary>
    public int PeekZeroRun(int limit) {
      int bytePos = _bytePos, bitPos = _bitPos;

      for (var count = 0; count < limit; ++count) {
        if (bytePos >= data.Length)
          return count;

        if (((data[bytePos] >> bitPos) & 1) != 0)
          return count;

        if (--bitPos >= 0)
          continue;

        bitPos = 7;
        ++bytePos;
      }

      return limit;
    }

    /// <summary>Whether there is anything left to read.</summary>
    public bool AtEnd => _bytePos >= data.Length;

    public int ReadBit() {
      if (_bytePos >= data.Length)
        return -1;

      var bit = (data[_bytePos] >> _bitPos) & 1;
      --_bitPos;
      if (_bitPos < 0) {
        _bitPos = 7;
        ++_bytePos;
      }

      return bit;
    }
  }
}
