# QED images

Made by `qemu-img` and `qemu-io` 11.2.0 from the raw disk `QedReferenceTests.GuestDisk` builds; the test compares with it.

| File | Made with | What it shows |
| --- | --- | --- |
| `qemu.qed.gz` | `qemu-img convert -f raw -O qed -o cluster_size=4096,table_size=2 guest.raw qemu.qed`, then `qemu-io -f qed -c 'write -z 40960 4096' qemu.qed` and `gzip -9n` | two L2 tables, 3 clusters with data, one "zero" cluster, a last cluster that is only partly inside the disk |

`qemu-img` 11.2.0 also makes images with `table_size=1`, but cannot open them ("QED table offset is
invalid"). The specification allows that size, so we read them.

What `qemu-img check` said about changed copies (exit code 1: refused, 2: damaged, 3: only unused clusters), and what `test` says:

| Change | `qemu-img check` | `test` |
| --- | --- | --- |
| "need check" bit, unknown compatible or self-resetting features, part of a cluster behind the end | sound | sound |
| an unused cluster, or a header size of zero | unused clusters | sound |
| a backing file without a name | sound, reads as if there were none | sound |
| cut anywhere behind the L1 table | damaged | damaged |
| a cluster or L2 table past the end, in the header, off its boundary, or at the place of another one, also behind the end of the disk | damaged | damaged |
| cut inside the header or L1 table; an impossible cluster, table, header or disk size; an L1 table in a wrong place; a backing file name outside the header | refused | damaged |
| an unknown feature | refused | not supported |
| a backing file | sound, reads both | not supported: only the changes are in the file |
