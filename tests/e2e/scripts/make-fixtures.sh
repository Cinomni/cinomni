#!/usr/bin/env bash
#
# Generates the media the journeys play, at run time, into the given directory. Nothing is committed:
# the files are a few seconds of synthetic picture and tone, produced by FFmpeg from its own sources.
#
#   movie-1080.mkv        1280x720 H.264 + AC-3 + a soft subtitle track, as most film files are; the picture is
#                         copied and the sound, which a browser does not play, is converted
#   movie-disc.mkv        H.264 as a copy of a disc is: two AAC tracks (English, Spanish), told apart by their pitch, two text
#                         subtitles (the same languages), told apart by their words, and two picture ones: French as a
#                         Blu-ray has them (PGS, drawn for 1920x1080), German as a DVD has them (VobSub). The number of
#                         every frame is written along the top of the picture, so a journey can tell what it is looking at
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
here="$(cd "$(dirname "$0")" && pwd)"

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

# The pictures of the disc's subtitles are written by support/picture-subtitles.ts, which has the times and the
# places; FFmpeg has no encoder for the Blu-ray kind and makes the DVD kind from it. Their times are kept as they
# are (-copyts), or each stream would be moved to begin with its first subtitle.
if [ ! -s "$out/movie-disc.mkv" ]; then
  command -v node >/dev/null || { printf 'node is required to generate the picture subtitles.\n' >&2; exit 1; }
  work="$(mktemp -d)"
  trap 'rm -rf "$work"' EXIT
  pictures() { node --experimental-strip-types --disable-warning=ExperimentalWarning "$here/../support/picture-subtitles.ts" "$@"; }
  pictures disc 1920 1080 "$work/disc.sup"
  pictures vob 1280 720 "$work/vob.sup"
  ffmpeg -hide_banner -loglevel error -y -copyts -fix_sub_duration -i "$work/vob.sup" -c:s dvdsub -s 1280x720 "$work/vob.mkv"

  cat >"$work/en.srt" <<'SRT'
1
00:00:00,500 --> 00:00:30,000
A synthetic caption.

2
00:00:33,000 --> 00:00:36,000
The second caption.

3
00:00:39,000 --> 00:00:42,000
The third caption.
SRT
  cat >"$work/es.srt" <<'SRT'
1
00:00:00,500 --> 00:00:30,000
Un subtitulo sintetico.
SRT

  number="color=c=black:size=16x2:rate=24:duration=60,format=gray,geq=lum='if(mod(floor(N/pow(2,X)),2),235,16)',scale=1280:80:flags=neighbor,setsar=1"
  ffmpeg -hide_banner -loglevel error -y \
    -f lavfi -i "$number" -f lavfi -i "color=c=0x406080:size=1280x640:rate=24:duration=60" \
    -f lavfi -i "sine=frequency=440:sample_rate=48000:duration=60" \
    -f lavfi -i "sine=frequency=880:sample_rate=48000:duration=60" \
    -filter_complex "[0:v][1:v]vstack,format=yuv420p[v]" -map "[v]" -map 2:a -map 3:a \
    -c:v libx264 -preset ultrafast -crf 28 -g 24 -c:a aac -b:a 64k -ac 2 "$work/film.mkv"
  # Put together from finished tracks, and the muxer told to wait for all of them (-max_interleave_delta 0), so that
  # every line is stored beside the picture it belongs to, as it is on a disc. Left to itself it gives up on a track
  # that is silent for ten seconds and writes lines far from their picture, where a stream begun later misses them.
  ffmpeg -hide_banner -loglevel error -y -copyts \
    -i "$work/film.mkv" -i "$work/en.srt" -i "$work/es.srt" -i "$work/disc.sup" -i "$work/vob.mkv" \
    -map 0:v -map 0:a -map 1 -map 2 -map 3 -map 4 -c copy -c:s:0 srt -c:s:1 srt -max_interleave_delta 0 \
    -metadata:s:a:0 language=eng -metadata:s:a:1 language=spa \
    -metadata:s:s:0 language=eng -metadata:s:s:1 language=spa -metadata:s:s:2 language=fra -metadata:s:s:3 language=deu \
    "$work/disc.mkv"
  ffprobe -v error -show_entries packet=codec_type,pts_time -of csv=p=0 "$work/disc.mkv" | awk -F, '
    $1 == "video" { picture = $2 }
    $1 == "subtitle" && ($2 - picture > 1 || picture - $2 > 1) { print "A line of " $2 " s is stored at " picture " s."; bad = 1 }
    END { exit bad }' >&2
  mv "$work/disc.mkv" "$out/movie-disc.mkv"
fi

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

rm -f "$srt"
printf 'Fixtures are in %s\n' "$out"
