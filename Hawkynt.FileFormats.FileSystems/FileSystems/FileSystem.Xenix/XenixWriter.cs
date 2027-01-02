#pragma warning disable CS1591
using FileSystem.SysV;

namespace FileSystem.Xenix;

/// <summary>
/// Writes a new Xenix volume with blocks of 1024 bytes, laid out as in <c>docs/SYSV-ON-DISK.md</c>.
/// </summary>
/// <remarks>
/// Names have at most 14 bytes in UTF-8 and are cut to that. Files may be as long as three levels
/// of pointers reach, and a volume holds up to 65,534 files and folders.
/// </remarks>
public sealed class XenixWriter : IDisposable {
  private readonly Stream _output;
  private readonly bool _leaveOpen;
  private readonly List<(string Path, byte[] Data)> _files = [];
  private bool _finished;

  public XenixWriter(Stream output, bool leaveOpen = false) {
    ArgumentNullException.ThrowIfNull(output);
    (this._output, this._leaveOpen) = (output, leaveOpen);
  }

  /// <summary>Whether blocks of zeros are left out. A pointer of 0 stands for one.</summary>
  public bool MakeSparse { get; set; }

  /// <summary>Whether files of the same content are stored once, under several names.</summary>
  public bool DeduplicateWithLinks { get; set; }

  /// <summary>Adds a file. The folders in its path are made as needed.</summary>
  public void AddFile(string path, byte[] data) {
    ArgumentNullException.ThrowIfNull(path);
    ArgumentNullException.ThrowIfNull(data);
    this._files.Add((path, data));
  }

  /// <summary>Writes the volume.</summary>
  /// <exception cref="InvalidOperationException">Two files have the same name, or there are too many.</exception>
  public void Finish() {
    if (this._finished) return;
    this._finished = true;
    var writer = new S5Writer(S5Layout.Xenix) { MakeSparse = this.MakeSparse, DeduplicateWithLinks = this.DeduplicateWithLinks };
    foreach (var (path, data) in this._files) writer.AddFile(path, data);
    writer.WriteTo(this._output);
    this._output.Flush();
  }

  public void Dispose() {
    if (!this._leaveOpen) this._output.Dispose();
  }
}
