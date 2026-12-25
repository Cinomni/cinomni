#!/usr/bin/env bash
#
# Stops the test host e2e-up.sh started: SIGTERM, then SIGKILL if it ignores it, then a wait until the
# port stops answering. A host that cannot be stopped fails the run instead of hanging it. The data
# directory is left alone on purpose (see e2e-up.sh).
#
# CINOMNI_E2E_KILL=1 skips the SIGTERM: the process goes without a word, as it does when the power goes.
#
# Usage: bash tests/e2e/scripts/e2e-down.sh
set -euo pipefail

base="${CINOMNI_E2E_DIR:-${RUNNER_TEMP:-${TMPDIR:-/tmp}}/cinomni-e2e}"
port="${CINOMNI_E2E_PORT:-5290}"
pid_file="$base/host.pid"
stop_attempts="${CINOMNI_E2E_STOP_ATTEMPTS:-30}"

port_in_use() {
  (exec 3<>"/dev/tcp/127.0.0.1/$port") 2>/dev/null
}

if [ -f "$pid_file" ]; then
  pid="$(cat "$pid_file")"
  if kill -0 "$pid" 2>/dev/null; then
    [ "${CINOMNI_E2E_KILL:-0}" = "1" ] && signal=KILL || signal=TERM
    kill -"$signal" "$pid" 2>/dev/null || true
    waited=0
    while [ "$waited" -lt "$stop_attempts" ] && kill -0 "$pid" 2>/dev/null; do
      sleep 1
      waited=$((waited + 1))
    done
    if kill -0 "$pid" 2>/dev/null; then
      printf 'The test host ignored SIGTERM for %ds; sending SIGKILL.\n' "$waited" >&2
      kill -KILL "$pid" 2>/dev/null || true
    fi
  fi
  rm -f "$pid_file"
fi

waited=0
while [ "$waited" -lt "$stop_attempts" ] && port_in_use; do
  sleep 1
  waited=$((waited + 1))
done

if port_in_use; then
  printf 'Something is still listening on port %s after the test host was stopped.\n' "$port" >&2
  exit 1
fi

printf 'Test host stopped.\n'
