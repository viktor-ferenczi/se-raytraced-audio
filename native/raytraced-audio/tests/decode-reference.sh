#!/usr/bin/env bash
# FFmpeg's decode of every .xwm wave of the game, as raw f32le, for the ignored
# game_waves_match_ffmpeg test: tests/decode-reference.sh <Content/Audio> <out>
set -euo pipefail
audio=$1 out=$2
mkdir -p "$out"
cd "$audio"
find . -iname '*.xwm' -print0 | while IFS= read -r -d '' f; do
    name=${f#./}
    ffmpeg -nostdin -loglevel error -y -i "$f" -f f32le "$out/${name//\//_}.f32"
done
ls "$out" | wc -l
