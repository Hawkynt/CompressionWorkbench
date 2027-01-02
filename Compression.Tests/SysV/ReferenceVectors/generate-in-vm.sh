#!/bin/bash
# Regenerates the volumes of this folder, which the Linux sysv driver filled, with their manifests, and checks changed copies.
# Documentation, not a build input. Needs qemu, cpio, python3 and a kernel that still has the driver (Debian's 6.1.0-50 here;
# it left Linux in 6.15); no root: the kernel runs in a virtual machine whose initramfs holds the host's own programs.
#   KROOT   folder with boot/vmlinuz-$KV and lib/modules/$KV of that kernel (an unpacked linux-image package, then `depmod -b`)
#   KV      its version
#   generate-in-vm.sh <work folder> make <volume>...     volumes and manifests into <work folder>/img
#   generate-in-vm.sh <work folder> check <image>...     what the kernel reads, before and after writing to it
# Volumes: <r4|r2|xenix|coh|v7>-<block size>-<le|be|pdp>. There is no mkfs for them on Linux: make-empty.py writes the empty ones.
set -euo pipefail
: "${KROOT:=/}" "${KV:=$(uname -r)}"; export KROOT KV HERE=$(dirname "$(realpath "$0")")
WORK=$1; JOB=$2; shift 2; PATH=/usr/bin:/usr/sbin
[ $JOB = check ] && set -- $(realpath "$@")
mkdir -p "$WORK"; cd "$WORK"; mkdir -p img
if [ ! -f init.gz ]; then
R=root-$$; mkdir -p $R/{bin,proc,sys,dev,etc,mnt,files,usr,mod}; ln -s bin $R/usr/bin; ln -s /proc/mounts $R/etc/mtab
for p in bash mount umount mkdir ls cat cp rm mv ln dd sync sha256sum sort find stat head tr truncate sleep readlink seq cut insmod mkfifo mknod chmod chown touch df rmdir dmesg; do cp -L "$(type -P $p)" $R/bin/; done
ldd $R/bin/* 2>/dev/null | grep -oE '/[^ ]+\.so[^ ]*' | sort -u | while read -r l; do mkdir -p "$R$(dirname "$l")" $R/usr/lib; cp -L "$l" "$R$l"; cp -n -L "$l" $R/usr/lib/ || :; done
: > $R/mod/order
for m in virtio_pci virtio_blk sysv; do modprobe -d "$KROOT" -S "$KV" --show-depends $m; done | awk '$1=="insmod" && !s[$2]++{print $2}' | while read -r k; do
  b=$(basename "$k"); b=${b%.ko*}.ko; case $k in *.zst) zstd -q -c -d "$k";; *.xz) xz -c -d "$k";; *) cat "$k";; esac > $R/mod/$b; echo "$b" >> $R/mod/order; done
python3 - $R/files <<'PY'
import random, sys
r = random.Random(7); w = [b'alpha ', b'beta ', b'gamma ', b'delta\n', b'extent ', b'node ']
open(sys.argv[1] + '/words.txt', 'wb').write(b''.join(r.choice(w) for _ in range(4000)))
x = 1; o = bytearray()
for _ in range(100001):
    x = (x * 1103515245 + 12345) & 0x7fffffff; o.append(x >> 16 & 255)
open(sys.argv[1] + '/noise.bin', 'wb').write(o)
PY
cat > $R/init <<'GUEST'
#!/bin/bash
export PATH=/bin; mount -t proc p /proc; mount -t sysfs s /sys; mount -t devtmpfs d /dev 2>/dev/null; echo
while read -r m; do insmod /mod/$m || echo "GUEST FAILED: insmod $m"; done < /mod/order
read -r line < /proc/cmdline; V=${line##*volume=}; V=${V%% *}
dmesg -n 1  # messages of the kernel stay out of the lists; they are printed at the end
x() { "$@" || echo "GUEST FAILED: $*"; }
TYPE=${line##*fstype=}; TYPE=${TYPE%% *}
# The driver finds a Coherent volume by the superblock in block 1, and then reads and writes one in block 0.
mnt() { [ $TYPE = coh ] && dd if=/dev/vda of=/dev/vda bs=512 skip=1 count=1 conv=notrunc,fsync 2>/dev/null; T=sysv; [ $TYPE = v7 ] && T=v7; x mount -t $T -o "$1" /dev/vda /mnt; }
umnt() { x umount /mnt; [ $TYPE = coh ] && dd if=/dev/vda of=/dev/vda bs=512 seek=1 count=1 conv=notrunc,fsync 2>/dev/null; }
manifest() { # one line per entry: SHA-256, "link", "node" or "dir"; size or target; path
  umnt; mnt ro; echo "$1"
  (cd /mnt; find . -type f -printf 'f %P\n' -o -type l -printf 'l %P\n' -o -type d -printf 'd %P\n' -o -printf 'n %P\n' | sort | while read -r t p; do
    case $t in
      f) echo "$(sha256sum "$p" | cut -d' ' -f1) $(stat -c %s "$p") $p";;
      l) echo "link $(readlink "$p") $p";;
      n) echo "node 0 $p";;
      d) [ -n "$p" ] && echo "dir 0 $p";;
    esac; done)
  echo "END"; df -k /mnt | while read -r l; do echo "DF $l"; done; df -i /mnt | while read -r l; do echo "DF $l"; done; umnt
}
tree() {
  cd /mnt; mkdir folder folder/deep empty many; cp /files/words.txt folder; echo short > short.txt; : > empty.txt; cp /files/noise.bin .; cp /files/noise.bin gone.bin
  for i in $(seq 1 300); do echo $i > many/file-nr-$i; done
  ln noise.bin hard.bin; ln noise.bin folder/deep/hard.bin; ln -s folder/words.txt link; ln -s ../../short.txt folder/deep/up; ln -s "$(printf 'target/%.0s' $(seq 1 40))end" far
  mv many/file-nr-7 many/größe.txt; echo full > fourteen-bytes; sync
  # Blocks written far apart and out of order, so that the file lies in many pieces; then lengths around the block sizes.
  for i in $(seq 0 60); do dd if=/files/noise.bin of=pieces.bin bs=1024 seek=$((i * 37 % 61 * 2)) skip=$((i % 40)) count=1 conv=notrunc 2>/dev/null; done
  for n in 1 511 512 513 1024 2049 5120 5121 10240 10241 20480 20481; do head -c $n /files/noise.bin > tail-$n; done
  # Holes at the start, in the middle and at the end; one block where the third kind of pointer block is used.
  for at in 40000 700000; do dd if=/files/words.txt of=holes.bin bs=1 seek=$at count=5000 conv=notrunc 2>/dev/null; done; truncate -s 900000 holes.bin
  echo distant | dd of=distant.bin bs=1 seek=${1:-70000000} conv=notrunc 2>/dev/null
  rm many/file-nr-2? gone.bin; mkfifo pipe; mknod device c 4 65; mknod disk b 8 1; chown 7:8 short.txt; chmod 600 short.txt; sync; cd /
}
case $V in
  check) mnt rw; manifest MANIFEST
    mnt rw; if mkdir /mnt/new; then for i in $(seq 1 6); do head -c 30000 /files/noise.bin > /mnt/new/$i || echo "ROOM $i"; echo $i > /mnt/new/s$i || echo "ROOM s$i"; done; rm /mnt/new/3; else echo "ROOM new"; fi; manifest AFTER
    # Fill what is free, give it back, and see that all is as before: this walks the whole free list.
    mnt rw; cat /dev/zero > /mnt/fill 2>/dev/null; echo "FILL $(stat -c %s /mnt/fill)"; rm /mnt/fill; rm -r /mnt/new; manifest LAST;;
  read) mnt ro; manifest MANIFEST;;
  *-512-*) mnt rw; tree 2000000; manifest MANIFEST;;
  *-2048-*) mnt rw; tree 600000000; manifest MANIFEST;;
  *) mnt rw; tree; manifest MANIFEST;;
esac
while read -r l; do echo "KMSG $l"; done < <(dmesg 2>/dev/null)
echo GUEST DONE; sync; echo o > /proc/sysrq-trigger; sleep 5
GUEST
chmod +x $R/init; (cd $R; find . | cpio -o -H newc --quiet) | gzip -1 > init.gz; rm -rf "$R"
fi
vm() { # <name> <volume> <image>
  timeout 50 qemu-system-x86_64 -enable-kvm -cpu host -m 512M -smp 1 -kernel "$KROOT/boot/vmlinuz-$KV" -initrd init.gz \
    -append "console=ttyS0 loglevel=5 panic=1 rdinit=/init fstype=$(case $1 in *coh*) echo coh;; *v7*) echo v7;; *) echo sysv;; esac) volume=$2" -nographic -no-reboot -drive "file=$3,format=raw,if=virtio,cache=unsafe,file.locking=off" </dev/null | tr -d '\r' > $1.log || :
  grep -aq "GUEST DONE" $1.log || { echo "$1: did not finish, see $1.log"; return 1; }
  ! grep -a "GUEST FAILED\|ROOM\|KMSG.*\(sysv_\|oldfs\|SysV\|VFS:\|read-only\|EXT\)" $1.log | grep -v "VFS: \(Found\|Mounted\|Disk quotas\)" | sed "s/^/$1: /;s/KMSG \[[^]]*\] //" | sort | uniq -c | head -${LINES_MAX:-6} | grep . || return 1
}
part() { sed -n "/^$1\$/,/^END\$/p" $2.log | sed '1d;$d'; }
one() {
  if [ $JOB = make ]; then IFS=- read -r t b o <<< "$1"; python3 "$HERE/make-empty.py" $1.raw $t $b $((${BYTES:-3145728} / b)) 512 $o; vm $1 $1 $1.raw || :
    part MANIFEST $1 > img/$1.manifest; mv $1.raw img/$1.img; echo "$1: $(wc -l < img/$1.manifest) entries"
  else local n; n=check-$(basename $1 .img); cp --reflink=auto $1 $n.raw; vm $n ${MODE:-check} $n.raw || true
    part MANIFEST $n > $n.before; part AFTER $n | grep -v ' new\(/\|$\)' > $n.after; part LAST $n > $n.last
    cmp -s $n.before $n.after && cmp -s $n.before $n.last || echo "$n: writing to it changed what was there"; echo "$n: $(wc -l < $n.before) entries, $(grep -a ^FILL $n.log || :)"; fi
}
export -f vm one part; export JOB
printf '%s\n' "$@" | xargs -P 8 -I{} bash -c 'one {}'
