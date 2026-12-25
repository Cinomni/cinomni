#!/usr/bin/env bash
#
# Starts the test host the browser journeys drive, and waits until it serves.
#
# It keeps the discipline of .github/scripts/host-smoke.sh, for the same reasons:
#
#   1. The listen port must be free first. A host left over from an earlier run would answer /health at
#      once and every journey after it would be measuring a different installation.
#   2. The built assembly is launched directly, so the recorded pid IS the application and stopping it
#      leaves no orphan behind. "dotnet run" would be a launcher with a child.
#   3. Success needs "Now listening on" from THIS run's log and a healthy /health, so the evidence comes
#      from the process this script started and not from whatever holds the port.
#
# Everything lives in one directory (CINOMNI_E2E_DIR) with the library, the download staging area and
# the transcode root as siblings on one filesystem, so the hardlink the importer probes at boot says
# something about the code and not about the machine. The directory is NOT deleted here.
#
# CINOMNI_E2E_RESET=1 (default) drops the database at boot; 0 starts on the database that is there, which
# is how a journey restarts the host in the middle of its work. The credentials of the database are the
# development ones the repository already commits in docker-compose.dev.yml; the master key is random
# per run, and no administrator password exists until the journeys make one.
#
# Usage: bash tests/e2e/scripts/e2e-up.sh
set -euo pipefail

here="$(cd "$(dirname "$0")" && pwd)"
root="$(cd "$here/../../.." && pwd)"
cd "$root"

base="${CINOMNI_E2E_DIR:-${RUNNER_TEMP:-${TMPDIR:-/tmp}}/cinomni-e2e}"
port="${CINOMNI_E2E_PORT:-5290}"
url="http://127.0.0.1:$port"
database="${CINOMNI_E2E_DATABASE:-cinomni_e2e}"
configuration="${CINOMNI_BUILD_CONFIGURATION:-Debug}"
attempts="${CINOMNI_E2E_ATTEMPTS:-90}"
reset="${CINOMNI_E2E_RESET:-1}"

db_host="${CINOMNI_DB_HOST:-127.0.0.1}"
db_port="${CINOMNI_DB_PORT:-5442}"
db_user="${CINOMNI_DB_USER:-cinomni}"
db_password="${CINOMNI_DB_PASSWORD:-cinomni_dev}"

# A reset empties the storage folders below, and CINOMNI_E2E_DIR may point anywhere: a cleanup that trusted it
# blindly would be one mistyped variable away from somebody's media. So the folder is taken only when it is new
# or empty, and the line in the marker is what says so afterwards. An empty marker is of an earlier version of
# this script, which left one in any folder, and proves nothing.
marker="$base/.cinomni-e2e"
marker_line='made by tests/e2e/scripts/e2e-up.sh'
if [ ! -f "$marker" ] || [ "$(cat "$marker")" != "$marker_line" ]; then
  if [ -e "$base" ] && { [ ! -d "$base" ] || [ -n "$(ls -A "$base")" ]; }; then
    printf '%s already holds files and is not known to be a folder of the test host, so it is not used.\n' "$base" >&2
    printf 'Set CINOMNI_E2E_DIR to an empty or new folder, or delete this one if it is an old test folder.\n' >&2
    exit 1
  fi
  mkdir -p "$base"
  printf '%s\n' "$marker_line" >"$marker"
fi
pid_file="$base/host.pid"
log_file="$base/host.log"

port_in_use() {
  if (exec 3<>"/dev/tcp/127.0.0.1/$port") 2>/dev/null; then
    return 0
  fi
  return 1
}

if port_in_use; then
  printf 'Something is already listening on %s, so this run could not prove anything.\n' "$url" >&2
  printf 'Stop it (e2e-down.sh), or set CINOMNI_E2E_PORT to a free port.\n' >&2
  exit 1
fi

assembly="tests/Cinomni.E2E.Host/bin/$configuration/net10.0/Cinomni.E2E.Host.dll"
if [ ! -f "$assembly" ]; then
  printf 'Building the test host in %s, because %s does not exist yet.\n' "$configuration" "$assembly"
  dotnet build tests/Cinomni.E2E.Host --configuration "$configuration"
fi

web_root="$root/web/dist"
if [ ! -f "$web_root/index.html" ]; then
  printf 'The web client is not built (%s). Run: npm --prefix web ci && npm --prefix web run build\n' "$web_root" >&2
  exit 1
fi

# The master key is random per run: stored secrets of an earlier run are unreadable on purpose.
key_file="$base/master.key"
if [ ! -f "$key_file" ] || [ "$reset" = "1" ]; then
  umask 077
  head -c 32 /dev/urandom | base64 >"$key_file"
fi

bash "$here/make-fixtures.sh" "$base/fixtures" >/dev/null
# A reset database with the files of an earlier one left on disk is an installation that never existed,
# so a reset also empties the storage folders and the folder of "own media". The marker above says they are this script's.
if [ "$reset" = "1" ]; then
  for folder in library downloads transcodes prepared backups media trees; do
    [ -d "$base/$folder" ] && find "$base/$folder" -mindepth 1 -delete
  done
fi
[ "$reset" = "1" ] && rm -f "$base/storage-simulation.txt"
mkdir -p "$base/library" "$base/downloads" "$base/transcodes" "$base/prepared" "$base/backups" "$base/media" "$base/trees"

# Created when missing, so a developer machine needs only the server running.
if command -v psql >/dev/null; then
  if ! PGPASSWORD="$db_password" psql -h "$db_host" -p "$db_port" -U "$db_user" -d postgres -tAc \
      "select 1 from pg_database where datname='$database'" | grep -q 1; then
    PGPASSWORD="$db_password" createdb -h "$db_host" -p "$db_port" -U "$db_user" "$database"
  fi
fi

printf 'Starting %s on %s (database "%s", reset=%s)\n' "$assembly" "$url" "$database" "$reset"

export ASPNETCORE_ENVIRONMENT=Production
export ASPNETCORE_URLS="$url"
export ConnectionStrings__Cinomni="Host=$db_host;Port=$db_port;Database=$database;Username=$db_user;Password=$db_password"
export Import__LibraryRoot="$base/library"
export Import__MinVideoBytes=1
export Import__MinEpisodeBytes=1
export Downloads__Sidecar__StagingPath="$base/downloads"
export Playback__TranscodeRoot="$base/transcodes"
export Playback__PreparedRoot="$base/prepared"
export Backup__Root="$base/backups"
export Backup__Enabled=false
# Every journey signs in through the real login route from one address; the default of ten a minute is
# the product's guard against guessing and is covered by its own tests, so the suite raises it to the ceiling.
export Security__AnonymousRateLimit__Permits=1000
# The storage drill the product ships (docs/administration/storage-and-cleanup.md): the free space of each
# area comes from this file, which does not exist until a journey writes it, so nothing is simulated until
# then. The product's own default is off; only this host turns the drill tool on.
export Storage__AllowSimulation=true
export Storage__SimulationFile="$base/storage-simulation.txt"
export CINOMNI_SECRET_KEY
CINOMNI_SECRET_KEY="$(cat "$key_file")"
export CINOMNI_E2E_WEB_ROOT="$web_root"
export CINOMNI_E2E_FIXTURES="$base/fixtures"
export CINOMNI_E2E_STATE="$base/engine-state.json"
export CINOMNI_E2E_RESET="$reset"

# From the assembly's own directory: the content root is where appsettings.json sits.
(cd "$(dirname "$assembly")" && exec dotnet "$(basename "$assembly")") >"$log_file" 2>&1 &
host_pid=$!
printf '%s\n' "$host_pid" >"$pid_file"

saw_listening=0
attempt=0
while [ "$attempt" -lt "$attempts" ]; do
  attempt=$((attempt + 1))

  if ! kill -0 "$host_pid" 2>/dev/null; then
    printf 'The test host exited before answering /health. Output:\n' >&2
    cat "$log_file" >&2
    rm -f "$pid_file"
    exit 1
  fi

  if [ "$saw_listening" -eq 0 ] && grep -qF "Now listening on: $url" "$log_file"; then
    saw_listening=1
  fi

  if [ "$saw_listening" -eq 1 ] && body="$(curl -fsS --max-time 5 "$url/health" 2>/dev/null)"; then
    case "$body" in
      *'"status":"Healthy"'*|*'"status":"Degraded"'*)
        printf 'Test host up on %s after %d attempt(s); log %s\n' "$url" "$attempt" "$log_file"
        exit 0
        ;;
    esac
  fi

  sleep 1
done

printf 'The test host did not become healthy in %d attempts. Output:\n' "$attempts" >&2
cat "$log_file" >&2
exit 1
