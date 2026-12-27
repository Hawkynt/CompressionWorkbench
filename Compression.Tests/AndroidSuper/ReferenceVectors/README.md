# Android super images

Made by AOSP's `lpmake` and `lpadd` (Arch Linux package `android-tools` 37.0.1-3) with `make.sh`, then
gzip-compressed. The script prints the SHA-256 of every image and of every partition put into them;
`AndroidSuperTests` holds the ones it compares with.

| File | What it shows |
| --- | --- |
| `basic.img.gz` | groups, an empty partition, attributes, computed device size |
| `room.img.gz` | three partitions on 8 MiB; the starting point of the next two |
| `replaced.img.gz` | `lpadd --replace`: a partition in two extents |
| `added.img.gz` | `lpadd`: one more partition |
| `virtualab.img.gz` | version 10.2 header with the virtual A/B flag, three slots |
| `empty.img.gz` | `super_empty.img`: metadata only |
| `super_system.img.gz`, `super_vendor.img.gz` | a set over two block devices; `tail` spans both |

`tail` has no contents of its own. `lpunpack -i super_vendor.img super_system.img` gives the hash the test expects.
