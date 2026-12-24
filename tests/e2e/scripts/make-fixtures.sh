#!/usr/bin/env bash
#
# Generates the media the journeys play, at run time, into the given directory. Nothing is committed:
# the files are a few seconds of synthetic picture and tone, produced by FFmpeg from its own sources.
#
#   movie-1080.mkv        1280x720 H.264 + AC-3 + a soft subtitle track, as most film files are; the picture is
#                         copied and the sound, which a browser does not play, is converted
#   movie-tracks.mkv      H.264 + two AAC tracks (English, Spanish) + two soft subtitle tracks, a different caption in each
#   movie-2160-hdr.mkv    3840x2160 HEVC main10, BT.2020 / PQ (HDR10); beyond what a default limit allows
#   episode-1..3.mkv      small H.264 + AAC episodes with distinct pictures
#   recording.ts          a broadcast recording: H.264 + AC-3 in a transport stream whose clock starts at an hour, with
#                         ten seconds between keyframes. Each picture carries its number as a row of twelve squares,
#                         black or white, lowest digit first; a tone sounds in the first half of every second
#
# Idempotent: a file that is already there is kept, so a second run costs nothing.
#
# Usage: bash tests/e2e/scripts/make-fixtures.sh <directory>
set -euo pipefail

out="${1:-}"
if [ -z "$out" ]; then
  printf 'Usage: %s <directory>\n' "$0" >&2
  exit 2
fi
mkdir -p "$out"

for tool in ffmpeg ffprobe; do
  command -v "$tool" >/dev/null || { printf '%s is required to generate the fixtures.\n' "$tool" >&2; exit 1; }
done
# Captured first: `grep -q` closing the pipe early would fail the pipeline under pipefail.
encoders="$(ffmpeg -hide_banner -encoders 2>/dev/null)"
if ! grep -q libx265 <<<"$encoders"; then
  printf 'This FFmpeg has no libx265 encoder, so the 4K HDR fixture cannot be generated.\n' >&2
  exit 1
fi

# A subtitle the player can offer, so the track menu has something real in it.
srt="$out/captions.srt"
cat >"$srt" <<'SRT'
1
00:00:00,500 --> 00:00:03,000
A synthetic caption.

2
00:00:03,500 --> 00:00:05,500
Another one.
SRT

make() {
  local name="$1"
  shift
  [ -s "$out/$name" ] && return 0
  ffmpeg -hide_banner -loglevel error -y "$@" "$out/$name.tmp.mkv"
  mv "$out/$name.tmp.mkv" "$out/$name"
}

# Long enough for the progress journeys (a report every 10 s needs a file well over that), small on disk.
duration=40

make movie-1080.mkv \
  -f lavfi -i "testsrc2=size=1280x720:rate=24:duration=$duration" \
  -f lavfi -i "sine=frequency=440:sample_rate=48000:duration=$duration" -i "$srt" \
  -c:v libx264 -preset ultrafast -crf 32 -pix_fmt yuv420p -g 24 \
  -c:a ac3 -b:a 192k -ac 2 -c:s srt -metadata:s:s:0 language=eng -t "$duration"

make movie-2160-hdr.mkv \
  -f lavfi -i "color=c=0x303030:size=3840x2160:rate=12:duration=4" \
  -f lavfi -i "sine=frequency=330:sample_rate=48000:duration=4" \
  -c:v libx265 -preset ultrafast -crf 36 -pix_fmt yuv420p10le \
  -x265-params "colorprim=bt2020:transfer=smpte2084:colormatrix=bt2020nc:log-level=error" \
  -color_primaries bt2020 -color_trc smpte2084 -colorspace bt2020nc \
  -c:a aac -b:a 64k -ac 2 -shortest

i=1
for source in "smptebars=size=854x480:rate=24" "testsrc=size=854x480:rate=24" "rgbtestsrc=size=854x480:rate=24"; do
  make "episode-$i.mkv" \
    -f lavfi -i "$source" -f lavfi -i "sine=frequency=$((300 + i * 100)):sample_rate=48000" \
    -t 12 -c:v libx264 -preset ultrafast -crf 34 -pix_fmt yuv420p -c:a aac -b:a 48k -ac 2 -shortest
  i=$((i + 1))
done

srt_es="$out/captions-es.srt"
cat >"$srt_es" <<'SRT'
1
00:00:00,500 --> 00:00:30,000
Un subtitulo sintetico.
SRT
sed -i 's/^00:00:00,500 --> 00:00:03,000$/00:00:00,500 --> 00:00:30,000/' "$srt"

# Two languages of sound, told apart by pitch, and two of text, told apart by their words.
make movie-tracks.mkv \
  -f lavfi -i "testsrc2=size=1280x720:rate=24:duration=30" \
  -f lavfi -i "sine=frequency=440:sample_rate=48000:duration=30" \
  -f lavfi -i "sine=frequency=880:sample_rate=48000:duration=30" -i "$srt" -i "$srt_es" \
  -map 0:v -map 1:a -map 2:a -map 3 -map 4 \
  -c:v libx264 -preset ultrafast -crf 32 -pix_fmt yuv420p -g 24 \
  -c:a aac -b:a 64k -ac 2 -c:s srt \
  -metadata:s:a:0 language=eng -metadata:s:a:1 language=spa \
  -metadata:s:s:0 language=eng -metadata:s:s:1 language=spa -t 30

if [ ! -s "$out/recording.ts" ]; then
  squares=""
  for digit in 0 1 2 3 4 5 6 7 8 9 10 11; do
    squares="$squares,drawbox=x=$((digit * 80)):y=0:w=80:h=160:c=white:t=fill:enable='mod(floor(n/$((1 << digit))),2)'"
  done
  ffmpeg -hide_banner -loglevel error -y \
    -f lavfi -i "color=c=black:size=1280x720:rate=25:duration=150$squares" \
    -f lavfi -i "aevalsrc='if(lt(mod(t,1),0.5),0.5*sin(2*PI*600*t),0)':sample_rate=48000:duration=150" \
    -c:v libx264 -preset veryfast -pix_fmt yuv420p -g 250 -keyint_min 250 -sc_threshold 0 -bf 3 \
    -c:a ac3 -b:a 192k -ac 2 -output_ts_offset 3600 -f mpegts "$out/recording.ts.tmp"
  mv "$out/recording.ts.tmp" "$out/recording.ts"
fi

rm -f "$srt" "$srt_es"
printf 'Fixtures are in %s\n' "$out"
