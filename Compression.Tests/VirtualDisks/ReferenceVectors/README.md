# VDI, VHD and VHDX images for the damage tests

Made by `qemu-img` 11.2.0 from an 8 MiB FAT12 volume (`mkfs.vfat --invariant -F 12`, filled with `mcopy`), then `gzip -9n`.
It holds `A.BIN` (3,000 bytes), `PAD.BIN` (5 MiB of `x`) and `Z.BIN` (3,000 bytes), so `A.BIN` and `Z.BIN` lie in different blocks.
The bytes of `A.BIN` and `Z.BIN` are those of `CutVirtualDiskTests.Pattern`.

| File | Made with |
| --- | --- |
| `dynamic.vdi.gz` | `qemu-img convert -f raw -O vdi guest.raw` |
| `mbr.vdi.gz` | the same, with the volume in an MBR partition that starts at 1 MiB |
| `dynamic.vhd.gz` | `qemu-img convert -f raw -O vpc guest.raw` |
| `fixed.vhd.gz` | `qemu-img convert -f raw -O vpc -o subformat=fixed,force_size=on guest.raw` |
| `dynamic.vhdx.gz` | `qemu-img convert -f raw -O vhdx -o block_size=1M guest.raw` |

What `7z t` and `qemu-img check` (VHD: `qemu-img info`) said about changed copies, and what `test` says:

| Change | `7z t` | `qemu-img` | `test` |
| --- | --- | --- | --- |
| none; 700 zero bytes added at the end | sound | sound | sound |
| cut to 5, 20, 40, 55, 65, 75, 85, 92 or 97 % of its length | damaged | damaged, VDI: sound | damaged |
| VDI: 1 to 100,000 bytes cut off | damaged | sound | damaged |
| VHDX: 1 byte cut off | damaged | sound | damaged |
| VHDX: 512 to 100,000 bytes cut off | damaged | damaged | damaged |
| VHD: 1 or 512 bytes cut off, only the footer that repeats the first sector | damaged | sound | sound, the guest disk is whole |
| VHD: 513 bytes cut off, one of them guest data | damaged | sound | damaged |
| VHD: 4,096 or 100,000 bytes cut off | damaged | damaged | damaged |

`qemu-img check` does not compare the blocks of a VDI with the length of the file.
