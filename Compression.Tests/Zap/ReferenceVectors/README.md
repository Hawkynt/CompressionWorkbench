# ZAP reference vectors

Archives written by ZAP 1.41 (GREMLIN of MAYHEM, 1990; Aminet `util/arc/zap-1.41.lzh`, SHA-256
`edd9af7ad025968ea275f00b9192b5c707bc52f591faa1efc75d3273e64e703d`) on FS-UAE 3.1.66 (A1200, built-in
AROS ROM), with the crunch depth and banner name typed at its prompts. All content is ours.

| File | Floppy in DF0: | Depth | Banner |
| --- | --- | --- | --- |
| `depth2.zap` | `cwbtest.adf`, the X-Mash test floppy (SHA-256 `59c11eab…`, files in `XMashTests.TestFloppyFiles()`) | 2 | none |
| `dense-banner.zap` | `ZapTests.DenseFloppy()` (SHA-256 `c97af346…`, not a volume) | 0 | `CWB test banner\nsecond line\n` |

`ZAP W` of `dense-banner.zap` onto an empty floppy rebuilt `DenseFloppy()` byte for byte, as did
`ZAP W` of the archive our `ZapWriter` makes from the same floppy and banner (its SHA-256 is pinned in
`ZapTests`; setting `CWB_ZAP_WRITE_OUT` to a path makes that test write it there for a new check).
`docs/ZAP-ON-DISK.md` describes the format.
