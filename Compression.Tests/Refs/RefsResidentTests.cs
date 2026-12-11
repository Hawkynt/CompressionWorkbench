#pragma warning disable CS1591
using System.Buffers.Binary;
using FileSystem.Refs;

namespace Compression.Tests.Refs;

/// <summary>
/// A file ReFS 3.14 keeps in its directory row, rewritten in that row
/// (<see cref="RefsInPlaceResident"/>).
/// </summary>
[TestFixture]
public sealed class RefsResidentTests {

  /// <summary>An 8-byte resident record laid out as Windows Server 2025 writes one (record node at 0xA8).</summary>
  private static byte[] Record(byte[] content) {
    var size = content.Length;
    const int node = 0xA8;
    var valueLength = 0x3C + size;
    var rowSize = (0x20 + valueLength + 7) & ~7;
    var dataEnd = 0x28 + rowSize;
    var indexStart = dataEnd + 4;
    var value = new byte[node + indexStart + 4];
    BinaryPrimitives.WriteUInt32LittleEndian(value, node);
    BinaryPrimitives.WriteUInt64LittleEndian(value.AsSpan(0x58), (ulong)size);
    BinaryPrimitives.WriteUInt64LittleEndian(value.AsSpan(0x60), (ulong)size);
    BinaryPrimitives.WriteUInt32LittleEndian(value.AsSpan(node), 0x28);
    BinaryPrimitives.WriteUInt32LittleEndian(value.AsSpan(node + 4), (uint)dataEnd);
    BinaryPrimitives.WriteUInt32LittleEndian(value.AsSpan(node + 8), 4);
    BinaryPrimitives.WriteUInt32LittleEndian(value.AsSpan(node + 12), 0x200);
    BinaryPrimitives.WriteUInt32LittleEndian(value.AsSpan(node + 16), (uint)indexStart);
    BinaryPrimitives.WriteUInt32LittleEndian(value.AsSpan(node + 20), 1);
    BinaryPrimitives.WriteUInt32LittleEndian(value.AsSpan(node + 0x20), (uint)(indexStart + 4));
    var row = node + 0x28;
    BinaryPrimitives.WriteUInt32LittleEndian(value.AsSpan(row), (uint)rowSize);
    BinaryPrimitives.WriteUInt16LittleEndian(value.AsSpan(row + 4), 0x10);
    BinaryPrimitives.WriteUInt16LittleEndian(value.AsSpan(row + 6), 0x10);
    BinaryPrimitives.WriteUInt16LittleEndian(value.AsSpan(row + 10), 0x20);
    BinaryPrimitives.WriteUInt16LittleEndian(value.AsSpan(row + 12), (ushort)valueLength);
    BinaryPrimitives.WriteUInt32LittleEndian(value.AsSpan(row + 0x10), (uint)valueLength);
    BinaryPrimitives.WriteUInt32LittleEndian(value.AsSpan(row + 0x18), 0x80000001);
    value[row + 0x1C] = 0x80;
    var header = row + 0x24;
    BinaryPrimitives.WriteUInt32LittleEndian(value.AsSpan(header), (uint)(0x30 + size));
    BinaryPrimitives.WriteUInt32LittleEndian(value.AsSpan(header + 4), 0x0C);
    BinaryPrimitives.WriteUInt32LittleEndian(value.AsSpan(header + 8), 0x30);
    foreach (var at in new[] { 0x14, 0x1C, 0x24, 0x2C }) BinaryPrimitives.WriteUInt64LittleEndian(value.AsSpan(header + at), (ulong)size);
    BinaryPrimitives.WriteUInt32LittleEndian(value.AsSpan(header + 0x34), 2);
    content.CopyTo(value, header + 0x38);
    BinaryPrimitives.WriteUInt32LittleEndian(value.AsSpan(node + indexStart), 0xFFFF0028);
    return value;
  }

  [TestCase(1)]
  [TestCase(7)]
  [TestCase(8)]
  [TestCase(9)]
  [TestCase(1500)]
  public void GivenAResidentRecord_WhenRewritten_ThenItIsTheRecordOfTheNewContent(int length) {
    var content = Enumerable.Range(0, length).Select(static i => (byte)(i * 13 + 5)).ToArray();
    var rewritten = RefsInPlaceResident.Rewrite(Record("file 21\n"u8.ToArray()), content, 0);
    Assert.That(rewritten, Is.EqualTo(Record(content)));
  }

  [Test]
  public void GivenARecordOfAnotherShape_WhenRewritten_ThenItIsRefused() {
    var record = Record("abc"u8.ToArray());
    record[0x58] ^= 1;
    Assert.That(RefsInPlaceResident.Rewrite(record, [1, 2], 0), Is.Null, "size fields that disagree");
    Assert.That(RefsInPlaceResident.Rewrite(new byte[0x100], [1], 0), Is.Null, "no node");
  }

  /// <summary>
  /// The row Windows Server 2025 wrote for "many/f021.txt" grown to 1 500 bytes, compared with
  /// our rewrite of the row it started from: equal but for the times. Gated on
  /// CWB_REFS_RESIDENT_CAPTURE (a directory holding base.refs and win-grow-resident.refs from
  /// tools/foreign-os-oracles op grow-resident).
  /// </summary>
  [Test, Category("ExternalFsInterop")]
  public void GivenWindowsGrewAResidentFile_WhenWeRewriteTheOriginalRow_ThenOnlyTheTimesDiffer() {
    var dir = Environment.GetEnvironmentVariable("CWB_REFS_RESIDENT_CAPTURE");
    if (string.IsNullOrEmpty(dir) || !File.Exists(Path.Combine(dir, "win-grow-resident.refs")))
      Assert.Ignore("CWB_REFS_RESIDENT_CAPTURE is not set");
    byte[] Row(string image) {
      using var stream = File.OpenRead(Path.Combine(dir, image));
      var metadata = RefsMetadataReader.Open(stream);
      return RefsDirectoryTree.Open(metadata, RefsInPlaceRename.ResolveDirectoryRoot(metadata, "many")).Rows
        .Single(static r => r.Key.Length > 4 && System.Text.Encoding.Unicode.GetString(r.Key, 4, r.Key.Length - 4) == "f021.txt").Value;
    }
    var before = Row("base.refs");
    var windows = Row("win-grow-resident.refs");
    var content = windows.AsSpan(0xA8 + 0x28 + 0x24 + 0x38, 1500).ToArray();
    var ours = RefsInPlaceResident.Rewrite(before, content, 0)!;
    Assert.That(ours, Is.Not.Null);
    for (var at = 0x30; at < 0x48; ++at) ours[at] = windows[at];
    Assert.That(ours, Is.EqualTo(windows));
  }
}
