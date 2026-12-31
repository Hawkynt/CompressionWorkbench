#!/bin/bash
# Regenerates the kernel-written volumes of this folder and their manifests, and checks changed copies.
# Documentation, not a build input. Needs jfsutils, attr, qemu, cpio, zstd, python3 and a kernel with virtio
# built in and JFS built in or as a module; no root: the kernel runs in a virtual machine whose
# initramfs holds the host's own programs.
#   generate-in-vm.sh <work folder> make <volume>...     volumes and manifests into <work folder>/img
#   generate-in-vm.sh <work folder> check <image>...     what the kernel reads, before and after writing to it
set -euo pipefail
WORK=$1; JOB=$2; shift 2; KV=$(uname -r); PATH=/usr/bin:/usr/sbin
[ $JOB = check ] && set -- $(realpath "$@")
mkdir -p "$WORK"; cd "$WORK"; mkdir -p img
if [ ! -f init.zst ]; then
R=root-$$; mkdir -p $R/{bin,proc,sys,dev,etc,mnt,files,usr,mod}; ln -s bin $R/usr/bin; ln -s /proc/mounts $R/etc/mtab
for p in bash mount umount mkdir ls cat cp rm mv ln dd sync sha256sum sort find stat head tr printf truncate sleep readlink seq cut insmod \
         mkfs.jfs jfs_fsck setfattr mkfifo df; do cp -L "$(type -P $p)" $R/bin/; done
ldd $R/bin/* 2>/dev/null | grep -oE '/[^ ]+\.so[^ ]*' | sort -u | while read -r l; do mkdir -p "$R$(dirname "$l")"; cp -L "$l" "$R$l"; done
: > $R/mod/order
for m in nls_utf8 jfs; do modprobe -S "$KV" --show-depends $m; done | awk '$1=="insmod"{print $2}' | while read -r k; do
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
export PATH=/bin; mount -t proc p /proc; mount -t sysfs s /sys; mount -t devtmpfs d /dev 2>/dev/null; echo
while read -r m; do insmod /mod/$m || echo "GUEST FAILED: insmod $m"; done < /mod/order
read -r line < /proc/cmdline; V=${line##*volume=}; V=${V%% *}; OPT=iocharset=utf8
x() { "$@" || echo "GUEST FAILED: $*"; }
manifest() { # one line per entry: SHA-256, "link" or "dir"; size or target; path
  x umount /mnt; x mount -t jfs -o ro,$OPT /dev/vda /mnt; echo "$1"
  (cd /mnt; find . -type f -printf 'f %P\n' -o -type l -printf 'l %P\n' -o -type d -printf 'd %P\n' | sort | while read -r t p; do
    case $t in
      f) echo "$(sha256sum "$p" | cut -d' ' -f1) $(stat -c %s "$p") $p";;
      l) echo "link $(readlink "$p") $p";;
      d) [ -n "$p" ] && echo "dir 0 $p";;
    esac; done)
  echo "END"; x umount /mnt
}
tree() {
  cd /mnt; mkdir folder folder/deep empty many; cp /files/words.txt folder; echo short > short.txt; : > empty.txt; cp /files/noise.bin .; cp /files/noise.bin gone.bin
  for i in $(seq 1 ${1:-300}); do echo $i > many/a-rather-long-file-name-number-$i.txt; done
  ln noise.bin hard.bin; ln noise.bin folder/deep/hard.bin; ln -s folder/words.txt link; ln -s ../../short.txt folder/deep/up; ln -s /etc/./fstab absolute
  ln -s "$(printf 'target/%.0s' $(seq 1 60))end" far
  mv many/a-rather-long-file-name-number-7.txt many/größe.txt; mv many/a-rather-long-file-name-number-8.txt many/日本語.txt; sync
  # Every second block of a file: more extents than its inode has room for.
  for i in $(seq 0 ${2:-300}); do dd if=/files/noise.bin of=pieces.bin bs=4096 seek=$((i * 2)) skip=$((i % 4)) count=1 conv=notrunc 2>/dev/null; done
  # Holes at the start, in the middle and at the end.
  for at in 40000 1000000 2000000; do dd if=/files/words.txt of=holes.bin bs=1 seek=$at count=5000 conv=notrunc 2>/dev/null; done; truncate -s 3000000 holes.bin
  dd if=/files/noise.bin of=folder/words.txt bs=1 seek=50000 count=3000 conv=notrunc 2>/dev/null
  setfattr -n user.small -v value short.txt; setfattr -n user.large -v "$(head -c 9000 /files/words.txt | tr -d '\n')" folder/words.txt; setfattr -n user.dir -v "$(head -c 3000 /files/words.txt | tr -d '\n')" folder
  rm many/a-rather-long-file-name-number-2?.txt gone.bin; mkfifo pipe; rm pipe; sync; cd /
}
mk() { x mkfs.jfs -q "$@" /dev/vda > /dev/null; x mount -t jfs -o $OPT /dev/vda /mnt; }
case $V in
  check) x mount -t jfs -o $OPT /dev/vda /mnt; manifest MANIFEST
    x mount -t jfs -o $OPT /dev/vda /mnt; mkdir /mnt/new; for i in $(seq 1 12); do x cp /files/noise.bin /mnt/new/$i; done; x rm /mnt/new/3; manifest AFTER; jfs_fsck -n -f /dev/vda > /fsck.log; echo "FSCK $?";;
  tree) mk -L REFERENCE; tree; manifest MANIFEST;;
  # No iocharset: the driver stores each byte of a name as a character of its own.
  bytes) OPT=errors=remount-ro; mk; tree 20 5; manifest MANIFEST;;
  # The format of OS/2: names ignore case, no index in folders.
  os2) mk -O; tree 60 20; manifest MANIFEST;;
  # More inodes than one inode allocation group holds; most are deleted again.
  inodes) mk; mkdir /mnt/d; for i in $(seq 1 4300); do : > /mnt/d/$i; done; sync; cp /files/words.txt /mnt/late.txt; mkdir /mnt/late; echo late > /mnt/late/short.txt
    for i in $(seq 1 4300); do [ $((i % 100)) = 0 ] || rm /mnt/d/$i; done; manifest MANIFEST;;
  # 70 GiB, several allocation groups in use; not checked in.
  large) mk; tree; x mkdir /mnt/a /mnt/b; for i in $(seq 1 60); do mkdir /mnt/a/$i; cp /files/noise.bin /mnt/a/$i; done; manifest MANIFEST;;
  dirty) mk; tree 20 5; dd if=/dev/vda of=/dev/vdb bs=1M 2>/dev/null; manifest MANIFEST; dd if=/dev/vdb of=/dev/vda bs=1M 2>/dev/null;;
esac
while read -r l; do echo "KMSG $l"; done < <(dmesg 2>/dev/null)
echo GUEST DONE; sync; echo o > /proc/sysrq-trigger; sleep 5
GUEST
chmod +x $R/init; (cd $R; find . | cpio -o -H newc --quiet) | zstd -q -3 -f -o init.zst; rm -rf "$R"
fi
vm() { # <name> <volume> <image>
  timeout 60 qemu-system-x86_64 -enable-kvm -cpu host -m 512M -smp 1 -kernel "/usr/lib/modules/$KV/vmlinuz" -initrd init.zst \
    -append "console=ttyS0 loglevel=5 panic=1 rdinit=/init volume=$2" -nographic -no-reboot \
    -drive "file=$3,format=raw,if=virtio,cache=unsafe" -drive "file=$3.2,format=raw,if=virtio,cache=unsafe" </dev/null | tr -d '\r' > $1.log; rm $3.2
  grep -aq "GUEST DONE" $1.log || { echo "$1: did not finish, see $1.log"; return 1; }
  ! grep -a -m3 "GUEST FAILED\|not found\|ERROR\|KMSG.*jfs"  $1.log | sed "s/^/$1: /" | grep . || return 1
}
one() {
  if [ $JOB = make ]; then rm -f $1.raw; case $1 in large) truncate -s 70G $1.raw;; *) truncate -s 24M $1.raw;; esac; truncate -s 24M $1.raw.2; vm $1 $1 $1.raw || return 0
    sed -n '/^MANIFEST$/,/^END$/p' $1.log | sed '1d;$d' > img/$1.manifest; mv $1.raw img/$1.img; echo "$1: $(wc -l < img/$1.manifest) entries"
  else local n; n=check-$(basename $1 .img); cp --reflink=auto $1 $n.raw; truncate -s 1M $n.raw.2; vm $n check $n.raw || true
    sed -n '/^MANIFEST$/,/^END$/p' $n.log | sed '1d;$d' > $n.before; sed -n '/^AFTER$/,/^END$/p' $n.log | sed '1d;$d' | grep -v ' new\(/\|$\)' > $n.after
    cmp -s $n.before $n.after || echo "$n: writing to it changed what was there"; fi
}
export -f vm one; export JOB KV
printf '%s\n' "$@" | xargs -P 6 -I{} bash -c 'one {}'
