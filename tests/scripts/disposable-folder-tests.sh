#!/usr/bin/env bash
#
# Which folders the developer scripts take as theirs to empty, and which they refuse.
#
# scripts/vpn-drill/drill.sh and tests/e2e/scripts/e2e-up.sh both delete the folder they work in, and both let
# a variable say where it is. A variable that points at a folder with files in it must end the script before
# anything there is written or removed.
#
# docker, openssl, dotnet, psql and createdb are stubbed on PATH, and each script runs from a copy of its folder,
# so nothing is built, started or left behind. Run it from anywhere:
#
#   bash tests/scripts/disposable-folder-tests.sh
#
set -uo pipefail

root="$(cd "$(dirname "$0")/../.." && pwd)"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT

failures=0
passes=0

check() {
    local description="$1"
    shift
    if "$@"; then
        passes=$((passes + 1))
        printf 'ok    %s\n' "$description"
    else
        failures=$((failures + 1))
        printf 'FAIL  %s\n' "$description" >&2
        sed 's/^/      | /' "$work/output" >&2
    fi
}

absent() { [ ! -e "$1" ]; }
contents() { [ "$(cat "$1" 2>/dev/null)" = "$2" ]; }
refused() { [ "$code" -ne 0 ] && grep -q -F "$1" "$work/output"; }
passed() { [ "$code" -eq 0 ]; }

mkdir -p "$work/bin"
for tool in docker openssl psql createdb; do
    printf '#!/bin/sh\necho stub\n' >"$work/bin/$tool"
done
# The host never starts: what the script did to its folder by then is what is asserted.
printf '#!/bin/sh\nexit 1\n' >"$work/bin/dotnet"
chmod +x "$work/bin/"*

# ---------------------------------------------------------------------------
# The VPN drill: init makes the data folder, down removes it.
# ---------------------------------------------------------------------------
drill="$work/drill-tree/scripts/vpn-drill"
mkdir -p "$drill"
cp "$root/scripts/vpn-drill/drill.sh" "$drill/"

run_drill() {
    PATH="$work/bin:$PATH" DRILL_DATA_DIR="$1" bash "$drill/drill.sh" "$2" >"$work/output" 2>&1
    code=$?
}

photos="$work/photos"
mkdir -p "$photos/library"
echo holiday >"$photos/library/holiday.jpg"

run_drill "$photos" init
check "the drill refuses a data folder that already holds files" refused "$photos"
check "a refused init keeps no secrets file that a later down would act on" absent "$drill/.drill.env"
run_drill "$photos" down
check "down after a refused init leaves the folder alone" contents "$photos/library/holiday.jpg" holiday
rm -f "$drill/.drill.env"

fresh="$work/fresh"
run_drill "$fresh" init
check "the drill makes a data folder that does not exist" passed
check "with the two folders it needs" test -d "$fresh/downloads" -a -d "$fresh/library"
echo film >"$fresh/library/film.mkv"
run_drill "$fresh" down
check "down removes the folder it made, with what the drill put in it" absent "$fresh"

run_drill "$fresh" init
grep -v DRILL_FOUND_DATA_DIR_EMPTY "$drill/.drill.env" >"$work/earlier.env"
cp "$work/earlier.env" "$drill/.drill.env"
echo film >"$fresh/library/film.mkv"
run_drill "$fresh" down
check "down leaves a folder that an earlier init did not say it had found empty" contents "$fresh/library/film.mkv" film
check "and still removes the secrets" absent "$drill/.drill.env"

mkdir -p "$work/empty"
run_drill "$work/empty" init
check "the drill takes an empty folder" passed
echo mine >"$work/empty/notes.txt"
run_drill "$work/empty" down
check "down leaves what it did not make" contents "$work/empty/notes.txt" mine
check "and still removes its own folders" absent "$work/empty/library"

# ---------------------------------------------------------------------------
# The end-to-end host: a reset empties the storage folders of an earlier run.
# ---------------------------------------------------------------------------
e2e="$work/e2e-tree/tests/e2e/scripts"
mkdir -p "$e2e" "$work/e2e-tree/web/dist" "$work/e2e-tree/tests/Cinomni.E2E.Host/bin/Debug/net10.0"
cp "$root/tests/e2e/scripts/e2e-up.sh" "$e2e/"
printf '#!/bin/sh\nmkdir -p "$1"\n' >"$e2e/make-fixtures.sh"
: >"$work/e2e-tree/web/dist/index.html"
: >"$work/e2e-tree/tests/Cinomni.E2E.Host/bin/Debug/net10.0/Cinomni.E2E.Host.dll"

run_e2e() {
    PATH="$work/bin:$PATH" CINOMNI_E2E_DIR="$1" CINOMNI_E2E_RESET="${2:-1}" CINOMNI_E2E_PORT=5299 CINOMNI_E2E_ATTEMPTS=3 \
        CINOMNI_BUILD_CONFIGURATION=Debug bash "$e2e/e2e-up.sh" >"$work/output" 2>&1
    code=$?
}

media="$work/media-drive"
mkdir -p "$media/library"
echo film >"$media/library/film.mkv"

run_e2e "$media"
check "the test host refuses a folder that already holds files" refused "$media"
check "and writes nothing into it" test "$(ls -A "$media")" = library
run_e2e "$media"
check "a second run does not take the folder for its own" contents "$media/library/film.mkv" film

# Earlier versions of the script put an empty marker into any folder, so an empty one says nothing.
: >"$media/.cinomni-e2e"
run_e2e "$media"
check "a marker that says nothing is no proof either" contents "$media/library/film.mkv" film

run_e2e "$work/e2e"
check "a folder that does not exist is made and marked" test -s "$work/e2e/.cinomni-e2e" -a -d "$work/e2e/library"
echo imported >"$work/e2e/library/imported.mkv"
run_e2e "$work/e2e" 0
check "a restart without a reset keeps what is there" contents "$work/e2e/library/imported.mkv" imported
run_e2e "$work/e2e"
check "a reset empties the folder this script made" absent "$work/e2e/library/imported.mkv"

mkdir -p "$work/e2e-empty"
run_e2e "$work/e2e-empty"
check "an empty folder is taken and marked" test -s "$work/e2e-empty/.cinomni-e2e"

printf '\n%d passed, %d failed\n' "$passes" "$failures"
[ "$failures" -eq 0 ]
