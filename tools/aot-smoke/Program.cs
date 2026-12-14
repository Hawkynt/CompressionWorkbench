using System.Text;
using Compression.Core.Checksums;
using Compression.Core.Deflate;
using FileFormat.Brotli;
using FileFormat.Wav;
using FileSystem.Fat;
using Hawkynt.Algorithms.Hashing;

var failures = 0;
var text = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("The quick brown fox jumps over the lazy dog. ", 200)));

Check("Checksums: CRC-32 of the check string", Crc32.Compute("123456789"u8) == 0xCBF43926);
Check("Checksums: Adler-32 of \"Wikipedia\"", Adler32.Compute("Wikipedia"u8) == 0x11E60398);
Check("Hashing: BLAKE3 of the empty input", Convert.ToHexStringLower(Blake3.Compute([])) == "af1349b9f5f9a1a6a0404dea36dcc9499bcb25c9adc112b7cc9a93cae41f3262");

var deflated = DeflateCompressor.Compress(text);
Check("Core: DEFLATE round trip", deflated.Length < text.Length && DeflateDecompressor.Decompress(deflated).AsSpan().SequenceEqual(text));

var brotli = new BrotliFormatDescriptor();
using (var packed = new MemoryStream()) {
  brotli.Compress(new MemoryStream(text), packed);
  using var unpacked = new MemoryStream();
  brotli.Decompress(new MemoryStream(packed.ToArray()), unpacked);
  Check("Archives: Brotli round trip", packed.Length < text.Length && unpacked.ToArray().AsSpan().SequenceEqual(text));
}

var wav = new byte[44 + 8];
"RIFF"u8.CopyTo(wav);
BitConverter.TryWriteBytes(wav.AsSpan(4), wav.Length - 8);
"WAVEfmt "u8.CopyTo(wav.AsSpan(8));
BitConverter.TryWriteBytes(wav.AsSpan(16), 16);
BitConverter.TryWriteBytes(wav.AsSpan(20), (short)1);
BitConverter.TryWriteBytes(wav.AsSpan(22), (short)2);
BitConverter.TryWriteBytes(wav.AsSpan(24), 8000);
BitConverter.TryWriteBytes(wav.AsSpan(28), 8000 * 4);
BitConverter.TryWriteBytes(wav.AsSpan(32), (short)4);
BitConverter.TryWriteBytes(wav.AsSpan(34), (short)16);
"data"u8.CopyTo(wav.AsSpan(36));
BitConverter.TryWriteBytes(wav.AsSpan(40), 8);
var parsed = new WavReader().Read(wav);
Check("Audio: WAV header", parsed is { NumChannels: 2, SampleRate: 8000, BitsPerSample: 16 });

var fatWriter = new FatWriter();
fatWriter.AddFile("README.TXT", text);
using (var fat = new FatReader(new MemoryStream(fatWriter.Build()))) {
  var entry = fat.Entries.Single(e => e.Name == "README.TXT");
  Check("FileSystems: FAT12 image round trip", fat.Extract(entry).AsSpan().SequenceEqual(text));
}

Console.WriteLine(failures == 0 ? "All package smoke checks passed." : $"{failures} package smoke check(s) failed.");
return failures == 0 ? 0 : 1;

void Check(string name, bool ok) {
  Console.WriteLine($"{(ok ? "ok  " : "FAIL")} {name}");
  if (!ok)
    ++failures;
}
