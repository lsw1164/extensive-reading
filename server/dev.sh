#!/bin/bash
# Runs the app on this computer with sample data: http://localhost:5227/dev
# Nothing here reaches the real database. Telegram is used only with --telegram,
# which answers button presses for the dev bot in user-secrets (see README.md).
set -euo pipefail
cd "$(dirname "$0")"
port=8085 # Also in launchSettings.json.
if lsof -nP -iTCP:"$port" -sTCP:LISTEN >/dev/null; then
  echo "Port $port is in use. Stop the other Firestore emulator first." >&2
  exit 1
fi
gcloud emulators firestore start --host-port="127.0.0.1:$port" --quiet >/dev/null 2>&1 &
gcloud_pid=$!
stop() {
  local java_pid
  java_pid="$(lsof -nP -t -iTCP:"$port" -sTCP:LISTEN || true)"
  [ -z "$java_pid" ] || kill "$java_pid" 2>/dev/null || true
  kill "$gcloud_pid" 2>/dev/null || true
}
trap stop EXIT
profile=sample
[ "${1:-}" != "--telegram" ] || profile=telegram
echo "Open http://localhost:5227/dev"
dotnet run --project src/ExtensiveReading.Web --launch-profile "$profile"
