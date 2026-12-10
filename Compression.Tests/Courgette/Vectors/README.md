# Courgette vectors

`prog.c` (this repository's test program) built twice, `-DVERSION=1` and `-DVERSION=2`, as

| Files | Compiler | Flags |
|---|---|---|
| `pe32.v1.exe`, `pe32.v2.exe` | i686-w64-mingw32-gcc (Ubuntu 24.04) | `-O1 -s -Wl,--dynamicbase -Wl,--enable-reloc-section` |
| `pe64.v1.exe`, `pe64.v2.exe` | x86_64-w64-mingw32-gcc 16.2.0 (WinLibs) | same |
| `elf32.v1`, `elf32.v2` | gcc 13.3 `-m32` | `-O1 -fno-pie -no-pie` |
| `elf32pie.v1`, `elf32pie.v2` | gcc 13.3 `-m32` | `-O1 -fPIE -pie` |

`<kind>.courgette` is `courgette -gen <v1> <v2>` and `<kind>.bsdiff` is
`courgette -genbsdiff <v1> <v2>`, both from the courgette tool built by
[rgov/courgette-build](https://github.com/rgov/courgette-build) release `20190217`
(Chromium `b99b784`, `courgette-linux_1.0.0-20190217+b99b784_amd64.deb`, sha256
`e273b597…46fbd8`). `courgette -apply` reproduced every `v2` from its patch, and
`courgette -supported` named the element kinds: Windows 32 PE, Windows 64 PE, ELF 32 X86.
