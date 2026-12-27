#!/bin/bash
export PATH=/bin LVM_SUPPRESS_FD_WARNINGS=1 DM_DISABLE_UDEV=1
mount -t proc p /proc; mount -t sysfs s /sys; mount -t devtmpfs d /dev 2>/dev/null; mount -t tmpfs t /run; mkdir -p /run/lock/lvm
while read m; do insmod /mod/$m; done < /modorder
echo 'devices { use_devicesfile=0 } activation { udev_sync=0 udev_rules=0 monitoring=0 raid_region_size=128 mirror_region_size=128 } backup { backup=0 archive=0 }' > /etc/lvm/lvm.conf
# pattern <dev> <tag>: every 512-byte sector says which volume and sector it is
pattern(){ local n; n=$(blockdev --getsz $1); awk -v n=$n -v t=$2 'BEGIN{for(i=0;i<n;i++){s=sprintf("%s sector %d ",t,i);printf "%-511s\n",s}}' | dd of=$1 bs=1M iflag=fullblock conv=fsync status=none; }
waitsync(){ local i; for i in $(seq 200); do [ "$(lvm lvs --noheadings -o copy_percent $1 | tr -d ' ')" = 100.00 ] && return; sleep 0.1; done; echo "NOT IN SYNC $1"; }
sums(){ local d; for d in $(lvm lvs --noheadings -o lv_path $1); do echo "SUM $d $(blockdev --getsize64 $d) $(sha256sum < $d | head -c 64)"; done; }
exec 2>&1
set -x
# --- one disk: vgone, a filesystem, a volume in two pieces, metadata that wraps its area
lvm pvcreate -q --metadatasize 64k --dataalignment 64k /dev/vda
lvm vgcreate -q -s 64k vgone /dev/vda
lvm lvcreate -qy -L 3m -n root vgone
lvm lvcreate -qy -L 256k -n gap vgone
lvm lvcreate -qy -L 256k -n my-data vgone
lvm lvextend -qy -L +512k vgone/gap
pattern /dev/vgone/gap gap; pattern /dev/vgone/my-data my-data
mkfs.ext4 -q -b 1024 -O ^has_journal -m 0 /dev/vgone/root
mount /dev/vgone/root /mnt; mkdir /mnt/etc; echo lvmhost > /mnt/etc/hostname; seq 1 20000 > /mnt/numbers.txt; umount /mnt
set +x
# until the metadata text runs over the end of its circular buffer
u64(){ od -An -t u8 -j $1 -N 8 /dev/vda | tr -d ' '; }
i=0; while blockdev --flushbufs /dev/vda; [ $(( $(u64 4136) + $(u64 4144) )) -le $(u64 4128) ] && [ $i -lt 200 ]; do i=$((i+1)); lvm vgchange -q --addtag tag$((i%30)) vgone >/dev/null 2>&1; [ $((i%30)) = 29 ] && for t in $(seq 0 29); do lvm vgchange -q --deltag tag$t vgone >/dev/null 2>&1; done; done
echo "WRAP after $i: $(u64 4136) $(u64 4144) of $(u64 4128)"
set -x
# --- three to five disks: vgmany, every layout
lvm pvcreate -q --metadatasize 128k --dataalignment 64k /dev/vdb /dev/vdc /dev/vdd /dev/vde /dev/vdf
lvm vgcreate -q -s 64k vgmany /dev/vdb /dev/vdc /dev/vdd /dev/vde /dev/vdf
lvm lvcreate -qy -l 5 -n first vgmany /dev/vdb
lvm lvcreate -qy -l 7 -n span vgmany /dev/vdb
lvm lvextend -qy -l +6 vgmany/span /dev/vdc
lvm lvcreate -qy -i 3 -I 8k -l 9 -n striped vgmany
lvm lvcreate -qy --type mirror -m 1 --mirrorlog core -l 6 -n oldmirror vgmany
lvm lvcreate -qy --type raid0 -i 3 -I 8k -l 9 -n r0 vgmany
lvm lvcreate -qy --type raid0_meta -i 2 -I 4k -l 8 -n r0m vgmany
lvm lvcreate -qy --type raid1 -m 1 -l 8 -n r1 vgmany
lvm lvcreate -qy --type raid4 -i 3 -I 4k -l 9 -n r4 vgmany
for t in raid5_ls raid5_la raid5_rs raid5_ra raid5_n; do lvm lvcreate -qy --type $t -i 3 -I 8k -l 12 -n $t vgmany; done
for t in raid6_zr raid6_nr raid6_nc raid6_n_6 raid6_ls_6 raid6_la_6 raid6_rs_6 raid6_ra_6; do lvm lvcreate -qy --type $t -i 3 -I 8k -l 12 -n $t vgmany; done
lvm lvcreate -qy --type raid10 -i 2 -m 1 -I 8k -l 8 -n r10 vgmany
lvm lvcreate -qy --type zero -l 3 -n zeros vgmany
lvm lvcreate -qy --type error -l 2 -n broken vgmany
for v in oldmirror r1 r4 raid5_ls raid5_la raid5_rs raid5_ra raid5_n raid6_zr raid6_nr raid6_nc raid6_n_6 raid6_ls_6 raid6_la_6 raid6_rs_6 raid6_ra_6 r10; do waitsync vgmany/$v; done
for v in first span striped oldmirror r0 r0m r1 r4 raid5_ls raid5_la raid5_rs raid5_ra raid5_n raid6_zr raid6_nr raid6_nc raid6_n_6 raid6_ls_6 raid6_la_6 raid6_rs_6 raid6_ra_6 r10; do pattern /dev/vgmany/$v $v; done
# r1f: image 0 fails, the array carries on with image 1, image 0 keeps the old sectors
lvm lvcreate -qy --type raid1 -m 1 -l 8 -n r1f vgmany; waitsync vgmany/r1f; pattern /dev/vgmany/r1f before
T=$(dmsetup table vgmany-r1f_rimage_0)
echo "$T" | (read a b c; dmsetup reload vgmany-r1f_rimage_0 --table "0 $b error"); dmsetup suspend --noflush vgmany-r1f_rimage_0; dmsetup resume vgmany-r1f_rimage_0
pattern /dev/vgmany/r1f after; dmsetup status vgmany-r1f
dmsetup reload vgmany-r1f_rimage_0 --table "$T"; dmsetup suspend --noflush vgmany-r1f_rimage_0; dmsetup resume vgmany-r1f_rimage_0
# r5f: the same in a raid5, where the old image has to be rebuilt from parity
lvm lvcreate -qy --type raid5 -i 2 -I 8k -l 8 -n r5f vgmany; waitsync vgmany/r5f; pattern /dev/vgmany/r5f before
T=$(dmsetup table vgmany-r5f_rimage_1)
echo "$T" | (read a b c; dmsetup reload vgmany-r5f_rimage_1 --table "0 $b error"); dmsetup suspend --noflush vgmany-r5f_rimage_1; dmsetup resume vgmany-r5f_rimage_1
pattern /dev/vgmany/r5f after; dmsetup status vgmany-r5f
dmsetup reload vgmany-r5f_rimage_1 --table "$T"; dmsetup suspend --noflush vgmany-r5f_rimage_1; dmsetup resume vgmany-r5f_rimage_1
# --- snapshots and thin volumes: vgthin on one disk
lvm pvcreate -q --metadatasize 128k --dataalignment 64k /dev/vdg
lvm vgcreate -q -s 64k vgthin /dev/vdg
lvm lvcreate -qy -L 1m -n base vgthin; pattern /dev/vgthin/base base
lvm lvcreate -qy -s -c 4k -L 512k -n snap vgthin/base
echo changed-origin | dd of=/dev/vgthin/base bs=512 seek=100 conv=notrunc,fsync,sync status=none
echo changed-snap | dd of=/dev/vgthin/snap bs=512 seek=900 conv=notrunc,fsync,sync status=none
lvm lvcreate -qy --type thin-pool -c 64k -L 24m --poolmetadatasize 2m -Zy -n pool vgthin
lvm lvcreate -qy -V 40m -T vgthin/pool -n thin1
set +x
# 300 mapped chunks: more than one btree leaf holds; every second chunk stays a hole
for i in $(seq 0 299); do printf '%-511s\n' "thin1 chunk $i" | dd of=/dev/vgthin/thin1 bs=512 seek=$((i*256+i%128)) conv=notrunc status=none; done; sync
set -x
lvm lvcreate -qy -s -n thinsnap vgthin/thin1 -kn
printf '%-511s\n' "after the snapshot" | dd of=/dev/vgthin/thin1 bs=512 seek=256 conv=notrunc,fsync status=none
printf '%-511s\n' "in the snapshot" | dd of=/dev/vgthin/thinsnap bs=512 seek=384 conv=notrunc,fsync status=none
lvm lvcreate -qy -l 6 -n ext vgthin; pattern /dev/vgthin/ext ext; lvm lvchange -qy -an vgthin/ext; lvm lvchange -qy -pr vgthin/ext
lvm lvcreate -qy -s --thinpool vgthin/pool -n extthin vgthin/ext -kn
printf '%-511s\n' "over the external origin" | dd of=/dev/vgthin/extthin bs=512 seek=130 conv=notrunc,fsync status=none
lvm lvchange -qy -ay vgthin/ext
lvm lvs -a -o lv_name,segtype,lv_size,devices
set +x
for g in vgone vgmany vgthin; do sums $g; done
sync; lvm vgchange -q -an vgone vgmany vgthin
for g in vgone vgmany vgthin; do lvm vgcfgbackup -f /tmp/$g $g >/dev/null; done
cat /tmp/vgthin
echo DONE; sync; poweroff -f
