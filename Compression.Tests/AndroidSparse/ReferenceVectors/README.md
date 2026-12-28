# Android sparse images

Made by AOSP's `img2simg`, `ext2simg` and `simg2img` (Arch Linux package `android-tools` 37.0.1-3) with `make.sh`, which
prints the SHA-256 of every image. `AndroidSparseTests` builds the same raw images and holds the hashes; only what it
cannot build is stored here.

| File | What it shows |
| --- | --- |
| `ext4.simg.gz` | `ext2simg -c` on an ext4 volume: RAW and DONT_CARE chunks and a CRC32 chunk; the test holds the hash of `simg2img`'s output |
| `fills.simg.gz` | RAW, FILL and DONT_CARE chunks and a CRC32 chunk, written with `fills.cpp` by libsparse's own writer (`main` as of 2026-12-28) |

`mkfs.ext4` stores the time, so a rebuilt `ext4.simg` has other hashes than the one here.

`fills.cpp` was built with two small stand-ins for the libbase headers libsparse includes (string formatting, mapping a
file); the code that writes the image and its CRC is unchanged.

`lpmake -i` reads its input with libsparse's CRC check on, `simg2img` with it off. What `lpmake` said about `fills.simg`:

| CRC in the file | Rule | `lpmake` |
| --- | --- | --- |
| `af2d5aa3` | as written: one block per FILL chunk, holes left out | refused |
| `7f318035` | whole fills, holes left out | refused |
| `885f6181` | whole fills, holes as zeros | accepted |
| `885f6180` | a wrong value | refused |

It refuses the undamaged `ext4.simg` too.

What `simg2img` said about damaged copies (exit code 0 or 1):

| Image | `simg2img` |
| --- | --- |
| `ext4.simg`, `fills.simg` cut to 10, 28, 34 or 5000 bytes, or by 16, 4 or 1 bytes at the end | refused |
| `fills.simg` with 2 blocks more or 1 block fewer in its header | refused |
| `fills.simg` with major version 2 | refused |
| `fills.simg` with one chunk fewer in its header (leaves out the CRC32 chunk), or with bytes after its end | accepted |
