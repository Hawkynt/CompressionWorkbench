#!/bin/bash
# Regenerates the kernel-written volumes of this folder and their manifests, and checks changed copies.
# Documentation, not a build input. Needs util-linux, qemu, cpio, zstd, python3 and a kernel with virtio
# built in and MINIX built in or as a module; no root: the kernel runs in a virtual machine whose
# initramfs holds the host's own programs.
#   generate-in-vm.sh <work folder> make <volume>...     volumes and manifests into <work folder>/img
#   generate-in-vm.sh <work folder> check <image>...     what the kernel reads, before and after writing to it
set -euo pipefail
WORK=$1; JOB=$2; shift 2; KV=$(uname -r); PATH=/usr/bin:/usr/sbin
[ $JOB = check ] && set -- $(realpath "$@")
mkdir -p "$WORK"; cd "$WORK"; mkdir -p img
# An empty volume with blocks of 4 KiB, as MINIX 3 itself makes them; mkfs.minix knows only 1 KiB.
cat > mkfs4k.py <<'PY'
import struct, sys
path, blocks, inodes, size = sys.argv[1], int(sys.argv[2]), 512, 4096
table = inodes * 64 // size; first = 2 + 1 + 1 + table
with open(path, 'r+b') as f:
    f.seek(1024); f.write(struct.pack('<IHHHHHHIIHHHB', inodes, 0, 1, 1, first, 0, 0, 0x7fffffff, blocks, 0x4d5a, 0, size, 0))
    bits = lambda used, count: bytes(sum(1 << b for b in range(8) if i * 8 + b < used or i * 8 + b >= count) for i in range(size))
    f.seek(2 * size); f.write(bits(2, inodes + 1)); f.write(bits(2, blocks - first + 1))
    f.seek(4 * size); f.write(struct.pack('<HHHHIIII10I', 0o40755, 2, 0, 0, 128, 0, 0, 0, first, *[0] * 9))
    f.seek(first * size); f.write(struct.pack('<I60sI60s', 1, b'.', 1, b'..'))
PY
if [ ! -f init.zst ]; then
R=root-$$; mkdir -p $R/{bin,proc,sys,dev,etc,mnt,files,usr,mod}; ln -s bin $R/usr/bin; ln -s /proc/mounts $R/etc/mtab
for p in bash mount umount mkdir ls cat cp rm mv ln dd sync sha256sum sort find stat head tr printf truncate sleep readlink seq cut insmod \
         mkfs.minix mkfifo mknod chown chmod df grep sed dmesg; do cp -L "$(type -P $p)" $R/bin/; done
ldd $R/bin/* 2>/dev/null | grep -oE '/[^ ]+\.so[^ ]*' | sort -u | while read -r l; do mkdir -p "$R$(dirname "$l")"; cp -L "$l" "$R$l"; done
: > $R/mod/order
modprobe -S "$KV" --show-depends minix | awk '$1=="insmod"{print $2}' | while read -r k; do
  b=$(basename "$k" .zst); zstd -q -f -d "$k" -o $R/mod/$b; echo "$b" >> $R/mod/order; done
python3 - $R/files <<'PY'
import random, sys
r = random.Random(7); w = [b'alpha ', b'beta ', b'gamma ', b'delta\n', b'extent ', b'node ']
open(sys.argv[1] + '/words.txt', 'wb').write(b''.join(r.choice(w) for _ in range(20000)))
x = 1; o = bytearray()
for _ in range(100001):
    x = (x * 1103515245 + 12345) & 0x7fffffff; o.append(x >> 16 & 255)
open(sys.argv[1] + '/noise.bin', 'wb').write(o)
PY
cat > $R/init <<'GUEST'
#!/bin/bash
export PATH=/bin; mount -t proc p /proc; mount -t sysfs s /sys; mount -t devtmpfs d /dev 2>/dev/null; ln -s /proc/self/fd /dev/fd; echo
while read -r m; do insmod /mod/$m || echo "GUEST FAILED: insmod $m"; done < /mod/order
read -r line < /proc/cmdline; V=${line##*volume=}; V=${V%% *}
x() { "$@" || echo "GUEST FAILED: $*"; }
manifest() { # one line per entry: SHA-256, "link", "dir" or "node"; size or target; path
  x umount /mnt; x mount -t minix -o ro /dev/vda /mnt; echo "$1"
  (cd /mnt; find . -type f -printf 'f %P\n' -o -type l -printf 'l %P\n' -o -type d -printf 'd %P\n' -o -printf 'n %P\n' | sort | while read -r t p; do
    case $t in
      f) echo "$(sha256sum "$p" | cut -d' ' -f1) $(stat -c %s "$p") $p";;
      l) echo "link $(readlink "$p") $p";;
      d) [ -n "$p" ] && echo "dir 0 $p";;
      n) echo "node 0 $p";;
    esac; done)
  echo "END"; x umount /mnt
}
tree() { # <files in a folder> <pieces> <block size>; no name is longer than 14 bytes
  cd /mnt; mkdir folder folder/deep empty many; cp /files/words.txt folder; echo short > short.txt; : > empty.txt; cp /files/noise.bin .; cp /files/noise.bin gone.bin
  for i in $(seq 1 $1); do echo $i > many/file-$i.txt; done
  ln noise.bin hard.bin; ln noise.bin folder/deep/hard.bin; ln -s folder/words.txt link; ln -s ../../short.txt folder/deep/up; ln -s /etc/./fstab absolute
  ln -s "$(printf 'target/%.0s' $(seq 1 60))end" far
  mv many/file-7.txt many/größe.txt; mv many/file-8.txt many/日本語.txt; echo full > many/fourteen-bytes; sync
  # Every second block of a file, so that none lies beside the next.
  for i in $(seq 0 $2); do dd if=/files/words.txt of=pieces.bin bs=$3 seek=$((i * 2)) skip=$((i % 20)) count=1 conv=notrunc 2>/dev/null; dd if=/files/words.txt of=pieces.two bs=$3 seek=$i skip=$((i % 20)) count=1 conv=notrunc 2>/dev/null; done
  # Holes at the start, in the middle and at the end.
  for at in 40000 1000000 2000000; do dd if=/files/words.txt of=holes.bin bs=1 seek=$at count=5000 conv=notrunc 2>/dev/null; done; truncate -s 3000000 holes.bin
  # One block far behind the end: the last kind of indirect block that the version has.
  dd if=/files/noise.bin of=distant.bin bs=1024 seek=$4 count=1 2>/dev/null
  rm many/file-2?.txt gone.bin; mkfifo pipe; mknod device c 5 1; mknod disk b 8 17; chown 1000:100 short.txt; chmod 600 short.txt; sync; cd /
}
up() { x mount -t minix /dev/vda /mnt; }
case $V in
  check) up; manifest MANIFEST; up; x mkdir /mnt/written; for i in $(seq 1 3); do x cp /files/noise.bin /mnt/written/$i; done; x sync; x rm /mnt/written/3; manifest AFTER;;
  v1) x mkfs.minix -1 -n 14 /dev/vda; up; tree 100 600 1024 20480; manifest MANIFEST;;
  v1-30) x mkfs.minix -1 -n 30 /dev/vda; up; tree 60 40 1024 20480; echo thirty > "/mnt/a name of 30 bytes, all in use"; manifest MANIFEST;;
  v2) x mkfs.minix -2 -n 14 /dev/vda; up; tree 40 40 1024 20480; manifest MANIFEST;;
  v2-30) x mkfs.minix -2 -n 30 /dev/vda; up; tree 100 400 1024 102400; echo thirty > "/mnt/a name of 30 bytes, all in use"; manifest MANIFEST;;
  v3) x mkfs.minix -3 /dev/vda; up; tree 300 400 1024 102400; echo sixty > "/mnt/$(printf 'sixty-bytes-%.0s' 1 2 3 4 5)"; manifest MANIFEST;;
  v3-4k) up; tree 100 60 4096 20480; manifest MANIFEST;;
  # Copied while mounted: the superblock says so.
  mounted) x mkfs.minix -2 -n 30 /dev/vda; up; tree 20 5 1024 20480; sync; dd if=/dev/vda of=/dev/vdb bs=1M iflag=direct 2>/dev/null; manifest MANIFEST; dd if=/dev/vdb of=/dev/vda bs=1M oflag=direct 2>/dev/null;;
esac
while read -r l; do echo "KMSG $l"; done < <(dmesg 2>/dev/null)
echo GUEST DONE; sync; echo o > /proc/sysrq-trigger; sleep 5
GUEST
chmod +x $R/init; (cd $R; find . | cpio -o -H newc --quiet) | zstd -q -3 -f -o init.zst; rm -rf "$R"
fi
vm() { # <name> <volume> <image>
  timeout 60 qemu-system-x86_64 -enable-kvm -cpu host -m 512M -smp 1 -kernel "/usr/lib/modules/$KV/vmlinuz" -initrd init.zst \
    -append "console=ttyS0 loglevel=1 panic=1 rdinit=/init volume=$2" -nographic -no-reboot \
    -drive "file=$3,format=raw,if=virtio,cache=unsafe" -drive "file=$3.2,format=raw,if=virtio,cache=unsafe" </dev/null | tr -d '\r' > $1.log; rm $3.2
  grep -aq "GUEST DONE" $1.log || { echo "$1: did not finish, see $1.log"; return 1; }
  ! grep -a -m3 "GUEST FAILED\|^[^K].*not found\|KMSG.*minix.*\(error\|bad\|fail\|corrupt\|trying\)\|KMSG.*MINIX-fs: [^m]"  $1.log | sed "s/^/$1: /" | grep . || return 1
}
one() {
  if [ $JOB = make ]; then rm -f $1.raw; truncate -s 6M $1.raw; [ $1 = v3-4k ] && python3 mkfs4k.py $1.raw 1536; truncate -s 6M $1.raw.2; vm $1 $1 $1.raw || return 0
    sed -n '/^MANIFEST$/,/^END$/p' $1.log | sed '1d;$d' > img/$1.manifest; mv $1.raw img/$1.img; echo "$1: $(wc -l < img/$1.manifest) entries"
  else local n; n=check-$(basename $1 .img); cp --reflink=auto $1 $n.raw; truncate -s 1M $n.raw.2; vm $n check $n.raw || true
    sed -n '/^MANIFEST$/,/^END$/p' $n.log | sed '1d;$d' > $n.before; sed -n '/^AFTER$/,/^END$/p' $n.log | sed '1d;$d' | grep -v ' written\(/\|$\)' > $n.after
    cmp -s $n.before $n.after || echo "$n: writing to it changed what was there"; fi
}
export -f vm one; export JOB KV
printf '%s\n' "$@" | xargs -P 6 -I{} bash -c 'one {}'
