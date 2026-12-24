#!/usr/bin/env bash
#
# What scripts/init-env.sh writes, and what it refuses to touch.
#
# The script's promise is that a first installation gets a .env it did not have to invent: generated
# secrets that differ on every run, the owner of the data folders, an explicit decision about torrent
# traffic, and nothing overwritten. It is run here against a copy of .env.example in a scratch folder,
# so nothing real is read or written. Run it from anywhere:
#
#   bash tests/scripts/init-env-tests.sh
#
set -uo pipefail

root="$(cd "$(dirname "$0")/../.." && pwd)"
script="$root/scripts/init-env.sh"
[ -f "$script" ] || { printf 'Not found: %s\n' "$script" >&2; exit 1; }

work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT

failures=0
passes=0

pass() { passes=$((passes + 1)); printf 'ok   %s\n' "$1"; }
fail() { failures=$((failures + 1)); printf 'FAIL %s\n' "$1"; [ -z "${2:-}" ] || printf '     %s\n' "$2"; }

# A fresh folder holding a copy of the example, and the environment that points the script at it.
fresh() {
  dir="$work/$1"
  mkdir -p "$dir"
  cp "$root/.env.example" "$dir/.env.example"
}

run() { # run <folder> <args...>: output in $out, status in $rc
  local dir="$work/$1"; shift
  out="$(INIT_ENV_EXAMPLE="$dir/.env.example" sh "$script" --output "$dir/.env" "$@" </dev/null 2>&1)"
  rc=$?
}

value() { sed -n "s/^$2=//p" "$work/$1/.env" | tail -n 1; }

# --- Playback only -----------------------------------------------------------------------------
fresh pb
run pb --playback-only --uid 4242 --gid 4343
if [ $rc -eq 0 ]; then pass "playback only succeeds"; else fail "playback only succeeds" "$out"; fi

mode="$(stat -c %a "$work/pb/.env")"
if [ "$mode" = 600 ]; then pass "the file is readable by its owner only"; else fail "the file is readable by its owner only" "mode $mode"; fi

if [ "$(value pb CINOMNI_TORRENT_EGRESS)" = none ]; then pass "playback only records no egress decision"; else fail "playback only records no egress decision"; fi
if grep -q '^COMPOSE_FILE=docker-compose.yml:docker-compose.playback-only.yml$' "$work/pb/.env"; then
  pass "playback only selects the overlay"; else fail "playback only selects the overlay"; fi
if [ "$(value pb CINOMNI_UID)" = 4242 ] && [ "$(value pb CINOMNI_GID)" = 4343 ]; then
  pass "the account is recorded"; else fail "the account is recorded"; fi

pw="$(value pb POSTGRES_PASSWORD)"; token="$(value pb CINOMNI_SIDECAR_CONTROL_TOKEN)"; key="$(value pb CINOMNI_SECRET_KEY)"
if [ "${#pw}" -ge 32 ] && [[ "$pw" =~ ^[0-9a-f]+$ ]]; then pass "the database password is long and safe in a connection string"; else fail "the database password is long and safe in a connection string" "$pw"; fi
if [ "${#token}" -ge 32 ] && [ -n "$key" ]; then pass "the token and the secret key are generated"; else fail "the token and the secret key are generated"; fi
if [ "$(printf '%s' "$key" | base64 -d 2>/dev/null | wc -c)" -eq 32 ]; then pass "the secret key is 32 bytes of base64"; else fail "the secret key is 32 bytes of base64" "$key"; fi

if [ -d "$work/pb/data/library" ] && [ -d "$work/pb/data/downloads" ] && [ -d "$work/pb/data/prepared" ]; then
  pass "the data folders are created"; else fail "the data folders are created"; fi

# Everything the script did not mean to change is still the example's (blank lines aside: the block it
# appends is set off by one).
carried() { sed '/^# Added by init-env/,$d' "$2" | grep -vE "$1" | grep -v '^$'; }
generated='^#?(POSTGRES_PASSWORD|CINOMNI_SIDECAR_CONTROL_TOKEN|CINOMNI_SECRET_KEY|CINOMNI_UID|CINOMNI_GID|CINOMNI_TORRENT_EGRESS)='
appended='^$'
if diff <(carried "$generated" "$work/pb/.env.example") <(carried "$generated|$appended" "$work/pb/.env") >/dev/null; then
  pass "the rest of the example is carried over unchanged"; else
  fail "the rest of the example is carried over unchanged" "$(diff <(carried "$generated" "$work/pb/.env.example") <(carried "$generated|$appended" "$work/pb/.env") | head -5)"
fi

# --- Never overwrites --------------------------------------------------------------------------
before="$(sha256sum "$work/pb/.env")"
run pb --playback-only
after="$(sha256sum "$work/pb/.env")"
if [ $rc -ne 0 ] && [ "$before" = "$after" ]; then pass "an existing .env is refused and left as it was"; else fail "an existing .env is refused and left as it was" "rc=$rc"; fi

fresh link
ln -s "$work/link/elsewhere" "$work/link/.env"
run link --playback-only
if [ $rc -ne 0 ] && [ ! -e "$work/link/elsewhere" ]; then pass "a dangling link named .env is not followed"; else fail "a dangling link named .env is not followed" "rc=$rc"; fi

# --- Acquisition -------------------------------------------------------------------------------
fresh acq
run acq --acquisition --egress direct
if [ $rc -eq 0 ] && [ "$(value acq CINOMNI_TORRENT_EGRESS)" = direct ] && ! grep -q '^COMPOSE_FILE=' "$work/acq/.env"; then
  pass "acquisition records the egress decision and selects no overlay"; else fail "acquisition records the egress decision and selects no overlay" "$out"; fi
if printf '%s' "$out" | grep -q 'public address is visible'; then pass "direct egress says what it exposes"; else fail "direct egress says what it exposes"; fi

fresh vpn
run vpn --acquisition --egress vpn
if [ $rc -eq 0 ] && [ "$(value vpn CINOMNI_TORRENT_EGRESS)" = vpn ] && printf '%s' "$out" | grep -q 'docker-compose.vpn.yml'; then
  pass "vpn egress points at the overlay"; else fail "vpn egress points at the overlay" "$out"; fi
if grep -q '^COMPOSE_FILE=docker-compose.yml:docker-compose.vpn.yml$' "$work/vpn/.env"; then pass "vpn egress selects the overlay in COMPOSE_FILE"; else fail "vpn egress selects the overlay in COMPOSE_FILE"; fi

fresh noegress
run noegress --acquisition
if [ $rc -ne 0 ] && [ ! -e "$work/noegress/.env" ]; then pass "acquisition without a decision writes nothing"; else fail "acquisition without a decision writes nothing" "rc=$rc"; fi

fresh badegress
run badegress --acquisition --egress maybe
if [ $rc -ne 0 ] && [ ! -e "$work/badegress/.env" ]; then pass "an unknown egress word is refused"; else fail "an unknown egress word is refused"; fi

fresh both
run both --playback-only --egress direct
if [ $rc -ne 0 ] && [ ! -e "$work/both/.env" ]; then pass "an egress decision with playback only is refused"; else fail "an egress decision with playback only is refused"; fi

fresh nomode
run nomode
if [ $rc -ne 0 ] && [ ! -e "$work/nomode/.env" ]; then pass "without a mode and without a terminal it refuses to guess"; else fail "without a mode and without a terminal it refuses to guess"; fi

fresh badid
run badid --playback-only --uid abc
if [ $rc -ne 0 ] && [ ! -e "$work/badid/.env" ]; then pass "a non-numeric uid is refused"; else fail "a non-numeric uid is refused"; fi

# --- Questions ---------------------------------------------------------------------------------
fresh ask
out="$(printf 'no\ndirect\n' | INIT_ENV_EXAMPLE="$work/ask/.env.example" sh "$script" --output "$work/ask/.env" --ask 2>&1)"; rc=$?
if [ $rc -eq 0 ] && [ "$(value ask CINOMNI_TORRENT_EGRESS)" = direct ]; then pass "it asks when told to and uses the answers"; else fail "it asks when told to and uses the answers" "$out"; fi

fresh askpb
out="$(printf 'yes\n' | INIT_ENV_EXAMPLE="$work/askpb/.env.example" sh "$script" --output "$work/askpb/.env" --ask 2>&1)"; rc=$?
if [ $rc -eq 0 ] && [ "$(value askpb CINOMNI_TORRENT_EGRESS)" = none ]; then pass "answering yes chooses playback only"; else fail "answering yes chooses playback only" "$out"; fi

# --- Folders and secrets -----------------------------------------------------------------------
fresh dirs
run dirs --playback-only --data-dir "$work/dirs/media" --backup-dir "$work/dirs/backups"
if [ -d "$work/dirs/media/library" ] && [ "$(stat -c %a "$work/dirs/backups")" = 700 ] && [ "$(value dirs CINOMNI_DATA_DIR)" = "$work/dirs/media" ] \
   && [ "$(value dirs CINOMNI_BACKUP_DIR)" = "$work/dirs/backups" ]; then
  pass "a chosen data folder and a private backup folder are used"; else fail "a chosen data folder and a private backup folder are used" "$out"; fi

fresh nodirs
run nodirs --playback-only --no-dirs
if [ $rc -eq 0 ] && [ ! -e "$work/nodirs/data" ]; then pass "--no-dirs creates no folder"; else fail "--no-dirs creates no folder"; fi

fresh second
run second --playback-only
if [ "$(value pb POSTGRES_PASSWORD)" != "$(value second POSTGRES_PASSWORD)" ] && [ "$(value pb CINOMNI_SECRET_KEY)" != "$(value second CINOMNI_SECRET_KEY)" ]; then
  pass "every run generates different secrets"; else fail "every run generates different secrets"; fi

# --- The media folder --------------------------------------------------------------------------
mkdir -p "$work/films/shows"
compose_line() { sed -n 's/^COMPOSE_FILE=//p' "$work/$1/.env"; }

fresh mpb
run mpb --playback-only --media "$work/films"
if [ $rc -eq 0 ] && [ "$(value mpb CINOMNI_MEDIA_DIR)" = "$work/films" ] \
   && [ "$(compose_line mpb)" = docker-compose.yml:docker-compose.playback-only.yml:docker-compose.media.yml ]; then
  pass "--media with playback only lists both overlays"; else fail "--media with playback only lists both overlays" "$out"; fi
if [ -z "$(ls -A "$work/films/shows")" ] && [ "$(ls "$work/films")" = shows ]; then pass "the media folder is not written to"; else fail "the media folder is not written to"; fi

fresh macq
run macq --acquisition --egress direct --media "$work/films"
if [ $rc -eq 0 ] && [ "$(compose_line macq)" = docker-compose.yml:docker-compose.media.yml ]; then
  pass "--media with acquisition adds only the media overlay"; else fail "--media with acquisition adds only the media overlay" "$out"; fi

fresh mvpn
run mvpn --acquisition --egress vpn --media "$work/films"
if [ $rc -eq 0 ] && [ "$(compose_line mvpn)" = docker-compose.yml:docker-compose.vpn.yml:docker-compose.media.yml ]; then
  pass "--media with vpn lists the vpn and media overlays"; else fail "--media with vpn lists the vpn and media overlays" "$out"; fi

refused() { # refused <name> <label> <args...>
  local name="$1" label="$2"; shift 2
  fresh "$name"
  run "$name" --playback-only "$@"
  if [ $rc -ne 0 ] && [ ! -e "$work/$name/.env" ]; then pass "$label"; else fail "$label" "rc=$rc"; fi
}
refused mmissing "a media folder that does not exist is refused" --media "$work/nowhere"
refused mrel "a relative media folder is refused" --media films
mkdir -p "$work/mdata/data/inner" "$work/mdata/backups"
refused msame "the data folder as media is refused" --data-dir "$work/mdata/data" --media "$work/mdata/data"
refused minside "a folder inside the data folder as media is refused" --data-dir "$work/mdata/data" --media "$work/mdata/data/inner"
refused mholds "a folder that holds the data folder as media is refused" --data-dir "$work/mdata/data" --media "$work/mdata"
refused mbackup "the backup folder as media is refused" --backup-dir "$work/mdata/backups" --media "$work/mdata/backups"
ln -s "$work/mdata/data" "$work/datalink"
refused mlink "a link into the data folder as media is refused" --data-dir "$work/mdata/data" --media "$work/datalink"
mkdir -p "$work/mdefault/data"
refused mdefault "the default data folder as media is refused" --media "$work/mdefault/data"

fresh mask
out="$(printf 'yes\n%s\n' "$work/films" | INIT_ENV_EXAMPLE="$work/mask/.env.example" sh "$script" --output "$work/mask/.env" --ask 2>&1)"; rc=$?
if [ $rc -eq 0 ] && [ "$(value mask CINOMNI_MEDIA_DIR)" = "$work/films" ]; then pass "it asks for a media folder and uses the answer"; else fail "it asks for a media folder and uses the answer" "$out"; fi

# --- Beside the compose files of a release, not in a checkout ------------------------------------
mkdir -p "$work/release"
cp "$script" "$work/release/init-env.sh"
cp "$root/docker-compose.yml" "$work/release/docker-compose.yml"
cp "$root/.env.example" "$work/release/env.example"
out="$(cd "$work/release" && sh ./init-env.sh --playback-only 2>&1 </dev/null)"; rc=$?
if [ $rc -eq 0 ] && [ -f "$work/release/.env" ] && [ -d "$work/release/data/library" ] \
   && grep -q '^COMPOSE_FILE=docker-compose.yml:docker-compose.playback-only.yml$' "$work/release/.env"; then
  pass "it works beside the compose files, with env.example"; else fail "it works beside the compose files, with env.example" "$out"; fi

printf '\n%d passed, %d failed\n' "$passes" "$failures"
[ "$failures" -eq 0 ]
