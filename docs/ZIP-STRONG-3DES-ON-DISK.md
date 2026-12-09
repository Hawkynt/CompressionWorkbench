# ZIP strong encryption with 3DES (password) on disk

PKWARE's Strong Encryption Specification (APPNOTE.TXT §7) covers several ciphers. 7-Zip reads
only the AES variants, so it cannot check 3DES. This page records how the 3DES-168 variant
(algorithm id `0x6603`) behaves in archives PKZIP 14.40 writes. `ZipStrongEncryption` reads and
writes it the same way.

## 📚 Sources

| What | Where |
|---|---|
| Specification | PKWARE APPNOTE.TXT 6.3.x, §7 (Strong Encryption Specification) and the 0x0017 extra field |
| Producer and oracle | PKZIP Server for Windows 14.40.0027 (`pkzipc`, evaluation copy, archive.org `pkz144028w64en`, `pkzs144027w64en.exe`, SHA-256 `19464a9fad0b7b92b15e9054a5b1c9a31825232ae1b594ec8c0e5869fc94e318`), run under wine 9.0 |
| AES path | 7-Zip's `ZipStrong.cpp` (LGPL), already converted; the 3DES path uses the same structure |

`pkzipc -listcryptalgorithms` offers only `AES,128/192/256` and `3DES,168`. It does not offer RC2,
DES or two-key 3DES, so those stay refused: no producer, no check.

## 🧱 What PKZIP writes

`pkzipc -add -cryptalgorithm=3des,168 -passphrase=…` (the passphrase must be at least 8 characters):

| Field | Value |
|---|---|
| version needed | 50 (AES members: 51) |
| general-purpose flags | bit 0 and bit 6 (`0x0841` with UTF-8 names) |
| Decryption Header IV size | 16 (3DES uses the first 8 bytes as its CBC IV; the file key hashes all 16) |
| format / algorithm / bits / flags | 3 / `0x6603` / 168 / 1 (password) |
| encrypted random data | 136 bytes: 128 random bytes plus one PKCS#7 block of 8 |
| validation data | 128 bytes, the last 4 the CRC-32 of the first 124 |
| data | 3DES-CBC, PKCS#7-padded to 8 bytes (a 24-byte member stores 32) |

The keys are derived as for AES (CryptDeriveKey over SHA-1, the 0x36/0x5C extension), cut to 24
bytes. That makes three DES keys: master key from SHA-1(password), file key from
SHA-1(IV ∥ random data).

## ✅ Evidence

- We read PKZIP's archives (stored and deflated members, 3DES-168 and AES-128/256) byte-exact
  against their sources, and refuse a wrong passphrase (`ZipStrong3DesTests`, samples from
  `CWB_PKZIP_SAMPLES`; evaluation output, not committed).
- PKZIP extracts what we write, 3DES-168 and AES-256 (`ZipStrong3DesTests` with
  `CWB_PKZIPC_PREFIX` naming the wine prefix that holds `pkzipc.exe`).
- 7-Zip extracts PKZIP's AES archives made under wine. So wine's CryptoAPI derives these keys
  as Windows does.
