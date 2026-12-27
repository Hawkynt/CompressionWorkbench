#!/bin/bash
# Builds the linux-tux3 kernel oracle (docs/TUX3-ON-DISK.md, "Kernel oracle") into <out>/bzImage:
# linux-tux3, branch hirofumi, commit e1c4179dd161 (Linux 5.16 with fs/tux3), Tux3 and virtio
# built in.
#
#   tux3-kernel.sh <out> [work-dir]
#
# The GPL source is fetched here by its commit (git pins the content) and never committed; the
# only local changes are the build-only host-tool tweaks in common.sh.
# Needs: gcc-12 make flex bison bc libelf-dev libssl-dev perl git
. "$(dirname "$(readlink -f "$0")")/common.sh"

REV=e1c4179dd16117532d9285caeb9a0b4acd6cbc07
OUT=$(mkdir -p "$1" && cd "$1" && pwd)
WORK=${2:-$(mktemp -d)}
K=$WORK/linux-tux3
if [ ! -d "$K/fs/tux3" ]; then
  git init -q "$K"
  git -C "$K" fetch -q --depth 1 https://github.com/OGAWAHirofumi/linux-tux3.git "$REV"
  git -C "$K" -c advice.detachedHead=false checkout -q FETCH_HEAD
fi
host_tool_tweaks "$K"
kernel_config "$K" -e TUX3
grep -q '^CONFIG_TUX3=y' "$K/.config" || { echo "Tux3 is not built in" >&2; exit 1; }
build_bzimage "$K" "$OUT/bzImage"
echo "tux3-kernel: $(ls -l "$OUT/bzImage" | awk '{print $5}') byte kernel"
