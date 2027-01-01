#pragma warning disable CS1591
using Compression.Registry;

namespace FileSystem.Nilfs2;

/// <summary>
/// Changes single files of a NILFS2 volume, of this library or of Linux, by adding a checkpoint to
/// its log as the Linux driver does. What the log held before stays where it is, so earlier
/// checkpoints and snapshots can still be mounted. Only when no free segment is left the volume grows.
/// </summary>
public static class Nilfs2InPlaceModifier {
  /// <summary>Stores files and folders, and makes the folders that are missing. A file that is there already is replaced.</summary>
  /// <exception cref="NotSupportedException">The volume is damaged or was not unmounted.</exception>
  /// <exception cref="IOException">The volume has no room and cannot grow.</exception>
  public static void Add(Stream image, IReadOnlyList<ArchiveInputInfo> inputs) {
    ArgumentNullException.ThrowIfNull(image);
    ArgumentNullException.ThrowIfNull(inputs);
    Edit(image, editor => {
      foreach (var input in inputs) AddInput(editor, input);
    });
  }

  internal static void AddInput(Nilfs2Editor editor, ArchiveInputInfo input) {
    if (input.IsDirectory) editor.AddFolder(input.ArchiveName);
    else if (input.InMemoryContent is { } bytes) editor.Add(input.ArchiveName, bytes.LongLength, () => new MemoryStream(bytes, writable: false));
    else editor.Add(input.ArchiveName, new FileInfo(input.FullPath).Length, () => File.OpenRead(input.FullPath));
  }

  /// <summary>Gives a file other content. It keeps its inode, and with it its other names.</summary>
  /// <exception cref="FileNotFoundException">There is no such file.</exception>
  public static void Replace(Stream image, string name, byte[] newData) {
    ArgumentNullException.ThrowIfNull(image);
    ArgumentNullException.ThrowIfNull(name);
    ArgumentNullException.ThrowIfNull(newData);
    Edit(image, editor => {
      if (!editor.Replace(name, newData)) throw new FileNotFoundException($"NILFS2: there is no file '{name}'.");
    });
  }

  /// <summary>Takes names away, and a file with its last one. A folder goes with all it holds; names that are not there are passed over.</summary>
  public static void Remove(Stream image, string[] entryNames) {
    ArgumentNullException.ThrowIfNull(image);
    ArgumentNullException.ThrowIfNull(entryNames);
    Edit(image, editor => {
      foreach (var name in entryNames)
        if (!string.IsNullOrEmpty(name)) editor.Remove(name);
    });
  }

  private static void Edit(Stream image, Action<Nilfs2Editor> change) {
    if (!image.CanRead || !image.CanWrite || !image.CanSeek) throw new ArgumentException("NILFS2: changing a volume needs a stream that can be read, written and sought.", nameof(image));
    using (var reader = new Nilfs2Reader(image)) {
      if (reader.FindEditObstacle() is { } obstacle) throw new NotSupportedException($"NILFS2: the volume was left unchanged: {obstacle}.");
      if (!reader.HasOwnDirectory) {
        var editor = new Nilfs2Editor(reader.Volume!, (ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        change(editor);
        editor.Commit(image);
        return;
      }
    }

    // Before 2027 this library kept its changes outside the log. Such a volume is written anew once, as a driver would have it.
    using var converted = RebuildVerb.CreateScratchStream();
    Nilfs2Writer.Rebuild(image, converted, image.Length);
    Edit(converted, change);
    converted.Position = 0;
    image.Position = 0;
    converted.CopyTo(image);
    image.SetLength(converted.Length);
    image.Flush();
  }
}
