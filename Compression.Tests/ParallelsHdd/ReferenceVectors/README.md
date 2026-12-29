# Parallels expandable images

Made by `qemu-img` 11.2.0 from the raw disk `ParallelsReferenceTests.GuestDisk` builds; the test compares with it.

| File | Made with | What it shows |
| --- | --- | --- |
| `qemu-ext.hds.gz` | `qemu-img convert -f raw -O parallels -o cluster_size=65536 guest.raw qemu-ext.hds`, then `gzip -9n` | `WithouFreSpacExt`: 17 clusters, 3 of them in use, a last cluster that is only partly inside the disk |

`qemu-img` writes no `WithoutFreeSpace` images; the test turns the image into one (signature, block table in sectors).

What `qemu-img check` (exit code 0 or not) said about changed copies, and what `test` says:

| Change | `qemu-img check` | `test` |
| --- | --- | --- |
| as `WithoutFreeSpace`; the same with rubbish in the high half of the disk size, or with a data start of zero | sound | sound |
| cut inside the last cluster, before it, or inside the block table | damaged | damaged |
| two clusters at the same place | damaged | damaged |
| a cluster far past the end of the file, or in front of the data area | damaged | damaged |
| a data start of zero or of 5 in a `WithouFreSpacExt` image | damaged | damaged |
| a cluster size of zero, a block table too small for the disk | refused | damaged |
| version 3 | refused | not supported |
| the "in use" mark, left by a program that did not close the image | damaged | sound, `left_open=1` in `metadata.ini`; the guest disk reads the same |
