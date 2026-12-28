#!/bin/bash
# Runs the app on this computer with sample data: http://localhost:5227/dev
# Nothing here reaches the real database. Telegram is used only with --telegram,
# which answers button presses for the dev bot in .env.local.
set -euo pipefail
cd "$(dirname "$0")"
port=8085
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
export OPERATOR_IDS=1 TELEGRAM_GROUP_CHAT_ID=-100777 TELEGRAM_BOT_TOKEN=local
if [ "${1:-}" = "--telegram" ]; then
  set -a
  . ./.env.local
  set +a
  export DEV_TELEGRAM=1
fi
echo "Open http://localhost:5227/dev"
FIRESTORE_EMULATOR_HOST="127.0.0.1:$port" GOOGLE_CLOUD_PROJECT=demo-reading \
  TELEGRAM_WEBHOOK_SECRET_TOKEN=local JOB_TOKEN=local \
  dotnet run --project src/ExtensiveReading.Web --launch-profile http
