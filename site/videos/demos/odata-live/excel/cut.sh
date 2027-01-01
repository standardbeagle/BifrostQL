#!/usr/bin/env bash
# cut.sh <folder with west-load.mkv, west-refresh.mkv and east-load.mkv>
#
# Cuts the film's five clips from the recordings take.ps1 makes, one per spoken
# line, into ../out/clips. part = recording, start, end, x, y, width: the
# seconds fit the recordings of 2027-01-01 (Excel for Microsoft 365). After a
# new recording, take them from the marks take.ps1 logs, and check the times
# segments/film.mjs waits for.
set -euo pipefail
D=$(realpath "$1"); O=$(dirname "$(realpath "$0")")/../out/clips; mkdir -p "$O"
cut() { local out=$1; shift; local f="" in="" n=0
  while [ $# -gt 0 ]; do set -- "$@"; in+=" -ss $2 -t $(python3 -c "print(round($3-$2,3))") -i $D/$1.mkv"; h=$(( $6 * 1000 / 1960 / 2 * 2 )); f+="[$n:v]crop=$6:$h:$4:$5,scale=1920:980:flags=lanczos,setsar=1,fps=30[v$n];"; n=$((n+1)); shift 6; done
  local c=""; for i in $(seq 0 $((n-1))); do c+="[v$i]"; done
  ffmpeg -v error -y $in -filter_complex "$f$c concat=n=$n:v=1[o]" -map '[o]' -c:v libvpx-vp9 -crf 22 -b:v 0 -g 15 -row-mt 1 -deadline good -cpu-used 5 -threads 2 $O/$out.webm
  echo "$out $(ffprobe -v error -show_entries format=duration -of csv=p=0 $O/$out.webm)"; }
cut connect west-load 2.2 3.6 0 0 2450 west-load 4.1 4.9 0 0 2450 west-load 6.2 6.9 0 560 1300 west-load 7.4 8.2 0 560 1300 west-load 15.9 18.3 940 480 1960 &
cut signin west-load 24.7 25.4 940 480 1960 west-load 26.3 28.2 940 480 1960 west-load 30.2 30.7 940 480 1960 west-load 39.0 40.7 800 40 2240 &
cut orders west-load 40.8 42.5 800 40 2240 west-load 45.5 46.2 800 660 2240 west-load 59.6 64.0 0 0 1960 &
cut east east-load 27.6 30.6 940 480 1960 east-load 32.2 32.7 940 480 1960 east-load 61.5 65.9 0 0 1960 &
cut refresh west-refresh 1.0 8.6 0 0 1960 &
wait
