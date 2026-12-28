# Android sparse images

Made by AOSP's `img2simg`, `ext2simg` and `simg2img` (Arch Linux package `android-tools` 37.0.1-3) with `make.sh`, which
prints the SHA-256 of every image. `AndroidSparseTests` builds the same raw images and holds the hashes; only what it
cannot build is stored here.

| File | What it shows |
| --- | --- |
| `ext4.simg.gz` | `ext2simg -c` on an ext4 volume: RAW and DONT_CARE chunks and a CRC32 chunk; the test holds the hash of `simg2img`'s output |

`mkfs.ext4` stores the time, so a rebuilt `ext4.simg` has other hashes than the one here.
