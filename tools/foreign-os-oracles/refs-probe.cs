#:project ../../Hawkynt.FileFormats.FileSystems/Hawkynt.FileFormats.FileSystems.csproj
#:project ../../Compression.Registry/Compression.Registry.csproj
#:property TreatWarningsAsErrors=false
#:property GenerateDocumentationFile=false
#:property PublishAot=false
#:property JsonSerializerIsReflectionEnabledByDefault=true

// Drives the ReFS reader and offline editor against volumes Windows formatted, for the
// oracle-capture workflow (Windows itself then mounts what this writes and hashes it).
//
//   refs-probe gen <dir>                       deterministic file set to copy onto the volume
//   refs-probe pattern <seed> <length> <out>   the bytes an edit writes, for Windows to write too
//   refs-probe read <image.refs> <out.json>    what our reader lists and extracts (path, size, sha256)
//   refs-probe mutate <image.refs> <op> <out.refs> <result.json>
//        op: rename | rename-long | rename-unicode | replace-same | replace-grow | replace-shrink | replace-grow-small | add | add-dir | remove | remove-small
//            | add-many | add-dir-many | rename-many | replace-many | add-many-split | add-dir1-grow | clone | defrag
//            | remove-leaf | remove-1m | grow-remove | grow-resident | shrink-resident | grow-sizes (capture only: always refused)
//        op, a new volume over the whole image: create | create-plain | create-files | create-file1 | create-fit | create-integrity
//            | create-64k | create-64k-integrity
//
// Every result is JSON so the PowerShell side can compare it with Get-FileHash.

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Compression.Registry;
using FileSystem.Refs;

return args switch {
  ["gen", var dir] => Gen(dir),
  ["pattern", var seed, var length, var output] => WritePattern(int.Parse(seed), int.Parse(length), output),
  ["patterns", var seed, var length, var count, var format] => WritePatterns(int.Parse(seed), int.Parse(length), int.Parse(count), format),
  ["read", var image, var output] => Read(image, output),
  ["mutate", var image, var op, var output, var result] => Mutate(image, op, output, result),
  _ => Usage(),
};

static int Usage() {
  Console.Error.WriteLine("usage: refs-probe gen <dir> | read <image> <out.json> | mutate <image> <op> <out.refs> <result.json>");
  return 2;
}

// Two files compared in 4 MiB chunks: images over 2 GiB do not fit one array.
static bool SameContents(string a, string b) {
  using var fa = File.OpenRead(a);
  using var fb = File.OpenRead(b);
  if (fa.Length != fb.Length) return false;
  var ba = new byte[4 << 20];
  var bb = new byte[4 << 20];
  while (true) {
    var na = fa.ReadAtLeast(ba, ba.Length, throwOnEndOfStream: false);
    var nb = fb.ReadAtLeast(bb, bb.Length, throwOnEndOfStream: false);
    if (na != nb || !ba.AsSpan(0, na).SequenceEqual(bb.AsSpan(0, nb))) return false;
    if (na == 0) return true;
  }
}

static byte[] Pattern(int length, int seed) {
  var bytes = new byte[length];
  var x = (uint)(seed * 2654435761u + 12345u);
  for (var i = 0; i < length; i++) {
    x ^= x << 13; x ^= x >> 17; x ^= x << 5;
    bytes[i] = (byte)x;
  }
  return bytes;
}

static int WritePattern(int seed, int length, string output) {
  File.WriteAllBytes(output, Pattern(length, seed));
  return 0;
}

// count files: file i (named by format) holds Pattern(length + i, seed + i).
static int WritePatterns(int seed, int length, int count, string format) {
  for (var i = 0; i < count; ++i) File.WriteAllBytes(string.Format(format, i), Pattern(length + i, seed + i));
  return 0;
}

static int Gen(string dir) {
  void Put(string path, byte[] data) {
    var full = Path.Combine(dir, path.Replace('/', Path.DirectorySeparatorChar));
    Directory.CreateDirectory(Path.GetDirectoryName(full)!);
    File.WriteAllBytes(full, data);
  }
  Put("small.txt", "Hello ReFS\n"u8.ToArray());
  Put("empty.txt", []);
  Put("dir1/nested/deep.txt", "a file two directories down\n"u8.ToArray());
  Put("data-1m.bin", Pattern(1 << 20, 1));
  Put("rename-me.txt", "rename me\n"u8.ToArray());
  Put("replace-me.bin", Pattern(65536, 3));
  Put("remove-me.bin", Pattern(16384, 4));
  Put("clone-source.bin", Pattern(262144, 5));
  Put("clone-destination.bin", Pattern(262144, 6));
  for (var i = 0; i < 200; i++) Put($"many/f{i:D3}.txt", Encoding.ASCII.GetBytes($"file {i}\n"));
  return 0;
}

static string Sha256(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));

static int Read(string image, string output) {
  var descriptor = new RefsFormatDescriptor();
  var tmp = Path.Combine(Path.GetTempPath(), "refs-probe-" + Guid.NewGuid().ToString("N"));
  Directory.CreateDirectory(tmp);
  var files = new List<object>();
  string? error = null;
  try {
    using var stream = File.OpenRead(image);
    var entries = descriptor.List(stream, null);
    stream.Position = 0;
    descriptor.Extract(stream, tmp, null, null);
    foreach (var entry in entries.Where(static e => !e.IsDirectory)) {
      var path = Path.Combine(tmp, entry.Name.Replace('/', Path.DirectorySeparatorChar));
      files.Add(new { path = entry.Name, size = entry.OriginalSize, sha256 = File.Exists(path) ? Sha256(File.ReadAllBytes(path)) : null, method = entry.Method });
    }
  } catch (Exception e) {
    error = e.GetType().Name + ": " + e.Message;
  } finally {
    try { Directory.Delete(tmp, true); } catch { /* best effort */ }
  }
  File.WriteAllText(output, JsonSerializer.Serialize(new { error, files }, new JsonSerializerOptions { WriteIndented = true }));
  return 0;
}

static int Mutate(string image, string op, string output, string resultPath) {
  File.Copy(image, output, overwrite: true);
  var descriptor = new RefsFormatDescriptor();
  string outcome;
  object? expectation = null;
  try {
    using var stream = File.Open(output, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    switch (op) {
      case "rename":
        descriptor.Rename(stream, "rename-me.txt", "renamed.txt");
        expectation = new { renamed = new[] { "rename-me.txt", "renamed.txt" } };
        break;
      case "replace-same": {
        var data = Pattern(65536, 30);
        descriptor.Add(stream, [ArchiveInputInfo.InMemory("replace-me.bin", data)]);
        expectation = new { replaced = "replace-me.bin", size = data.Length, sha256 = Sha256(data) };
        break;
      }
      case "replace-grow": {
        var data = Pattern(300000, 31);
        descriptor.Add(stream, [ArchiveInputInfo.InMemory("replace-me.bin", data)]);
        expectation = new { replaced = "replace-me.bin", size = data.Length, sha256 = Sha256(data) };
        break;
      }
      case "rename-unicode":
        descriptor.Rename(stream, "rename-me.txt", "Gr\u00FC\u00DFe-\u03A9\u03BC\u03AD\u03B3\u03B1-\u65E5\u672C.txt");
        expectation = new { renamed = new[] { "rename-me.txt", "Gr\u00FC\u00DFe-\u03A9\u03BC\u03AD\u03B3\u03B1-\u65E5\u672C.txt" } };
        break;
      case "rename-long":
        descriptor.Rename(stream, "small.txt", "a-much-longer-name-for-the-small-file.txt");
        expectation = new { renamed = new[] { "small.txt", "a-much-longer-name-for-the-small-file.txt" } };
        break;
      case "replace-shrink": {
        var data = Pattern(20000, 32);
        descriptor.Add(stream, [ArchiveInputInfo.InMemory("replace-me.bin", data)]);
        expectation = new { replaced = "replace-me.bin", size = data.Length, sha256 = Sha256(data) };
        break;
      }
      case "replace-grow-small": {
        var data = Pattern(70000, 33);
        descriptor.Add(stream, [ArchiveInputInfo.InMemory("replace-me.bin", data)]);
        expectation = new { replaced = "replace-me.bin", size = data.Length, sha256 = Sha256(data) };
        break;
      }
      case "add": {
        var data = Pattern(30000, 34);
        descriptor.Add(stream, [ArchiveInputInfo.InMemory("added.bin", data)]);
        expectation = new { added = "added.bin", size = data.Length, sha256 = Sha256(data) };
        break;
      }
      case "add-dir":
        descriptor.Add(stream, [new ArchiveInputInfo("new-folder", "new-folder", true)]);
        expectation = new { added = "new-folder/" };
        break;
      case "add-many": {
        var data = Pattern(30000, 34);
        descriptor.Add(stream, [ArchiveInputInfo.InMemory("many/added.bin", data)]);
        expectation = new { added = "many/added.bin", size = data.Length, sha256 = Sha256(data) };
        break;
      }
      case "add-dir-many":
        descriptor.Add(stream, [new ArchiveInputInfo("many/new-folder", "many/new-folder", true)]);
        expectation = new { added = "many/new-folder/" };
        break;
      case "rename-many":
        descriptor.Rename(stream, "many/f010.txt", "many/f010-renamed.txt");
        expectation = new { renamed = new[] { "many/f010.txt", "many/f010-renamed.txt" } };
        break;
      case "add-many-split": {
        var added = new List<object>();
        for (var i = 0; i < 24; ++i) {
          var data = Pattern(5000 + i, 40 + i);
          var name = $"many/f015-{i:D2}.bin";
          descriptor.Add(stream, [ArchiveInputInfo.InMemory(name, data)]);
          added.Add(new { path = name, size = data.Length, sha256 = Sha256(data) });
        }
        expectation = new { addedMany = added };
        break;
      }
      case "create": {
        // A new volume over the whole partition, from scratch; then a directory made in it.
        var length = stream.Length;
        stream.SetLength(0);
        RefsVolumeFormatter.Format(stream, new RefsFormatOptions(Math.Min(length, RefsVolumeFormatter.Geometry), "CWB"));
        if (stream.Length < length) stream.SetLength(length);
        descriptor.Add(stream, [new ArchiveInputInfo("new-folder", "new-folder", true)]);
        expectation = new { fresh = true, added = "new-folder/" };
        break;
      }
      case "create-files": {
        // The archive writer: a new volume holding nested directories and files, created
        // into the partition (shorter than it; the partition's tail is left as it was).
        var length = stream.Length;
        var inputs = new List<ArchiveInputInfo>();
        var added = new List<object>();
        string[] names = ["top.txt", "a/side.bin", "a/b/c/deep.bin", "a/b/second.bin", "x/y.bin"];
        for (var i = 0; i < names.Length; ++i) {
          var data = Pattern(i == 2 ? 200000 : 3000 + 977 * i, 60 + i);
          inputs.Add(ArchiveInputInfo.InMemory(names[i], data));
          added.Add(new { path = names[i], size = data.Length, sha256 = Sha256(data) });
        }
        inputs.Add(new ArchiveInputInfo("empty-dir", "empty-dir", true));
        stream.SetLength(0);
        descriptor.Create(stream, inputs, new FormatCreateOptions());
        if (stream.Length < length) stream.SetLength(length);
        expectation = new { fresh = true, addedMany = added };
        break;
      }
      case "create-integrity" or "create-64k" or "create-64k-integrity" or "create-fit": {
        // A new volume (integrity streams, 64 KiB clusters as named; create-fit: the largest
        // layout the partition holds), then directories and files made in it.
        var length = stream.Length;
        var bytes = op == "create-fit" ? RefsVolumeFormatter.Geometries.Where(g => g <= length).Max() : RefsVolumeFormatter.Geometry;
        stream.SetLength(0);
        RefsVolumeFormatter.Format(stream, new RefsFormatOptions(bytes, "CWB",
          IntegrityStreams: op.EndsWith("integrity", StringComparison.Ordinal), ClusterSize: op.Contains("64k", StringComparison.Ordinal) ? 65536 : 4096));
        var added = new List<object>();
        foreach (var dir in new[] { "a", "a/b" }) descriptor.Add(stream, [new ArchiveInputInfo(dir, dir, true)]);
        string[] names = ["top.txt", "a/side.bin", "a/b/deep.bin"];
        for (var i = 0; i < names.Length; ++i) {
          // The deep file's checksums outgrow a 3.7 integrity record's leaf (a page of extents).
          var data = Pattern(i == 2 ? 400000 : 5000 + 977 * i, 70 + i);
          descriptor.Add(stream, [ArchiveInputInfo.InMemory(names[i], data)]);
          added.Add(new { path = names[i], size = data.Length, sha256 = Sha256(data) });
        }
        if (stream.Length < length) stream.SetLength(length);
        expectation = new { fresh = true, addedMany = added };
        break;
      }
      case "create-file1": {
        // A new volume and one file in its root.
        var length = stream.Length;
        var data = Pattern(5000, 61);
        stream.SetLength(0);
        descriptor.Create(stream, [ArchiveInputInfo.InMemory("one.bin", data)], new FormatCreateOptions());
        if (stream.Length < length) stream.SetLength(length);
        expectation = new { fresh = true, addedMany = new[] { new { path = "one.bin", size = data.Length, sha256 = Sha256(data) } } };
        break;
      }
      case "create-plain": {
        // A new volume over the whole partition, from scratch, and nothing else.
        var length = stream.Length;
        stream.SetLength(0);
        RefsVolumeFormatter.Format(stream, new RefsFormatOptions(Math.Min(length, RefsVolumeFormatter.Geometry), "CWB"));
        if (stream.Length < length) stream.SetLength(length);
        expectation = new { fresh = true };
        break;
      }
      case "add-dir1-grow": {
        var added = new List<object>();
        for (var i = 0; i < 120; ++i) {
          var data = Pattern(3000 + i, 100 + i);
          var name = $"dir1/grow-{i:D3}.bin";
          descriptor.Add(stream, [ArchiveInputInfo.InMemory(name, data)]);
          added.Add(new { path = name, size = data.Length, sha256 = Sha256(data) });
        }
        expectation = new { addedMany = added };
        break;
      }
      case "shrink-resident": {
        // A 7/8-byte file of "many" replaced with 3 bytes.
        byte[] data = [0x61, 0x62, 0x0A];
        descriptor.Add(stream, [ArchiveInputInfo.InMemory("many/f022.txt", data)]);
        expectation = new { replaced = "many/f022.txt", size = data.Length, sha256 = Sha256(data) };
        break;
      }
      case "grow-sizes":
        // Capture only: what Windows keeps in the row.
        throw new NotSupportedException("capture only");
      case "grow-resident": {
        // An 8-byte file of "many" (kept in its row on ReFS 3.14) grown to 1 500 bytes.
        var data = Pattern(1500, 35);
        descriptor.Add(stream, [ArchiveInputInfo.InMemory("many/f021.txt", data)]);
        expectation = new { replaced = "many/f021.txt", size = data.Length, sha256 = Sha256(data) };
        break;
      }
      case "replace-many": {
        var data = Pattern(70000, 33);
        descriptor.Add(stream, [ArchiveInputInfo.InMemory("many/f020.txt", data)]);
        expectation = new { replaced = "many/f020.txt", size = data.Length, sha256 = Sha256(data) };
        break;
      }
      case "remove-small":
        descriptor.Remove(stream, ["many/f007.txt"]);
        expectation = new { removed = "many/f007.txt" };
        break;
      case "remove-leaf": {
        // f002..f004 fill one leaf of "many" on the 4 KiB volumes: removing them empties it.
        string[] gone = ["many/f002.txt", "many/f003.txt", "many/f004.txt"];
        foreach (var name in gone) descriptor.Remove(stream, [name]);
        expectation = new { removedMany = gone };
        break;
      }
      case "remove-1m":
        // On the 3.7 integrity volume its extents live in a page of their own.
        descriptor.Remove(stream, ["data-1m.bin"]);
        expectation = new { removed = "data-1m.bin" };
        break;
      case "grow-remove":
        // Grown past its record (a page of extents on 3.7 integrity), then removed.
        descriptor.Add(stream, [ArchiveInputInfo.InMemory("replace-me.bin", Pattern(300000, 31))]);
        descriptor.Remove(stream, ["replace-me.bin"]);
        expectation = new { removed = "replace-me.bin" };
        break;
      case "remove":
        descriptor.Remove(stream, ["remove-me.bin"]);
        expectation = new { removed = "remove-me.bin" };
        break;
      case "clone":
        RefsOfflineBlockCloner.CloneWholeFile(stream, "clone-source.bin", "clone-destination.bin");
        expectation = new { cloned = new[] { "clone-source.bin", "clone-destination.bin" } };
        break;
      case "defrag":
        descriptor.Defragment(stream);
        expectation = new { unchanged = true };
        break;
      default:
        throw new ArgumentException("unknown op " + op);
    }
    outcome = "applied";
  } catch (Exception e) {
    outcome = "refused: " + e.GetType().Name + ": " + e.Message;
  }
  var changed = !SameContents(output, image);
  File.WriteAllText(resultPath, JsonSerializer.Serialize(new { op, outcome, changed, expectation }, new JsonSerializerOptions { WriteIndented = true }));
  return 0;
}
