# LUKS reference vectors

Volumes `cryptsetup` 2.8.9 formatted, passphrase `cwb reference passphrase`, 1000 PBKDF2
iterations:

| File | Made with |
| --- | --- |
| `serpent-ripemd160.luks.gz` | `luksFormat --type luks1 -c serpent-xts-plain64 -s 256 --hash ripemd160` |
| `twofish-whirlpool.luks.gz` | `luksFormat --type luks1 -c twofish-xts-plain64 -s 256 --hash whirlpool` |
| `camellia-sha512.luks.gz` | `luksFormat --type luks2 --pbkdf pbkdf2 -c camellia-xts-plain64 -s 256 --hash sha512` |

The payload is 8192 bytes, byte *i* being `(i * 31 + (i >> 8) * 7) & 255`. The Linux 7.3.9 kernel
encrypted it (`xts(serpent)`, `xts(twofish)`, `xts(camellia)` through `AF_ALG`) under the volume key
`cryptsetup luksDump --dump-volume-key` printed, one sector at a time with the little-endian
number of its first 512-byte unit as IV. The LUKS1 volumes have 512-byte sectors; cryptsetup gave
the LUKS2 one 4096-byte sectors. The random filler cryptsetup leaves between the first key slot
and the payload was zeroed so that the files compress; `cryptsetup open --test-passphrase` still
accepts all three.

## Sector vectors

The SHA-256 values in `LuksTests.GivenLibgcryptAndKernelOutput_WhenWeEncryptAndDecrypt_ThenBothDirectionsMatch`
are of 8192 bytes (byte *i* = `(i * i + i / 256) & 255`) encrypted from IV sector 0x100000005 on
under the key `(i * 7 + 3) & 255`. libgcrypt 1.12.5 produced every row. The kernel's `AF_ALG`
interface gave the same bytes for the XTS rows; it does not offer the CBC modes there.
