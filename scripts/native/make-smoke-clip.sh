#!/bin/sh
# Generates a synthetic, local-only clip with moving video and a quiet test tone.
# This is a playback sanity check, not a performance workload.
set -eu
if [ "$#" -ne 1 ]; then
    printf 'Usage: %s output.mp4\n' "$0" >&2
    exit 2
fi
case "$1" in
    /*.mp4) output=$1 ;;
    *.mp4) output=./$1 ;;
    *) printf 'Expected an output filename ending in .mp4\n' >&2; exit 2 ;;
esac
ffmpeg -hide_banner -loglevel error -n \
    -f lavfi -i 'testsrc2=size=426x240:rate=30:duration=12' \
    -f lavfi -i 'sine=frequency=440:sample_rate=48000:duration=12' \
    -map 0:v:0 -map 1:a:0 -c:v libx264 -profile:v baseline -pix_fmt yuv420p \
    -preset fast -threads 1 -g 30 -c:a aac -af volume=0.15 -b:a 48k \
    -movflags +faststart -map_metadata -1 "$output"
