# Sourced by the kernel-oracle build scripts. Nothing GPL is kept in this repository: every source
# is downloaded at build time and checked against the SHA-256 recorded here or in the caller.

set -euo pipefail

JOBS=${JOBS:-$(nproc)}
KCC=${KCC:-gcc-12}

# fetch <file> <sha256> <url>... : downloads into $DL (first URL that answers), then checks the sum.
fetch() {
  local file=$1 sum=$2
  shift 2
  mkdir -p "$DL"
  if [ ! -s "$DL/$file" ]; then
    local url
    for url in "$@"; do
      curl -fsSL --retry 5 --retry-all-errors --retry-delay 10 --connect-timeout 30 -A "Wget/1.21" -o "$DL/$file.part" "$url" && break
      rm -f "$DL/$file.part"
    done
    [ -s "$DL/$file.part" ] || { echo "fetch: no source answered for $file" >&2; return 1; }
    mv "$DL/$file.part" "$DL/$file"
  fi
  echo "$sum  $DL/$file" | sha256sum -c --quiet - || { echo "fetch: $file does not match its recorded SHA-256" >&2; return 1; }
}

# kernel_config <tree> <options...> : defconfig plus the QEMU guest fragment, then the given
# scripts/config switches; -e/-d pairs as scripts/config takes them.
kernel_config() {
  local tree=$1
  shift
  # A rerun keeps the configuration, so an interrupted build resumes instead of starting over.
  [ -f "$tree/.config" ] && return 0
  make -C "$tree" CC="$KCC" HOSTCC="$KCC" defconfig > /dev/null
  make -C "$tree" CC="$KCC" HOSTCC="$KCC" kvm_guest.config > /dev/null
  "$tree/scripts/config" --file "$tree/.config" "$@" \
    -e VIRTIO_BLK -e VIRTIO_PCI -e DEVTMPFS -e DEVTMPFS_MOUNT -e BLK_DEV_INITRD \
    -d DEBUG_INFO -d DRM -d SOUND -d WLAN -d WIRELESS -d USB_SUPPORT -d HID -d NETFILTER
  make -C "$tree" CC="$KCC" HOSTCC="$KCC" olddefconfig > /dev/null
}

# host_tool_tweaks <tree> : two build-only changes that let an older kernel's host tools build
# with a current toolchain. objtool and libsubcmd stop treating compiler warnings as errors, and
# objtool treats an object file without a symbol table as having no symbols (as later kernels do)
# instead of failing the build. Neither touches what goes into the kernel image.
host_tool_tweaks() {
  local tree=$1
  sed -i 's/-Werror //; s/ -Werror$//; s/-Werror$//' "$tree/tools/objtool/Makefile" "$tree/tools/lib/subcmd/Makefile"
  perl -0pi -e 's/WARN\("missing symbol table"\);\n\t\treturn -1;/return 0;/' "$tree/tools/objtool/elf.c"
}

# build_bzimage <tree> <out-file>
build_bzimage() {
  local tree=$1 out=$2
  make -C "$tree" CC="$KCC" HOSTCC="$KCC" -j"$JOBS" bzImage > "$tree/../build.log" 2>&1 || {
    grep -E "error:|Error [0-9]" "$tree/../build.log" | head -20 >&2
    tail -20 "$tree/../build.log" >&2
    return 1
  }
  cp "$tree/arch/x86/boot/bzImage" "$out"
}
