#!/bin/bash
# Regenerates the reference images of this folder and their manifests. Documentation, not a build
# input. Needs f2fs-tools, xfsprogs, e2fsprogs, attr, qemu, cpio, zstd, python3 and a kernel with
# virtio built in and F2FS built in or as a module; no root: the kernel runs in a virtual machine
# whose initramfs holds the host's own programs.
#   generate-in-vm.sh <work folder> [all]
# "all" makes further volumes, which are not checked in, and leaves everything in <work folder>/img.
set -euo pipefail
OUT=$(cd "$(dirname "$0")" && pwd); WORK=$1; ALL=${2:-}; KV=$(uname -r)
mkdir -p "$WORK"; cd "$WORK"; R=root-$$; mkdir -p $R/{bin,proc,sys,dev,etc,mnt,files,usr,mod} img; ln -s bin $R/usr/bin; ln -s /proc/mounts $R/etc/mtab
PATH=/usr/bin:/usr/sbin
for p in bash mount umount mkdir ls cat cp rm mv ln dd sync sha256sum sort find stat truncate sleep readlink seq cut insmod chattr \
         mkfs.f2fs xfs_io setfattr mkfifo; do cp -L "$(type -P $p)" $R/bin/; done
ldd $R/bin/* 2>/dev/null | grep -oE '/[^ ]+\.so[^ ]*' | sort -u | while read -r l; do mkdir -p "$R$(dirname "$l")"; cp -L "$l" "$R$l"; done
: > $R/mod/order
modprobe -S "$KV" --show-depends f2fs | awk '$1=="insmod"{print $2}' | while read -r k; do
  b=$(basename "$k" .zst); zstd -q -d "$k" -o $R/mod/$b; echo "$b" >> $R/mod/order; done

python3 - $R/files <<'PY'
import random, sys
r = random.Random(7); w = [b'alpha ', b'beta ', b'gamma ', b'delta\n', b'extent ', b'node ']
open(sys.argv[1] + '/words.txt', 'wb').write(b''.join(r.choice(w) for _ in range(40000)))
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
x() { "$@" || echo "GUEST FAILED: $*"; }
mk() { x mkfs.f2fs -q -f "$@"; }
manifest() { # one line per entry: SHA-256, "link" or "dir"; size or target; path
  x umount /mnt; x mount -t f2fs -o ro /dev/vda /mnt; echo "MANIFEST"
  (cd /mnt; find . -type f -printf 'f %P\n' -o -type l -printf 'l %P\n' -o -type d -printf 'd %P\n' | sort | while read -r t p; do
    case $t in
      f) echo "$(sha256sum "$p" | cut -d' ' -f1) $(stat -c %s "$p") $p";;
      l) echo "link $(readlink "$p") $p";;
      d) [ -n "$p" ] && echo "dir 0 $p";;
    esac; done)
  echo "END"; x umount /mnt
}
tree() { # several checkpoints, so that both copies of the tables and the journals are in use
  cd /mnt; mkdir folder folder/deep empty many; cp /files/words.txt folder; echo short > short.txt; : > empty.txt; cp /files/noise.bin . ; cp /files/noise.bin gone.bin
  for i in $(seq 1 ${1:-300}); do echo $i > many/a-rather-long-file-name-number-$i.txt; [ $((i % 60)) = 0 ] && sync; done
  ln noise.bin hard.bin; ln noise.bin folder/deep/hard.bin; ln -s folder/words.txt link; ln -s "$(printf 'v%.0s' $(seq 1 3900))" longlink
  mv many/a-rather-long-file-name-number-7.txt many/größe.txt; rm many/a-rather-long-file-name-number-2?.txt gone.bin; sync
  dd if=/files/noise.bin of=folder/words.txt bs=1 seek=50000 count=3000 conv=notrunc 2>/dev/null; sync
  # Holes at the start, in the middle and at the end; blocks reached through one and two levels of nodes.
  for at in 40000 4000000 9000000 13000000; do dd if=/files/words.txt of=holes.bin bs=1 seek=$at count=5000 conv=notrunc 2>/dev/null; done; truncate -s 14000000 holes.bin
  x xfs_io -f -c "falloc 0 300000" -c "pwrite -q 40960 12288" -c "falloc -k 300000 100000" reserved.bin
  cp noise.bin punched.bin; x xfs_io -c "fpunch 20000 40000" punched.bin; sync; cd /
}
case $V in
  tree) mk /dev/vda; x mount -t f2fs /dev/vda /mnt; tree; mkfifo /mnt/pipe; rm /mnt/pipe; manifest;;
  attributes) mk -O extra_attr,inode_checksum,sb_checksum,inode_crtime,flexible_inline_xattr,quota,project_quota,lost_found,casefold -C utf8 /dev/vda
    x mount -t f2fs -o inline_xattr,inline_xattr_size=40 /dev/vda /mnt; tree 60; cd /mnt; x setfattr -n user.note -v value short.txt
    x setfattr -n user.long -v "$(printf 'w%.0s' $(seq 1 3000))" folder/words.txt; mkdir Fold; x chattr +F Fold; echo a > Fold/Grün.TXT; cp /files/words.txt Fold/B; cd /; manifest;;
  compressed) mk -O extra_attr,inode_checksum,compression /dev/vda
    for a in lz4 zstd lzo; do o=; [ $a = zstd ] && o=,compress_chksum,compress_log_size=4
      x mount -t f2fs -o compress_algorithm=$a,compress_extension=*$o /dev/vda /mnt; mkdir /mnt/$a; cd /mnt/$a; cp /files/* .; sync
      dd if=/files/noise.bin of=words.txt bs=1 seek=70000 count=20000 conv=notrunc 2>/dev/null
      dd if=/files/words.txt of=holes.bin bs=1000 seek=300 count=90 2>/dev/null; truncate -s 600000 holes.bin; cd /; sync; [ $a = lzo ] || x umount /mnt; done; manifest;;
  synced) mk /dev/vda; x mount -t f2fs /dev/vda /mnt; echo old > /mnt/old.txt; sync
    echo synced > /mnt/synced.txt; x xfs_io -c fsync /mnt/synced.txt; dd if=/dev/vda of=/dev/vdb bs=1M 2>/dev/null; umount /mnt; dd if=/dev/vdb of=/dev/vda bs=1M 2>/dev/null; echo MANIFEST; echo END;;
  mounted) mk /dev/vda; x mount -t f2fs /dev/vda /mnt; tree 100; cp /files/words.txt /mnt/later; sync; dd if=/dev/vda of=/dev/vdb bs=1M 2>/dev/null; manifest; dd if=/dev/vdb of=/dev/vda bs=1M 2>/dev/null;;
  lzorle) mk -O extra_attr,compression /dev/vda; x mount -t f2fs -o compress_algorithm=lzo-rle,compress_extension=* /dev/vda /mnt; cp /files/* /mnt; manifest;;
  noinline) mk /dev/vda; x mount -t f2fs -o noinline_data,noinline_dentry,noinline_xattr /dev/vda /mnt; tree 100; manifest;;
  bitmap) mk -i /dev/vda; x mount -t f2fs /dev/vda /mnt; tree 1500; manifest;;
  sections) mk -s 4 -z 2 /dev/vda; x mount -t f2fs /dev/vda /mnt; tree 100; manifest;;
  lfs) mk /dev/vda; x mount -t f2fs -o mode=lfs /dev/vda /mnt; tree 100; manifest;;
  full) mk /dev/vda; x mount -t f2fs /dev/vda /mnt; for i in $(seq 1 700); do cp /files/noise.bin /mnt/n$i 2>/dev/null || break; done; sync; rm -f /mnt/n*[13579]; sync
    for i in $(seq 1 400); do cp /files/words.txt /mnt/w$i 2>/dev/null || { rm -f /mnt/w$i; break; }; done; manifest;;
  huge) mk /dev/vda; x mount -t f2fs /dev/vda /mnt; tree 20; echo end | dd of=/mnt/huge bs=1 seek=9000000000 2>/dev/null; manifest;;
  devices) mk -c /dev/vdb /dev/vda; x mount -t f2fs /dev/vda /mnt; tree 60; for i in $(seq 1 600); do cp /files/noise.bin /mnt/n$i 2>/dev/null; done; manifest;;
esac
echo GUEST DONE; sync; echo o > /proc/sysrq-trigger; sleep 5
GUEST
chmod +x $R/init; (cd $R; find . | cpio -o -H newc --quiet) | zstd -q -3 -f -o init.zst; rm -rf "$R"

vm() { # one machine for each volume, side by side
  local size=64M; [ $1 = sections ] && size=512M
  rm -f $1.img $1.2; truncate -s $size $1.img $1.2
  timeout 100 qemu-system-x86_64 -enable-kvm -cpu host -m 768M -smp 1 -kernel "/usr/lib/modules/$KV/vmlinuz" -initrd init.zst \
    -append "console=ttyS0 quiet panic=1 rdinit=/init volume=$1" -nographic -no-reboot \
    -drive "file=$1.img,format=raw,if=virtio,cache=unsafe" -drive "file=$1.2,format=raw,if=virtio,cache=unsafe" </dev/null | tr -d '\r' > $1.log
  grep -aq "GUEST DONE" $1.log && ! grep -a "GUEST FAILED\|not found" $1.log || { echo "$1: see $1.log"; return 1; }
  sed -n '/^MANIFEST$/,/^END$/p' $1.log | sed '1d;$d' > img/$1.manifest
  if [ $1 = devices ]; then mv $1.2 img/devices.second; else rm $1.2; fi
  mv $1.img img/$1.img
  [ $1 = devices ] || fsck.f2fs --dry-run img/$1.img > img/$1.check 2>&1 || { echo "fsck.f2fs refuses $1"; return 1; }
}
vm tree & vm attributes & vm compressed & vm synced & wait
if [ "$ALL" = all ]; then vm mounted & vm lzorle & vm noinline & vm bitmap & wait; vm sections & vm lfs & vm full & vm huge & vm devices & wait; exit; fi
for v in tree attributes compressed synced; do
  gzip -9 -n -c img/$v.img > "$OUT/$v.img.gz" & [ $v = synced ] || cp img/$v.manifest "$OUT/"
done; wait
