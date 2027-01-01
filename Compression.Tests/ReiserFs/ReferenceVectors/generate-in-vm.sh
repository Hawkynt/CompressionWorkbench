#!/bin/bash
# Regenerates the kernel-written volumes of this folder and their manifests, and checks changed copies.
# Documentation, not a build input. Needs reiserfsprogs, attr, qemu, cpio, zstd, python3 and a kernel that
# still has ReiserFS and accepts its 3.5 format (Linux 5.4.80 here; 5.10.4 and later refuse the folders of that
# format, 6.13 has no ReiserFS); no root: the kernel runs in a virtual machine whose
# initramfs holds the host's own programs.
#   KROOT   folder with lib/modules/$KV of that kernel (an unpacked linux-lts package of Arch Linux)
#   KV      its version; PROGS: the folder of the reiserfsprogs programs
#   generate-in-vm.sh <work folder> make <volume>...     volumes and manifests into <work folder>/img
#   generate-in-vm.sh <work folder> check <image>...     what the kernel reads, before and after writing to it
set -euo pipefail
: "${KROOT:=/}" "${KV:=$(uname -r)}" "${PROGS:=/usr/bin}"; export KROOT KV
WORK=$1; JOB=$2; shift 2; PATH=$PROGS:/usr/bin:/usr/sbin
[ $JOB = check ] && set -- $(realpath "$@")
mkdir -p "$WORK"; cd "$WORK"; mkdir -p img
if [ ! -f init.gz ]; then
R=root-$$; mkdir -p $R/{bin,proc,sys,dev,etc,mnt,files,usr,mod}; ln -s bin $R/usr/bin; ln -s /proc/mounts $R/etc/mtab
for p in bash mount umount mkdir ls cat cp rm mv ln dd sync sha256sum sort find stat head tr printf truncate sleep readlink seq cut insmod \
         mkreiserfs reiserfsck setfattr mkfifo mknod df mktemp chmod; do cp -L "$(type -P $p)" $R/bin/; done
ldd $R/bin/* 2>/dev/null | grep -oE '/[^ ]+\.so[^ ]*' | sort -u | while read -r l; do mkdir -p "$R$(dirname "$l")"; cp -L "$l" "$R$l"; mkdir -p $R/usr/lib; cp -n -L "$l" $R/usr/lib/ || :; done
: > $R/mod/order
for m in virtio_pci virtio_blk reiserfs; do modprobe -d "$KROOT" -S "$KV" --show-depends $m; done | awk '$1=="insmod" && !s[$2]++{print $2}' | while read -r k; do
  b=$(basename "$k"); b=${b%.ko*}.ko; case $k in *.zst) zstd -q -c -d "$k";; *.xz) xz -c -d "$k";; *) cat "$k";; esac > $R/mod/$b; echo "$b" >> $R/mod/order; done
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
read -r line < /proc/cmdline; V=${line##*volume=}; V=${V%% *}; OPT=
x() { "$@" || echo "GUEST FAILED: $*"; }
mnt() { x mount -t reiserfs -o "$1$OPT" /dev/vda /mnt; }
manifest() { # one line per entry: SHA-256, "link", "node" or "dir"; size or target; path
  x umount /mnt; mnt ro; echo "$1"
  (cd /mnt; find . -type f -printf 'f %P\n' -o -type l -printf 'l %P\n' -o -type d -printf 'd %P\n' -o -printf 'n %P\n' | sort | while read -r t p; do
    case $t in
      f) echo "$(sha256sum "$p" | cut -d' ' -f1) $(stat -c %s "$p") $p";;
      l) echo "link $(readlink "$p") $p";;
      n) echo "node 0 $p";;
      d) [ -n "$p" ] && echo "dir 0 $p";;
    esac; done)
  echo "END"; x umount /mnt
}
tree() { # <files in a folder> <pieces>
  cd /mnt; mkdir folder folder/deep empty many; cp /files/words.txt folder; echo short > short.txt; : > empty.txt; cp /files/noise.bin .; cp /files/noise.bin gone.bin
  for i in $(seq 1 ${1:-300}); do echo $i > many/a-rather-long-file-name-number-$i.txt; done
  ln noise.bin hard.bin; ln noise.bin folder/deep/hard.bin; ln -s folder/words.txt link; ln -s ../../short.txt folder/deep/up; ln -s /etc/./fstab absolute
  ln -s "$(printf 'target/%.0s' $(seq 1 60))end" far
  mv many/a-rather-long-file-name-number-7.txt many/größe.txt; mv many/a-rather-long-file-name-number-8.txt many/日本語.txt; sync
  # Every second block of a file written first, then tails of several lengths.
  for i in $(seq 0 ${2:-300}); do dd if=/files/noise.bin of=pieces.bin bs=4096 seek=$((i * 2)) skip=$((i % 4)) count=1 conv=notrunc 2>/dev/null; done
  for n in 1 7 8 100 1000 3000 4095 4096 4097 8191 12000 16384; do head -c $n /files/noise.bin > tail-$n.bin; done
  # Holes at the start, in the middle and at the end.
  for at in 40000 1000000 2000000; do dd if=/files/words.txt of=holes.bin bs=1 seek=$at count=5000 conv=notrunc 2>/dev/null; done; truncate -s 3000000 holes.bin
  truncate -s 70000 hollow.bin
  dd if=/files/noise.bin of=folder/words.txt bs=1 seek=50000 count=3000 conv=notrunc 2>/dev/null; for i in 1 2 3 4 5; do head -c 700 /files/words.txt >> grown.txt; sync; done
  rm many/a-rather-long-file-name-number-2?.txt gone.bin; mkfifo pipe; mknod device c 4 65; sync; cd /
}
attributes() { setfattr -n user.small -v value /mnt/short.txt; setfattr -n user.large -v "$(head -c 9000 /files/words.txt | tr -d '\n')" /mnt/folder/words.txt; setfattr -n user.dir -v x /mnt/folder; }
mk() { x mkreiserfs -q -f -f "$@" /dev/vda > /mk.log 2>&1; mnt rw; }
case $V in
  check) mnt rw; manifest MANIFEST
    mnt rw; mkdir /mnt/new; for i in $(seq 1 12); do x cp /files/noise.bin /mnt/new/$i; echo $i > /mnt/new/s$i; done; x rm /mnt/new/3; manifest AFTER
    mnt rw; x rm -r /mnt/many /mnt/new; x cp /files/words.txt /mnt/last; x rm /mnt/last; x umount /mnt; reiserfsck --check -y /dev/vda > /fsck.log 2>&1; echo "FSCK $?"; while read -r l; do echo "FSCKLOG $l"; done < /fsck.log;;
  tree) mk -l REFERENCE; tree; manifest MANIFEST;;
  # The format of Linux 2.2: short keys and stat data, 32-bit sizes.
  old) mk --format 3.5; tree 300 40; manifest MANIFEST;;
  # The same volume, later mounted so that new objects take the 3.6 format.
  converted) mk --format 3.5; tree 30 10; umount /mnt; OPT=,conv; mnt rw; mkdir /mnt/later; cp /files/noise.bin /files/words.txt /mnt/later; echo new > /mnt/later/new.txt; ln -s new.txt /mnt/later/link; manifest MANIFEST;;
  tea) mk -h tea -s 513; tree 60 20; manifest MANIFEST;;
  rupasov) mk -h rupasov -s 513; tree 60 20; manifest MANIFEST;;
  # No tails: every file has blocks of its own.
  blocks) OPT=,notail; mk -s 513; tree 40 20; manifest MANIFEST;;
  small-blocks) mk -b 1024 -s 513; tree 60 20; manifest MANIFEST;;
  blocks-2k) mk -b 2048 -s 513; tree 60 20; manifest MANIFEST;;
  attributes) OPT=,user_xattr,acl; mk -s 513; tree 20 5; attributes; manifest MANIFEST;;
  # The machine stops while the volume is mounted: the newest changes are in the journal only, a deleted file was still open.
  journal) mk; tree 60 20; umount /mnt; mnt rw; cp /files/words.txt /mnt/late.txt; mkdir /mnt/later; echo late > /mnt/later/new.txt; rm /mnt/short.txt; mv /mnt/noise.bin /mnt/later/moved.bin
    exec 7</mnt/holes.bin; rm /mnt/holes.bin; x sync /mnt/late.txt; x sync /mnt/later/new.txt; x sync /mnt; echo GUEST DONE; echo b > /proc/sysrq-trigger; sleep 5;;
  read) mnt ro; manifest MANIFEST;;
  # 3 GiB: several bitmaps, files past 2 GiB, a file past 4 GiB; not checked in.
  large) mk; tree; x mkdir /mnt/a; for i in $(seq 1 25); do dd if=/dev/zero of=/mnt/a/$i bs=1M count=100 2>/dev/null; done; cp /files/noise.bin /mnt/behind.bin; for i in $(seq 1 25); do [ $i = 3 ] || rm /mnt/a/$i; done
    dd if=/files/noise.bin of=/mnt/long.bin bs=1 seek=5000000000 count=5000 2>/dev/null; manifest MANIFEST;;
  # The same with the bitmaps of the old format, which lie together.
  old-large) mk --format 3.5; tree; x mkdir /mnt/a; for i in $(seq 1 25); do dd if=/dev/zero of=/mnt/a/$i bs=1M count=100 2>/dev/null; done; cp /files/noise.bin /mnt/behind.bin; for i in $(seq 1 25); do [ $i = 3 ] || rm /mnt/a/$i; done; manifest MANIFEST;;
esac
[ -f /mk.log ] && while read -r l; do echo "MK $l"; done < /mk.log
while read -r l; do echo "KMSG $l"; done < <(dmesg 2>/dev/null)
echo GUEST DONE; sync; echo o > /proc/sysrq-trigger; sleep 5
GUEST
chmod +x $R/init; (cd $R; find . | cpio -o -H newc --quiet) | gzip -1 > init.gz; rm -rf "$R"
fi
vm() { # <name> <volume> <image>
  timeout 110 qemu-system-x86_64 -enable-kvm -cpu host -m 768M -smp 1 -kernel "$KROOT/lib/modules/$KV/vmlinuz" -initrd init.gz \
    -append "console=ttyS0 loglevel=5 panic=1 rdinit=/init volume=$2" -nographic -no-reboot \
    -drive "file=$3,format=raw,if=virtio,cache=unsafe,file.locking=off" -drive "file=$3.2,format=raw,if=virtio,cache=unsafe" </dev/null | tr -d '\r' > $1.log; rm $3.2
  grep -aq "GUEST DONE" $1.log || { echo "$1: did not finish, see $1.log"; return 1; }
  ! grep -a -m3 "GUEST FAILED\|not found\|REISERFS error\|REISERFS warning"  $1.log | sed "s/^/$1: /" | grep . || return 1
}
one() {
  if [ $JOB = make ]; then rm -f $1.raw; case $1 in *large) truncate -s 3G $1.raw;; *) truncate -s 48M $1.raw;; esac; truncate -s 48M $1.raw.2; vm $1 $1 $1.raw || return 0
    [ $1 != journal ] || { cp $1.raw $1.copy; truncate -s 1M $1.copy.2; vm $1 read $1.copy || return 0; rm $1.copy; }
    sed -n '/^MANIFEST$/,/^END$/p' $1.log | sed '1d;$d' > img/$1.manifest; mv $1.raw img/$1.img; echo "$1: $(wc -l < img/$1.manifest) entries"
  else local n; n=check-$(basename $1 .img); cp --reflink=auto $1 $n.raw; truncate -s 1M $n.raw.2; vm $n check $n.raw || true
    sed -n '/^MANIFEST$/,/^END$/p' $n.log | sed '1d;$d' > $n.before; sed -n '/^AFTER$/,/^END$/p' $n.log | sed '1d;$d' | grep -v ' new\(/\|$\)' > $n.after
    cmp -s $n.before $n.after || echo "$n: writing to it changed what was there"; grep -a -q "^FSCK 0" $n.log || echo "$n: $(grep -a '^FSCK ' $n.log) after writing"; fi
}
export -f vm one; export JOB
printf '%s\n' "$@" | xargs -P 6 -I{} bash -c 'one {}'
