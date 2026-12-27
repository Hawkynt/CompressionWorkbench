#!/bin/bash
# mkinitrd.sh <init-script> <out>
set -euo pipefail
R=$PWD/root; rm -rf "$R"; mkdir -p $R/{bin,dev,proc,sys,run,tmp,etc/lvm,mnt,var/lock/lvm,run/lock/lvm}
ln -s bin $R/sbin; mkdir -p $R/usr; ln -s ../bin $R/usr/bin; ln -s ../bin $R/usr/sbin; ln -s ../lib $R/usr/lib; ln -s ../lib $R/usr/lib64; mkdir $R/lib; ln -s lib $R/lib64
add(){ local b; b=$(PATH=/usr/bin command -v $1); cp -L $b $R/bin/$1; ldd $b 2>/dev/null | grep -o '/[^ ]*' | while read l; do cp -nL $l $R/lib/ ; done; }
for b in bash lvm dmsetup mount umount mkfs.ext4 sha256sum cat ls mkdir sleep dd cp sync insmod thin_check cache_check blockdev grep seq awk mknod head tr od touch rm poweroff; do add $b; done
cp -L /usr/lib/ld-linux-x86-64.so.2 $R/lib/
K=7.3.11-arch1-2; : > $R/modorder
mkdir $R/mod
for m in dm_mod dm_raid raid0 raid1 raid10 raid456 dm_mirror dm_snapshot dm_thin_pool dm_zero; do modprobe -S $K --show-depends $m; done | awk '/^insmod/{print $2}' | awk '!s[$0]++' | while read f; do n=$(basename $f .zst); zstd -qdf $f -o $R/mod/$n; echo $n >> $R/modorder; done
cp $1 $R/init; chmod +x $R/init
(cd $R && find . | cpio -o -H newc --quiet) | gzip -1 > $2
