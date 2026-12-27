using System.Buffers.Binary;

namespace Compression.Core.DiskImage.Lvm;

/// <summary>
/// A classic (copy-on-write) snapshot: chunks recorded in the store come from there, all others
/// from the origin as it is now.
/// </summary>
/// <remarks>Layout: <c>docs/LVM2-ON-DISK.md</c>, "Snapshot store".</remarks>
internal sealed class LvmSnapshotStream : LvmReadOnlyStream {
  private const uint Magic = 0x70416E53; // "SnAp"

  private readonly Stream _origin;
  private readonly Stream _store;
  private readonly long _chunkSize;
  private readonly Dictionary<long, long> _exceptions = [];

  /// <exception cref="InvalidDataException">The store has no intact snapshot header.</exception>
  /// <exception cref="LvmUnavailableException">The snapshot overflowed or was invalidated.</exception>
  public LvmSnapshotStream(Stream origin, Stream store, long length) : base(length) {
    this._origin = origin;
    this._store = store;

    Span<byte> header = stackalloc byte[16];
    ReadExactly(store, 0, header);
    if (BinaryPrimitives.ReadUInt32LittleEndian(header) != Magic || BinaryPrimitives.ReadUInt32LittleEndian(header[8..]) != 1)
      throw new InvalidDataException("LVM2: the snapshot store has no version 1 header.");
    if (BinaryPrimitives.ReadUInt32LittleEndian(header[4..]) == 0)
      throw new LvmUnavailableException("the snapshot is invalid: its store ran full");
    var sectors = BinaryPrimitives.ReadUInt32LittleEndian(header[12..]);
    if (sectors is < 8 or > 1 << 20 || !System.Numerics.BitOperations.IsPow2(sectors))
      throw new InvalidDataException($"LVM2: snapshot chunk size of {sectors} sectors.");
    this._chunkSize = sectors * 512L;

    var table = new byte[this._chunkSize];
    var pairs = table.Length / 16;
    for (long chunk = 1; (chunk + 1) * this._chunkSize <= store.Length; chunk += pairs + 1) {
      ReadExactly(store, chunk * this._chunkSize, table);
      for (var i = 0; i < pairs; ++i) {
        var from = BinaryPrimitives.ReadInt64LittleEndian(table.AsSpan(i * 16));
        var to = BinaryPrimitives.ReadInt64LittleEndian(table.AsSpan(i * 16 + 8));
        if (to == 0)
          return;
        if (from < 0 || to < 0 || to >= store.Length / this._chunkSize)
          throw new InvalidDataException("LVM2: a snapshot exception points outside the store.");
        this._exceptions[from] = to;
      }
    }
  }

  /// <inheritdoc/>
  protected override int ReadMapped(long offset, Span<byte> buffer) {
    var (chunk, inside) = Math.DivRem(offset, this._chunkSize);
    var count = (int)Math.Min(buffer.Length, this._chunkSize - inside);
    if (this._exceptions.TryGetValue(chunk, out var stored))
      ReadExactly(this._store, stored * this._chunkSize + inside, buffer[..count]);
    else
      ReadExactly(this._origin, offset, buffer[..count]);
    return count;
  }
}
