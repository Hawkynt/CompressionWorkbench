#!/bin/bash
# StuffIt Expander 2011 (Windows, 15.0.8.2614) as an oracle for the StuffIt X archives we write.
#
#   stuffit-expander.sh <wine prefix> <export dir> <expanded dir> [display number]
#
# Run inside WSL/Linux. Expands every <export dir>/<name>.sitx into <expanded dir>/<name> (which must
# not exist yet), typing the password from <name>.password when there is one. Everything runs on a
# private Xvfb display; nothing reaches a desktop session.
#
# Setting up the prefix (once):
#   WINEPREFIX=<prefix> WINEARCH=win64 wineboot -i
#   WINEPREFIX=<prefix> wine msiexec /i wine-mono-8.1.0-x86.msi /qn      # the installer wants .NET 4
#   WINEPREFIX=<prefix> wine StuffItExpanderx86_x64_1508_2614.exe /VERYSILENT /NORESTART /SUPPRESSMSGBOXES
# The installer is on archive.org (item stuff-it-expanderx-86-x-64-1508-2614,
# SHA-256 848c20ffd3d448abd005caec19b958b79d3829ceaba684fdb00cfe566ea9c060).
set -u
prefix="$1"; export_dir="$2"; expanded_dir="$3"; display="${4:-93}"
unset WAYLAND_DISPLAY
export DISPLAY=":$display" WINEPREFIX="$prefix" WINEDEBUG=-all SDL_VIDEODRIVER=x11
xvfb_pid=""
if ! xdpyinfo -display "$DISPLAY" >/dev/null 2>&1; then
  setsid nohup Xvfb "$DISPLAY" -screen 0 1280x1024x24 -nolisten tcp >/dev/null 2>&1 < /dev/null &
  xvfb_pid=$!
  sleep 2
fi
expander="$WINEPREFIX/drive_c/Program Files (x86)/Smith Micro/StuffIt Expander 2011/StuffItExpander.exe"
[ -f "$expander" ] || { echo "StuffIt Expander is not installed in $WINEPREFIX" >&2; exit 2; }

wait_window() { # <name regex> <seconds>
  for _ in $(seq 1 "$2"); do
    w=$(xdotool search --onlyvisible --name "$1" 2>/dev/null | head -1)
    [ -n "$w" ] && { echo "$w"; return 0; }
    sleep 1
  done
  return 1
}

winpath() { echo "Z:$(realpath "$1" | sed 's#/#\\#g')"; }

mkdir -p "$expanded_dir"
for archive in "$export_dir"/*.sitx; do
  name=$(basename "$archive" .sitx)
  out="$expanded_dir/$name"
  [ -e "$out" ] && { echo "$name: $out exists, skipped"; continue; }
  mkdir -p "$out"
  wineserver -k 2>/dev/null; sleep 2
  setsid nohup wine "$expander" "$(winpath "$archive")" >/dev/null 2>&1 < /dev/null &
  # Expander asks for the destination folder first ...
  if w=$(wait_window "Select Folder" 60); then
    sleep 1
    xdotool windowactivate --sync "$w" 2>/dev/null; xdotool windowfocus --sync "$w" 2>/dev/null
    xdotool key ctrl+a
    xdotool type --delay 30 "$(winpath "$out")"
    xdotool key Return
  fi
  # ... then, for a protected archive, the password: a fixed-size dialog centred on the screen.
  if [ -f "$export_dir/$name.password" ]; then
    sleep 6
    xdotool mousemove 640 540 click 1
    sleep 0.5
    xdotool type --delay 40 "$(cat "$export_dir/$name.password")"
    xdotool key Return
  fi
  sleep 15
  echo "$name: $(find "$out" -type f | wc -l) files"
done
wineserver -k 2>/dev/null
[ -n "$xvfb_pid" ] && kill "$xvfb_pid"
exit 0
