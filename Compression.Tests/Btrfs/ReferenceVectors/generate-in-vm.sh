#!/bin/bash
# Regenerates snapshots.img.gz, raid1.img.gz, raid0.img.gz, log.img.gz, xxhash.img.gz, sha256.img.gz,
# blake2.img.gz and their manifests. Documentation, not a build input. Needs btrfs-progs, xfsprogs, qemu,
# cpio, zstd, python3 and a kernel with btrfs and virtio built in; no root: the kernel runs in a virtual
# machine whose initramfs holds the host's own programs.
#   generate-in-vm.sh <work folder> [kernel]
set -euo pipefail
OUT=$(cd "$(dirname "$0")" && pwd); WORK=$1; KERNEL=${2:-/usr/lib/modules/$(uname -r)/vmlinuz}
mkdir -p "$WORK"; cd "$WORK"; R=root-$$; mkdir -p $R/{bin,proc,sys,dev,mnt,files,usr}; ln -s bin $R/usr/bin
PATH=/usr/bin:/usr/sbin
for p in bash mount umount mkdir ls cat cp rm mv ln dd sync sha256sum sort find stat truncate sleep readlink seq cut \
         mkfs.btrfs btrfs xfs_io fallocate setfattr; do cp -L "$(type -P $p)" $R/bin/; done
ldd $R/bin/* 2>/dev/null | grep -oE '/[^ ]+\.so[^ ]*' | sort -u | while read -r l; do mkdir -p "$R$(dirname "$l")"; cp -L "$l" "$R$l"; done

python3 - $R/files <<'PY'
import random, sys
r = random.Random(7); w = [b'alpha ', b'beta ', b'gamma ', b'delta\n', b'extent ', b'btrfs ']
open(sys.argv[1] + '/words.txt', 'wb').write(b''.join(r.choice(w) for _ in range(40000)))
x = 1; o = bytearray()
for _ in range(100001):
    x = (x * 1103515245 + 12345) & 0x7fffffff; o.append(x >> 16 & 255)
open(sys.argv[1] + '/noise.bin', 'wb').write(o)
PY

cat > $R/init <<'GUEST'
#!/bin/bash
export PATH=/bin; mount -t proc p /proc; mount -t sysfs s /sys; mount -t devtmpfs d /dev 2>/dev/null
manifest() { # one line per entry: SHA-256, "link" or "dir"; size or target; path
  echo "MANIFEST $1"
  (cd /mnt; find . -type f -printf 'f %P\n' -o -type l -printf 'l %P\n' -o -type d -printf 'd %P\n' | sort | while read -r t p; do
    case $t in
      f) echo "$(sha256sum "$p" | cut -d' ' -f1) $(stat -c %s "$p") $p";;
      l) echo "link $(readlink "$p") $p";;
      d) [ -n "$p" ] && echo "dir 0 $p";;
    esac; done)
  echo "END $1"
}
x() { "$@" || echo "GUEST FAILED: $*"; }
tree() { cp /files/* /mnt; mkdir /mnt/folder; for i in $(seq 1 60); do echo $i > /mnt/folder/f$i; done; }

x mkfs.btrfs -q -f -U 11111111-2222-3333-4444-000000000001 /dev/vda; x mount -o compress=zstd /dev/vda /mnt; cd /mnt
mkdir folder folder/deep empty many; cp /files/words.txt folder; echo short > short.txt; : > empty.txt; cp /files/noise.bin .
for i in $(seq 1 400); do echo $i > many/a-rather-long-file-name-number-$i.txt; done
ln noise.bin hard.bin; ln -s folder/words.txt link; ln -s "$(printf 'v%.0s' $(seq 1 1500))" longlink
x btrfs -q subvolume create sub; x btrfs -q subvolume create sub/inner; echo inner > sub/inner/two.txt
cp /files/noise.bin sub/one.bin; mkdir sub/plain; echo three > sub/plain/three.txt; sync
x btrfs -q subvolume snapshot sub snap; x btrfs -q subvolume snapshot -r . rosnap
echo changed > sub/plain/three.txt; echo new > snap/new.txt; rm snap/plain/three.txt
x btrfs -q subvolume create gone; echo gone > gone/x; x btrfs -q subvolume delete gone
cp --reflink=always noise.bin clone.bin; dd if=/files/words.txt of=clone.bin bs=1 count=5000 seek=70000 conv=notrunc 2>/dev/null
x xfs_io -c "fpunch 20000 40000" clone.bin
x fallocate -l 300000 prealloc.bin; dd if=/files/words.txt of=prealloc.bin bs=4096 seek=10 count=3 conv=notrunc 2>/dev/null
echo end | dd of=hole.bin bs=1 seek=3000000 2>/dev/null; truncate -s 5000000 hole.bin
dd if=/files/noise.bin of=folder/words.txt bs=1 seek=50000 count=3000 conv=notrunc 2>/dev/null
setfattr -n user.note -v value short.txt; mv many/a-rather-long-file-name-number-7.txt many/größe.txt
x mv sub/inner folder/moved; sync; cd /; x umount /mnt; x mount -o ro /dev/vda /mnt; manifest snapshots; x umount /mnt

x mkfs.btrfs -q -f -d raid1 -m raid1 /dev/vdb /dev/vdc; x mount /dev/vdb /mnt; tree; manifest small; x umount /mnt
x mkfs.btrfs -q -f -d raid0 -m raid1 /dev/vdd /dev/vde; x mount /dev/vdd /mnt; tree; x umount /mnt
x mkfs.btrfs -q -f /dev/vdf; x mount /dev/vdf /mnt; echo old > /mnt/old.txt; sync
echo logged > /mnt/logged.txt; x xfs_io -c fsync /mnt/logged.txt; dd if=/dev/vdf of=/dev/vdg bs=1M 2>/dev/null; umount /mnt
n=h; for c in xxhash sha256 blake2; do x mkfs.btrfs -q -f --csum $c /dev/vd$n; x mount /dev/vd$n /mnt; tree; x umount /mnt; [ $n = h ] && n=i || n=j; done
echo GUEST DONE; sync; echo o > /proc/sysrq-trigger; sleep 5
GUEST
chmod +x $R/init; (cd $R; find . | cpio -o -H newc --quiet) | zstd -q -3 -f -o init.zst

drives=(); for i in a b c d e f g h i j; do truncate -s 0 $i.img; truncate -s 128M $i.img; drives+=(-drive "file=$i.img,format=raw,if=virtio,cache=unsafe"); done
timeout 100 qemu-system-x86_64 -enable-kvm -cpu host -m 1G -smp 2 -kernel "$KERNEL" -initrd init.zst \
  -append "console=ttyS0 quiet panic=1 rdinit=/init" -nographic -no-reboot "${drives[@]}" </dev/null | tr -d '\r' > boot.log
grep -q "GUEST DONE" boot.log; ! grep "GUEST FAILED\|not found" boot.log

for m in snapshots small; do sed -n "/MANIFEST $m\$/,/^END $m\$/p" boot.log | sed '1d;$d' > "$OUT/$m.manifest"; done
for p in a:snapshots b:raid1 d:raid0 g:log h:xxhash i:sha256 j:blake2; do
  btrfs check --readonly ${p%%:*}.img > ${p#*:}.check 2>&1 || { echo "btrfs check refuses ${p#*:}"; exit 1; }
  gzip -9 -n -c ${p%%:*}.img > "$OUT/${p#*:}.img.gz" &
done; wait
