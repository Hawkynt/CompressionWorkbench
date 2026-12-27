# LVM2 reference vectors

Physical volumes written by lvm2 2.03.44 on Linux 7.3.11 in QEMU, and the SHA-256 of every logical
volume as that kernel's device-mapper showed it.

| File | Size | Group |
|---|---:|---|
| `one.img.gz` | 8 MiB | `vgone`: `root` (ext4), `gap` (two pieces), `my-data`; metadata text that wraps around its area |
| `many1.img.gz` … `many5.img.gz` | 16 MiB each | `vgmany`: linear over two disks, striped, mirror, every RAID type, zero, error |
| `thin.img.gz` | 40 MiB | `vgthin`: snapshot, thin pool with a thin volume, its snapshot and one over an external origin |
| `sha256.txt` | | `group/volume size sha256` (`vgmany/broken` has no content: every read fails) |

In `r1f` and `r5f` one image was made to fail and the volume written again, so that image still
holds the old sectors and its array marks it as failed.

`guest-init.sh` is the guest's `/init`; `make-initrd.sh guest-init.sh initrd` packs it with the
host's lvm2 and kernel modules, `run-guest.sh initrd one.img many1.img … many5.img thin.img` boots it
on empty files of the sizes above. UUIDs and times differ from run to run; the volumes' contents do not,
except for the filesystem in `root`.
