#!/bin/bash
# Regenerates the kernel-written volumes of this folder and their manifests, and checks changed copies.
# Documentation, not a build input. Needs nilfs-utils, qemu, cpio, zstd, python3 and a kernel with virtio
# built in and NILFS2 built in or as a module; no root: the kernel runs in a virtual machine whose
# initramfs holds the host's own programs.
#   generate-in-vm.sh <work folder> make <volume>...     volumes and manifests into <work folder>/img
#   generate-in-vm.sh <work folder> check <image>...     what the kernel reads, before and after writing to it and cleaning it
set -euo pipefail
WORK=$1; JOB=$2; shift 2; KV=$(uname -r); PATH=/usr/bin:/usr/sbin
[ $JOB = check ] && set -- $(realpath "$@")
mkdir -p "$WORK"; cd "$WORK"; mkdir -p img
if [ ! -f init.zst ]; then
R=root-$$; mkdir -p $R/{bin,proc,sys,dev,etc,mnt,files,usr,mod}; ln -s bin $R/usr/bin; ln -s /proc/mounts $R/etc/mtab
for p in bash mount umount mkdir ls cat cp rm mv ln dd sync sha256sum sort find stat head tr printf truncate sleep readlink seq cut insmod \
         mkfs.nilfs2 mkcp chcp lscp lssu nilfs_cleanerd nilfs-clean mkfifo df grep sed; do cp -L "$(type -P $p)" $R/bin/; done
ldd $R/bin/* 2>/dev/null | grep -oE '/[^ ]+\.so[^ ]*' | sort -u | while read -r l; do mkdir -p "$R$(dirname "$l")"; cp -L "$l" "$R$l"; done
cp /etc/nilfs_cleanerd.conf $R/etc/; : > $R/mod/order
for m in nilfs2; do modprobe -S "$KV" --show-depends $m; done | awk '$1=="insmod"{print $2}' | while read -r k; do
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
export PATH=/bin; mount -t proc p /proc; mount -t sysfs s /sys; mount -t devtmpfs d /dev 2>/dev/null; ln -s /proc/self/fd /dev/fd; mkdir -p /dev/shm /dev/mqueue; mount -t tmpfs t /dev/shm; mount -t mqueue m /dev/mqueue; echo
while read -r m; do insmod /mod/$m || echo "GUEST FAILED: insmod $m"; done < /mod/order
read -r line < /proc/cmdline; V=${line##*volume=}; V=${V%% *}
x() { "$@" || echo "GUEST FAILED: $*"; }
manifest() { # <title> [mount option]; one line per entry: SHA-256, "link" or "dir"; size or target; path
  x umount -i /mnt; x mount -i -t nilfs2 -o ro${2:+,$2} /dev/vda /mnt; echo "$1"
  (cd /mnt; find . -type f -printf 'f %P\n' -o -type l -printf 'l %P\n' -o -type d -printf 'd %P\n' | sort | while read -r t p; do
    case $t in
      f) echo "$(sha256sum "$p" | cut -d' ' -f1) $(stat -c %s "$p") $p";;
      l) echo "link $(readlink "$p") $p";;
      d) [ -n "$p" ] && echo "dir 0 $p";;
    esac; done)
  echo "END"; x umount -i /mnt
}
tree() { # <files in a folder> <pieces>
  cd /mnt; mkdir folder folder/deep empty many; cp /files/words.txt folder; echo short > short.txt; : > empty.txt; cp /files/noise.bin .; cp /files/noise.bin gone.bin
  for i in $(seq 1 ${1:-300}); do echo $i > many/a-rather-long-file-name-number-$i.txt; done
  ln noise.bin hard.bin; ln noise.bin folder/deep/hard.bin; ln -s folder/words.txt link; ln -s ../../short.txt folder/deep/up; ln -s /etc/./fstab absolute
  ln -s "$(printf 'target/%.0s' $(seq 1 60))end" far
  mv many/a-rather-long-file-name-number-7.txt many/größe.txt; mv many/a-rather-long-file-name-number-8.txt many/日本語.txt; sync
  # Every second block of a file: more pointers than its inode has room for.
  for i in $(seq 0 ${2:-300}); do dd if=/files/noise.bin of=pieces.bin bs=4096 seek=$((i * 2)) skip=$((i % 4)) count=1 conv=notrunc 2>/dev/null; done
  # Holes at the start, in the middle and at the end.
  for at in 40000 1000000 2000000; do dd if=/files/words.txt of=holes.bin bs=1 seek=$at count=5000 conv=notrunc 2>/dev/null; done; truncate -s 3000000 holes.bin
  dd if=/files/noise.bin of=folder/words.txt bs=1 seek=50000 count=3000 conv=notrunc 2>/dev/null
  # One block far behind the end.
  dd if=/files/noise.bin of=distant.bin bs=1024 seek=20480 count=1 2>/dev/null
  rm many/a-rather-long-file-name-number-2?.txt gone.bin; mkfifo pipe; rm pipe; sync; cd /
}
mk() { x mkfs.nilfs2 -q -f "$@" /dev/vda; x mount -i -t nilfs2 /dev/vda /mnt; }
case $V in
  check) x mount -i -t nilfs2 /dev/vda /mnt; SNAPSHOTS=$(lscp -s /dev/vda | sed 1d | while read -r c _; do echo $c; done); manifest MANIFEST
    for cno in $SNAPSHOTS; do x mount -i -t nilfs2 -o ro,cp=$cno /dev/vda /mnt; manifest SNAPSHOT$cno cp=$cno; done
    x mount -i -t nilfs2 /dev/vda /mnt; mkdir /mnt/new; for i in $(seq 1 12); do x cp /files/noise.bin /mnt/new/$i; done; x sync; x rm /mnt/new/3; manifest AFTER
    # The cleaner trusts the counts of each segment and moves every block that is live.
    x mount -i -t nilfs2 /dev/vda /mnt; rm -r /mnt/new; sync; lssu /dev/vda; sleep 11; echo x > /mnt/new; sync; nilfs_cleanerd /dev/vda /mnt; sleep 1; x nilfs-clean -p 0 -m 1 -S 8/0.1 /dev/vda; sleep 4; nilfs-clean -q /dev/vda; sleep 1; sync; lssu /dev/vda; manifest CLEANED;;
  tree) mk -B 256 -L REFERENCE; tree; manifest MANIFEST;;
  # Small blocks: more inodes and blocks than one allocation group counts, and higher trees.
  small) mk -b 1024 -B 1024 -O block_count; mkdir /mnt/d; for i in $(seq 1 8300); do : > /mnt/d/$i; done; sync; tree 60 100
    for i in $(seq 1 8300); do [ $((i % 100)) = 0 ] || rm /mnt/d/$i; done; echo late > /mnt/late.txt; manifest MANIFEST;;
  # A snapshot of files that were changed and deleted afterwards.
  snapshot) mk -B 256; tree 20 5; x mkcp -s /dev/vda; rm /mnt/noise.bin /mnt/folder/deep/hard.bin /mnt/hard.bin; echo changed > /mnt/short.txt; sync
    lscp /dev/vda; cno=$(lscp -s /dev/vda | sed -n 2p); set -- $cno; manifest MANIFEST; x mount -i -t nilfs2 -o ro,cp=$1 /dev/vda /mnt; manifest SNAPSHOT cp=$1;;
  # The cleaner moved what is live and freed what it moved.
  cleaned) mk -B 64; tree 60 20
    for i in $(seq 1 4); do cp /files/noise.bin /mnt/turn$i; sync; rm /mnt/turn$i; sync; done; lssu /dev/vda
    # Only what lies before the superblock's checkpoint is cleaned, and that is renewed every ten seconds.
    sleep 11; echo again > /mnt/turn; sync; nilfs_cleanerd /dev/vda /mnt; sleep 1; nilfs-clean -p 0 -m 1 -S 8/0.1 /dev/vda; sleep 4; nilfs-clean -q /dev/vda; sleep 1; sync; lssu /dev/vda; manifest MANIFEST;;
  # Copied while mounted, after a checkpoint.
  mounted) mk -B 256; tree 20 5; sync; dd if=/dev/vda of=/dev/vdb bs=1M iflag=direct 2>/dev/null; manifest MANIFEST; dd if=/dev/vdb of=/dev/vda bs=1M oflag=direct 2>/dev/null;;
  # Copied after an overwrite that was flushed for one file only: the log holds data that no checkpoint has yet.
  flushed) mk -B 256; tree 20 5; sync; dd if=/files/words.txt of=/mnt/noise.bin bs=4096 count=2 conv=notrunc,fdatasync 2>/dev/null; dd if=/dev/vda of=/dev/vdb bs=1M iflag=direct 2>/dev/null; x umount -i /mnt
    dd if=/dev/vdb of=/dev/vda bs=1M oflag=direct 2>/dev/null; x mount -i -t nilfs2 /dev/vda /mnt; manifest MANIFEST; dd if=/dev/vdb of=/dev/vda bs=1M oflag=direct 2>/dev/null;;
  # A volume of this library, which Linux then changed; needs own.src, made by `cwb create`.
  own) x mount -i -t nilfs2 /dev/vda /mnt; rm /mnt/gone.txt; echo changed > /mnt/folder/changed.txt; cp /files/noise.bin /mnt; ln -s folder/changed.txt /mnt/link; manifest MANIFEST;;
  # The defaults of mkfs.nilfs2; not checked in.
  large) mk; tree; for i in $(seq 1 60); do mkdir -p /mnt/a/$i; cp /files/noise.bin /mnt/a/$i; done; sync; head -c 60000000 /dev/urandom > /mnt/big; manifest MANIFEST;;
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
  ! grep -a -m3 "GUEST FAILED\|not found\|KMSG.*NILFS.*\(error\|bad\|broken\|fail\|corrupt\)"  $1.log | sed "s/^/$1: /" | grep . || return 1
}
one() {
  if [ $JOB = make ]; then rm -f $1.raw; case $1 in large) S=2G;; small) S=32M;; *) S=24M;; esac; if [ $1 = own ]; then cp own.src own.raw; else truncate -s $S $1.raw; fi; truncate -s $S $1.raw.2; vm $1 $1 $1.raw || return 0
    sed -n '/^MANIFEST$/,/^END$/p' $1.log | sed '1d;$d' > img/$1.manifest; mv $1.raw img/$1.img; echo "$1: $(wc -l < img/$1.manifest) entries"
  else local n; n=check-$(basename $1 .img); cp --reflink=auto $1 $n.raw; truncate -s 1M $n.raw.2; vm $n check $n.raw || true
    sed -n '/^MANIFEST$/,/^END$/p' $n.log | sed '1d;$d' > $n.before; sed -n '/^AFTER$/,/^END$/p' $n.log | sed '1d;$d' | grep -v ' new\(/\|$\)' > $n.after
    sed -n '/^CLEANED$/,/^END$/p' $n.log | sed '1d;$d' | grep -v ' new$' > $n.cleaned
    cmp -s $n.before $n.after || echo "$n: writing to it changed what was there"; cmp -s $n.before $n.cleaned || echo "$n: cleaning it changed what was there"; fi
}
export -f vm one; export JOB KV
printf '%s\n' "$@" | xargs -P 6 -I{} bash -c 'one {}'
