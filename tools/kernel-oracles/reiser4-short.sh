#!/bin/bash
# Builds the Reiser4 short-key oracle (docs/REISER4-NATIVE-PROFILE.md, "Short keys") into <out>:
#
#   <out>/bzImage      Linux 5.10.2 + reiser4-for-5.10.2 (format 4.0.2), REISER4_LARGE_KEY=0,
#                      Reiser4 and virtio built in
#   <out>/progs/sbin   reiser4progs 1.2.2 on libaal 1.0.7, able to format and check short-key volumes
#
#   reiser4-short.sh <out> [work-dir]
#
# The GPL sources are downloaded here and never committed. The local oracle changes are the
# scripted edits below, each described by what it does:
#   * fs/reiser4/reiser4.h: REISER4_LARGE_KEY 1 -> 0, the module's own compile-time switch to short keys;
#   * reiser4progs' cde40 item: the two accessors of an entry's ordering word yield 0 under the
#     short-key policy (3) instead of reading through the address of a field that layout lacks;
#   * reiser4progs' configure: the libaal version probe links without -static, since libaal
#     installs no static archive;
#   * the kernel's host tools: see host_tool_tweaks in common.sh.
# Needs: gcc-12 make flex bison bc libelf-dev libssl-dev perl curl xz-utils
#        uuid-dev libncurses-dev libreadline-dev autoconf automake libtool pkg-config
. "$(dirname "$(readlink -f "$0")")/common.sh"

OUT=$(mkdir -p "$1" && cd "$1" && pwd)
WORK=${2:-$(mktemp -d)}
mkdir -p "$WORK"
DL=$WORK/dl

fetch linux-5.10.2.tar.xz 3b84e13abae26af17ebccc4d7212f5843a991127a73a320848d5c6942ef781a2 \
  https://cdn.kernel.org/pub/linux/kernel/v5.x/linux-5.10.2.tar.xz
fetch reiser4-for-5.10.2.patch.gz 2f7a9e61c2159276d291dd1eae9dfd381fbd5b7e81c6af72ce8fb32dddc860f3 \
  "https://sourceforge.net/projects/reiser4/files/reiser4-for-linux-5.x/reiser4-for-5.10.2.patch.gz/download" \
  "https://downloads.sourceforge.net/project/reiser4/reiser4-for-linux-5.x/reiser4-for-5.10.2.patch.gz"
fetch libaal_1.0.7.orig.tar.gz 7c8568869d8f54268d690455278cdf5bc9ae9228aa33706017c570bbdaab9891 \
  http://deb.debian.org/debian/pool/main/liba/libaal/libaal_1.0.7.orig.tar.gz
fetch reiser4progs_1.2.2.orig.tar.gz 1ddf462f88c50e869c5b2a08d9769c9929b8ec5eef47bb7427f8988a07a5bdbe \
  http://deb.debian.org/debian/pool/main/r/reiser4progs/reiser4progs_1.2.2.orig.tar.gz

# ── kernel ──────────────────────────────────────────────────────────────
K=$WORK/linux-5.10.2
if [ ! -d "$K" ]; then
  tar xJf "$DL/linux-5.10.2.tar.xz" -C "$WORK"
  zcat "$DL/reiser4-for-5.10.2.patch.gz" | patch -s -p1 -d "$K"
fi
sed -i 's|^#define REISER4_LARGE_KEY (1)|#define REISER4_LARGE_KEY (0)|' "$K/fs/reiser4/reiser4.h"
grep -q '^#define REISER4_LARGE_KEY (0)' "$K/fs/reiser4/reiser4.h" || { echo "REISER4_LARGE_KEY switch not found" >&2; exit 1; }
host_tool_tweaks "$K"
kernel_config "$K" -e REISER4_FS -d REISER4_DEBUG -e CRYPTO_CRC32C -e ZSTD_COMPRESS -e ZSTD_DECOMPRESS \
  -e LZO_COMPRESS -e LZO_DECOMPRESS -e ZLIB_DEFLATE -e ZLIB_INFLATE
grep -q '^CONFIG_REISER4_FS=y' "$K/.config" || { echo "Reiser4 is not built in" >&2; exit 1; }
build_bzimage "$K" "$OUT/bzImage"

# ── reiser4progs on libaal ──────────────────────────────────────────────
P=$OUT/progs
autotools() { # <dir>: a configure script, generated when the tarball has none
  [ -x "$1/configure" ] || (cd "$1" && autoreconf -fi > /dev/null 2>&1)
}
mkdir -p "$WORK/libaal" "$WORK/reiser4progs"
tar xzf "$DL/libaal_1.0.7.orig.tar.gz" -C "$WORK/libaal" --strip-components=1
tar xzf "$DL/reiser4progs_1.2.2.orig.tar.gz" -C "$WORK/reiser4progs" --strip-components=1
autotools "$WORK/libaal"
(cd "$WORK/libaal" && CFLAGS="-g -O0 -fcommon" ./configure --prefix="$P" --enable-static > ../libaal-configure.log 2>&1 \
  && make -j"$JOBS" > ../libaal-make.log 2>&1 && make install > /dev/null)

R=$WORK/reiser4progs
autotools "$R"
sed -i 's/CFLAGS="$CFLAGS -static"/CFLAGS="$CFLAGS"/' "$R/configure"
perl -0pi -e 's/LE64_TO_CPU\(get_unaligned\(\(d64_t \*\)(ob|ha)_ord\(\1, pol\)\)\)/((pol == 3) ? 0 : LE64_TO_CPU(get_unaligned((d64_t *)$1_ord($1, pol))))/g' \
  "$R/plugin/item/cde40/cde40.h"
[ "$(grep -c '(pol == 3) ? 0' "$R/plugin/item/cde40/cde40.h")" -ge 2 ] || { echo "cde40 ordering accessors not found" >&2; exit 1; }
(cd "$R" && CFLAGS="-g -O0 -fcommon" PKG_CONFIG_PATH="$P/lib/pkgconfig" CPPFLAGS="-I$P/include" \
  LDFLAGS="-L$P/lib -Wl,-rpath,$P/lib" LD_LIBRARY_PATH="$P/lib" \
  ./configure --prefix="$P" --enable-static > ../reiser4progs-configure.log 2>&1 \
  && make -j"$JOBS" > ../reiser4progs-make.log 2>&1 && make install > /dev/null)

# ── smoke: a short-key volume formats and checks consistent ─────────────
img=$WORK/short.img
rm -f "$img"; truncate -s 16M "$img"
"$P/sbin/mkfs.reiser4" -fffy -o key=key_short "$img" > /dev/null
"$P/sbin/fsck.reiser4" --check -y "$img" 2>&1 | tee "$WORK/fsck.log" | grep -q "FS is consistent" \
  || { cat "$WORK/fsck.log" >&2; exit 1; }
grep -q SHORT "$WORK/fsck.log" || { echo "fsck.reiser4 did not see short keys" >&2; exit 1; }
echo "reiser4-short: $(ls -l "$OUT/bzImage" | awk '{print $5}') byte kernel, progs in $P/sbin"
