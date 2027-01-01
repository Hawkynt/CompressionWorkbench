#!/bin/bash
# Regenerates the volumes a Linux kernel wrote (linux-*.img.gz with a .manifest), and checks changed copies.
# Documentation, not a build input. Needs attr, qemu, cpio, zstd, python3 and a kernel that still has bcachefs
# (6.7 to 6.17); no root: the kernel runs in a virtual machine whose initramfs holds the host's own programs.
#   KROOT   folder with lib/modules/$KV of that kernel (an unpacked linux package of Arch Linux); KV: its version
#   TOOLS   the bcachefs program that formats (1.3.6 for Linux 6.8, 1.25.3 for 6.16 here); TAG: prefix of the names
#   generate-in-vm.sh <work folder> make <volume>...     volumes and manifests into <work folder>/img
#   generate-in-vm.sh <work folder> check <image>...     what the kernel reads, before and after writing to it
set -euo pipefail
: "${KROOT:=/}" "${KV:=$(uname -r)}" "${TOOLS:=$(type -P bcachefs)}" "${TAG:=linux-${KV%%.0-*}}"; export KROOT KV TAG
WORK=$1; JOB=$2; shift 2; PATH=/usr/bin:/usr/sbin
[ $JOB = check ] && set -- $(realpath "$@")
mkdir -p "$WORK"; cd "$WORK"; mkdir -p img
if [ ! -f init-$TAG.gz ]; then
R=root-$$; mkdir -p $R/{bin,proc,sys,dev,etc,mnt,files,usr,mod,tmp}; ln -s bin $R/usr/bin; ln -s /proc/mounts $R/etc/mtab
for p in bash mount umount mkdir ls cat cp rm mv ln dd sync sha256sum sort find stat head tr printf truncate sleep readlink seq cut insmod \
         setfattr chattr fallocate mkfifo mknod df chmod chown touch; do cp -L "$(type -P $p)" $R/bin/; done; cp -L "$TOOLS" $R/bin/bcachefs
ldd $R/bin/* 2>/dev/null | grep -oE '/[^ ]+\.so[^ ]*' | sort -u | while read -r l; do mkdir -p "$R$(dirname "$l")"; cp -L "$l" "$R$l"; mkdir -p $R/usr/lib; cp -n -L "$l" $R/usr/lib/ || :; done
: > $R/mod/order
for m in virtio_pci virtio_blk crc32c_intel crc32c_generic crc32c xxhash_generic chacha_generic poly1305_generic chacha20poly1305 bcachefs; do modprobe -d "$KROOT" -S "$KV" --show-depends $m 2>/dev/null || :; done | awk '$1=="insmod" && !s[$2]++{print $2}' | while read -r k; do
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
export PATH=/bin; mount -t proc p /proc; mount -t sysfs s /sys; mount -t devtmpfs d /dev 2>/dev/null; mount -t tmpfs t /tmp; echo
ln -s /proc/self/fd /dev/fd
while read -r m; do insmod /mod/$m 2>/dev/null || echo "no module $m"; done < /mod/order
read -r line < /proc/cmdline; V=${line##*volume=}; V=${V%% *}; OPT=
x() { "$@" || echo "GUEST FAILED: $*"; }
mnt() { x mount -t bcachefs -o "$1$OPT" /dev/vda /mnt; }
manifest() { # one line per entry: SHA-256, "link", "node" or "dir"; size or target; path
  x umount /mnt; mnt ro; echo "$1"
  (cd /mnt; for top in . root-snap; do [ -d $top ] && (cd $top; p=; [ $top = . ] || { p=$top/; echo d $top; }; find . -mindepth 1 -type f -printf "f $p%P\n" -o -type l -printf "l $p%P\n" -o -type d -printf "d $p%P\n" -o -printf "n $p%P\n" 2>/dev/null); done | sort -u | while read -r t p; do
    case $t in
      f) s=$(sha256sum "$p") || echo "GUEST FAILED: read $p"; echo "${s%% *} $(stat -c %s "$p") $p" | tr -d '\\';;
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
  for i in $(seq 0 ${2:-300}); do dd if=/files/noise.bin of=pieces.bin bs=4096 seek=$((i * 2)) skip=$((i % 4)) count=1 conv=notrunc 2>/dev/null; done
  for n in 1 7 8 100 1000 3000 4095 4096 4097 8191 12000 16384; do head -c $n /files/noise.bin > tail-$n.bin; done
  for at in 40000 1000000 2000000; do dd if=/files/words.txt of=holes.bin bs=1 seek=$at count=5000 conv=notrunc 2>/dev/null; done; truncate -s 3000000 holes.bin
  truncate -s 70000 hollow.bin; fallocate -l 300000 promised.bin; dd if=/files/words.txt of=promised.bin bs=4096 seek=9 count=3 conv=notrunc 2>/dev/null
  dd if=/files/noise.bin of=folder/words.txt bs=1 seek=50000 count=3000 conv=notrunc 2>/dev/null; for i in 1 2 3 4 5; do head -c 700 /files/words.txt >> grown.txt; sync; done
  cp --reflink=always noise.bin clone.bin; dd if=/files/words.txt of=clone.bin bs=4096 seek=5 count=2 conv=notrunc 2>/dev/null; cp --reflink=always folder/words.txt folder/clone.txt
  rm many/a-rather-long-file-name-number-2?.txt gone.bin; mkfifo pipe; mknod device c 4 65; touch -d '2024-02-03 04:05:06.123456789 UTC' short.txt; chmod 640 short.txt; chown 1234:4321 short.txt; sync; cd /
}
attributes() { setfattr -n user.small -v value /mnt/short.txt; setfattr -n user.large -v "$(head -c 1500 /files/words.txt | tr -d '\n')" /mnt/folder/words.txt; setfattr -n user.dir -v x /mnt/folder; }
mk() { x bcachefs format --force -q "$@" /dev/vda > /tmp/mk.log 2>&1; mnt rw; }
case $V in
  check) mnt rw; manifest MANIFEST
    mnt rw; mkdir /mnt/new; for i in $(seq 1 12); do x cp /files/noise.bin /mnt/new/$i; echo $i > /mnt/new/s$i; done; x rm /mnt/new/3; manifest AFTER;;
  tree) mk -L REFERENCE; tree; attributes; manifest MANIFEST;;
  small-buckets) b=--bucket; [[ $(bcachefs format --help 2>&1) = *--bucket_size* ]] && b=--bucket_size; mk $b=64k --btree_node_size=64k --block_size=512; tree 60 20; manifest MANIFEST;;
  compressed) mk --compression=zstd --block_size=4k; tree 60 20; manifest MANIFEST;;
  lz4) mk --compression=lz4 --data_checksum=xxhash; tree 40 20; manifest MANIFEST;;
  encrypted) mk --encrypted --no_passphrase; tree 60 20; manifest MANIFEST;;
  # Regular files, links and folders only, which is what edits here carry.
  plain) mk; mkdir -p /mnt/folder/deep /mnt/empty /mnt/many; cp /files/words.txt /mnt/folder; cp /files/noise.bin /mnt; echo short > /mnt/short.txt; : > /mnt/empty.txt; ln -s folder/words.txt /mnt/link
    for i in $(seq 1 16); do head -c $((i * 3700)) /files/noise.bin > /mnt/many/file-$i; done; for i in $(seq 1 3 16); do rm /mnt/many/file-$i; done; sync
    dd if=/files/words.txt of=/mnt/noise.bin bs=4096 seek=5 count=3 conv=notrunc 2>/dev/null; truncate -s 300000 /mnt/holes.bin; dd if=/files/noise.bin of=/mnt/holes.bin bs=4096 seek=9 count=4 conv=notrunc 2>/dev/null; attributes; manifest MANIFEST;;
  # Subvolumes and snapshots, and files changed, added and removed after a snapshot.
  snapshots) mk; tree 30 10; x bcachefs subvolume create /mnt/sub; cp /files/words.txt /mnt/sub/in-sub.txt; mkdir /mnt/sub/dir; echo one > /mnt/sub/dir/one
    x bcachefs subvolume snapshot /mnt/sub /mnt/snap; echo two > /mnt/sub/dir/two; rm /mnt/sub/dir/one; echo changed > /mnt/sub/in-sub.txt; echo only > /mnt/snap/only
    x bcachefs subvolume snapshot -r /mnt /mnt/root-snap; rm /mnt/short.txt; dd if=/files/words.txt of=/mnt/noise.bin bs=4096 seek=3 count=2 conv=notrunc 2>/dev/null; truncate -s 20000 /mnt/folder/words.txt; echo late > /mnt/late.txt; mv /mnt/link /mnt/moved-link; manifest MANIFEST;;
  # Names that ignore case (Linux 6.15 and later).
  casefold) mk; mkdir /mnt/Fold; x chattr +F /mnt/Fold; mkdir /mnt/Fold/Inner; echo a > /mnt/Fold/ReadMe.TXT; echo b > /mnt/Fold/Inner/GRÖSSE.txt; tree 20 10; manifest MANIFEST;;
  # Many files: trees of more than one level, nodes all over the volume.
  deep) mk; for d in 1 2 3; do mkdir /mnt/d$d; for i in $(seq 1 5000); do echo $d-$i > /mnt/d$d/a-rather-long-file-name-to-fill-the-node-$i; done; done; rm /mnt/d2/*9; cp /files/noise.bin /mnt/behind.bin; manifest MANIFEST;;
  # The machine stops while the volume is mounted: the newest changes are in the journal only.
  journal) mk; tree 60 20; umount /mnt; mnt rw; cp /files/words.txt /mnt/late.txt; mkdir /mnt/later; echo late > /mnt/later/new.txt; rm /mnt/short.txt; mv /mnt/noise.bin /mnt/later/moved.bin
    exec 7</mnt/holes.bin; rm /mnt/holes.bin; x sync /mnt/late.txt; x sync /mnt/later/new.txt; x sync /mnt; echo GUEST DONE; echo b > /proc/sysrq-trigger; sleep 5;;
  # Filled, then mostly emptied, so that buckets are used again.
  reused) mk; for r in 1 2 3; do for i in $(seq 1 18); do dd if=/dev/urandom of=/mnt/f$i bs=1M count=3 2>/dev/null; done; sync; rm /mnt/f*; sync; done; tree 40 20; manifest MANIFEST;;
  read) mnt ro; manifest MANIFEST;;
esac
[ -f /tmp/mk.log ] && while read -r l; do echo "MK $l"; done < /tmp/mk.log
while read -r l; do echo "KMSG $l"; done < <(dmesg 2>/dev/null)
echo GUEST DONE; sync; echo o > /proc/sysrq-trigger; sleep 5
GUEST
chmod +x $R/init; (cd $R; find . | cpio -o -H newc --quiet) | gzip -1 > init-$TAG.gz; rm -rf "$R"
fi
vm() { # <name> <volume> <image>
  timeout 110 qemu-system-x86_64 -enable-kvm -cpu host -m 900M -smp 1 -kernel "$KROOT/lib/modules/$KV/vmlinuz" -initrd init-$TAG.gz \
    -append "console=ttyS0 loglevel=5 panic=1 rdinit=/init volume=$2" -nographic -no-reboot \
    -drive "file=$3,format=raw,if=virtio,cache=unsafe,file.locking=off" </dev/null | tr -d '\r' > $1.log
  grep -aq "GUEST DONE" $1.log || { echo "$1: did not finish, see $1.log"; return 1; }
  ! grep -a -m3 "GUEST FAILED\|not found"  $1.log | sed "s/^/$1: /" | grep . || return 1
}
one() {
  if [ $JOB = make ]; then local n=$TAG-$1; rm -f $n.raw; truncate -s 64M $n.raw; vm $n $1 $n.raw || return 0
    [ $1 != journal ] || { cp $n.raw $n.copy; vm $n-read read $n.copy || return 0; mv $n-read.log $n.log; rm $n.copy; }
    sed -n '/^MANIFEST$/,/^END$/p' $n.log | sed '1d;$d' > img/$n.manifest; mv $n.raw img/$n.img; echo "$n: $(wc -l < img/$n.manifest) entries"
  else local n; n=check-$(basename $1 .img); cp --reflink=auto $1 $n.raw; vm $n check $n.raw || true
    sed -n '/^MANIFEST$/,/^END$/p' $n.log | sed '1d;$d' > $n.before; sed -n '/^AFTER$/,/^END$/p' $n.log | sed '1d;$d' | grep -v ' new\(/\|$\)' > $n.after
    cmp -s $n.before $n.after || echo "$n: writing to it changed what was there"; rm $n.raw; fi
}
export -f vm one; export JOB
printf '%s\n' "$@" | xargs -P 5 -I{} bash -c 'one {}'
