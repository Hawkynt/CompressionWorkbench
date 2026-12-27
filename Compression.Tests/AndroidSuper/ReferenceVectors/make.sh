#!/bin/bash
# make.sh [directory holding lpmake, lpadd, lpunpack]: rebuilds the images in this directory with AOSP's own tools.
set -e
out=$(cd "$(dirname "$0")" && pwd); tools=${1:+$(cd "$1" && pwd)/}
work=$(mktemp -d); trap 'rm -rf "$work"' EXIT; cd "$work"

# part NAME BLOCKS: every 4 KiB block repeats one line naming the partition and the block
part() { awk -v n="$1" -v b="$2" 'BEGIN { ORS=""; for (i = 0; i < b; ++i) { l = sprintf("%s %06d\n", n, i); s = ""; while (length(s) < 4096) s = s l; print substr(s, 1, 4096) } }' > "$1.img"; }
part system_a 300; part vendor_a 40; part odm_a 3; part big 400; part system 20; part vendor 300

mk() { "${tools}lpmake" -m 65536 "$@" 2>/dev/null; }

# basic: groups, an empty partition, attributes; size computed by lpmake
mk -d auto -s 2 -g main_a:3145728 -g main_b:0 -p system_a:readonly:1228800:main_a -p vendor_a:none:163840:main_a \
  -p product_b:readonly:0:main_b -p odm_a:readonly:12288 -i system_a=system_a.img -i vendor_a=vendor_a.img -i odm_a=odm_a.img -o basic.img

# room: the same partitions on 8 MiB; replaced: vendor_a swapped for one that needs two extents; added: one more partition
mk -d 8388608 -s 2 -p system_a:readonly:1228800 -p vendor_a:readonly:163840 -p odm_a:readonly:12288 \
  -i system_a=system_a.img -i vendor_a=vendor_a.img -i odm_a=odm_a.img -o room.img
cp room.img replaced.img; "${tools}lpadd" --readonly --replace replaced.img vendor_a default big.img
cp room.img added.img; "${tools}lpadd" added.img extra default vendor_a.img

# virtualab: 1.2 header with the virtual A/B flag, three slots (lpmake no longer writes slot-suffixed names)
mk -d auto -s 3 --virtual-ab -g main:0 -p system:readonly:81920:main -i system=system.img -o virtualab.img

# empty: super_empty.img, metadata without contents
mk -d 8388608 -s 2 -p system_a:readonly:1228800 -p vendor_a:readonly:163840 -o empty.img

# split: a retrofit device whose logical partitions span two physical ones
mkdir split; mk --device system:2097152:65536:0 --device vendor:2097152:65536:0 --super-name system -s 1 -p system:readonly:81920 -p vendor:readonly:1228800 -p tail:readonly:1024000 \
  -i system=system.img -i vendor=vendor.img -o split

for i in basic room replaced added virtualab empty; do gzip -9nc $i.img > "$out/$i.img.gz"; done
for i in split/super_*.img; do gzip -9nc "$i" > "$out/$(basename "$i").gz"; done
sha256sum *.img split/*.img
