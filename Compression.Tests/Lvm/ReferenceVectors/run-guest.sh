#!/bin/bash
# run.sh <initrd> <disk>...
I=$1; shift; a=(); for d in "$@"; do a+=(-drive file=$d,if=virtio,format=raw); done
timeout 300 qemu-system-x86_64 -enable-kvm -m 1536 -cpu host -smp 2 -kernel /usr/lib/modules/7.3.11-arch1-2/vmlinuz -initrd $I -append "console=ttyS0 quiet panic=-1" -nographic -no-reboot "${a[@]}"
