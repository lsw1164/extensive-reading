#!/bin/bash
# Runs every test, starting a throwaway Firestore emulator for the storage tests.
set -euo pipefail
cd "$(dirname "$0")"
port="${FIRESTORE_TEST_PORT:-8086}"
if lsof -nP -iTCP:"$port" -sTCP:LISTEN >/dev/null; then
  echo "Port $port is in use. Set FIRESTORE_TEST_PORT to another one." >&2
  exit 1
fi
log="$(mktemp)"
gcloud emulators firestore start --host-port="127.0.0.1:$port" --quiet >"$log" 2>&1 &
gcloud_pid=$!
stop() {
  local java_pid
  java_pid="$(lsof -nP -t -iTCP:"$port" -sTCP:LISTEN || true)"
  [ -z "$java_pid" ] || kill "$java_pid" 2>/dev/null || true
  kill "$gcloud_pid" 2>/dev/null || true
}
trap stop EXIT
dotnet build --nologo -v q
for _ in $(seq 60); do
  curl -fs -m 2 "http://127.0.0.1:$port/" >/dev/null && ready=1 && break
  kill -0 "$gcloud_pid" 2>/dev/null || break
  sleep 0.5
done
if [ -z "${ready:-}" ]; then
  echo "The Firestore emulator did not start:" >&2
  cat "$log" >&2
  exit 1
fi
FIRESTORE_EMULATOR_HOST="127.0.0.1:$port" dotnet test --no-build --nologo "$@"
