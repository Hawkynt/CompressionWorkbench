#!/bin/bash
# NTBackup (the Windows Vista "NTBackup Restore Utility", ntbackup.msi) restores a .bkf under wine.
#
#   ntbackup-restore.sh <wine prefix> <name>
#
# Restores C:\bkf\<name>.bkf (copy the backup to <prefix>/drive_c/bkf/ first) into C:\restore\<name>,
# driving the Backup or Restore Wizard on a private Xvfb display (:92); nothing reaches a desktop
# session. Prints the restored files' SHA-256 and NTBackup's restore report.
#
# Setting up the prefix (once), in <prefix>/drive_c/ntbv:
#   - ntbackup.exe and its files from ntbackup.msi (archive.org item "ntbackup", 7z x ntbackup.msi);
#   - MFC42u.DLL from Microsoft's VC6RedistSetup_enu.exe (archive.org item vc-6-redist-setup-enu);
#   - NTMSAPI.dll and SYSSETUP.dll built from ntmsapi.c and syssetup.c next to this script
#     (i686-w64-mingw32-gcc -shared -O2 -o NTMSAPI.dll ntmsapi.c -Wl,--kill-at, likewise SYSSETUP):
#     NTBackup imports Removable Storage and ASR functions it does not need for restoring a file,
#     and these stand-ins report both services as absent.
#
# Limitation (wine 9.0): NTBackup writes restored data through kernel32's BackupWrite, which wine
# does not implement, so every file is created empty and reported as "Insufficient privilege -
# skipped". The catalog, the folder tree and the file names are NTBackup's own reading of the backup.
set -u
prefix="$1"; n="$2"
unset WAYLAND_DISPLAY
export DISPLAY=:92 WINEPREFIX="$prefix" WINEDEBUG=-all
xvfb_pid=""
if ! xdpyinfo -display "$DISPLAY" >/dev/null 2>&1; then
  setsid nohup Xvfb "$DISPLAY" -screen 0 1280x1024x24 -nolisten tcp >/dev/null 2>&1 < /dev/null &
  xvfb_pid=$!
  sleep 2
fi
x() { xdotool "$@"; sleep 0.7; }
data="$WINEPREFIX/drive_c/users/$USER/AppData/Local/Microsoft/Windows NT/NTBackup"
[ -e "$WINEPREFIX/drive_c/restore/$n" ] && { echo "C:\\restore\\$n exists; remove it first" >&2; exit 2; }
wineserver -k 2>/dev/null; sleep 2
(cd "$WINEPREFIX/drive_c/ntbv" && setsid nohup wine ntbackup.exe >/dev/null 2>&1 < /dev/null &)
sleep 15
# First start only: "Removable Storage Not Running" -> "Do not show again", OK.
[ -n "$(xdotool search --onlyvisible --name "Removable Storage" | head -1)" ] && { x mousemove 504 583 click 1; x mousemove 745 584 click 1; sleep 3; }
# The wizard is a fixed-size dialog centred on the 1280x1024 screen.
x mousemove 752 681 click 1; sleep 2      # Welcome: Next
x mousemove 431 511 click 1                # Restore files and settings
x mousemove 752 681 click 1; sleep 3      # Next
x mousemove 814 450 click 1; sleep 3      # Browse...
x mousemove 660 521 click 1; x key ctrl+a; x key BackSpace
x type "C:\\bkf\\$n.bkf"
x mousemove 588 559 click 1; sleep 8      # OK: NTBackup catalogs the file
x mousemove 414 477 click 1; sleep 2      # expand "File"
x mousemove 433 493 click 1; sleep 4      # expand the media
x mousemove 469 509 click 1; sleep 1      # tick C:
x mousemove 752 681 click 1; sleep 3      # Next
x mousemove 807 621 click 1; sleep 3      # Advanced...
x mousemove 713 463 click 1; sleep 1
x mousemove 467 492 click 1; sleep 1      # Alternate location
x mousemove 573 507 click 1; x key End
x type "restore\\$n"
x mousemove 752 681 click 1; sleep 2      # Next: how to restore
x mousemove 752 681 click 1; sleep 2      # Next: advanced options
x mousemove 430 453 click 1                # no security settings (the backup carries none)
x mousemove 752 681 click 1; sleep 2      # Next
x mousemove 752 681 click 1; sleep 20     # Finish: restore
x mousemove 762 407 click 1; sleep 2      # Close
wineserver -k 2>/dev/null
find "$WINEPREFIX/drive_c/restore/$n" -exec ls -ld {} \;
find "$WINEPREFIX/drive_c/restore/$n" -type f -exec sha256sum {} \;
log=$(ls -t "$data/data" | head -1)
iconv -f utf-16le -t utf-8 "$data/data/$log" | tail -25
[ -n "$xvfb_pid" ] && kill "$xvfb_pid"
exit 0
