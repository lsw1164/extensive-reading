#!/bin/bash
# Builds the app image and deploys it: ./deploy.sh extensive-reading-dev
# Settings and secrets stay as they are on the service. Extra arguments go to "gcloud run deploy".
set -euo pipefail
cd "$(dirname "$0")"
project="${1:?Usage: ./deploy.sh <project-id> [gcloud run deploy options]}"
shift
region=us-central1
registry="$region-docker.pkg.dev"
tag="$(git rev-parse --short=12 HEAD)"
[ -z "$(git status --porcelain -- .)" ] || tag="$tag-$(date +%Y%m%d%H%M%S)" # Not exactly that commit.

DOTNET_CONTAINER_REGISTRY_UNAME=oauth2accesstoken \
DOTNET_CONTAINER_REGISTRY_PWORD="$(gcloud auth print-access-token)" \
  dotnet publish src/ExtensiveReading.Web -c Release --os linux --arch x64 /t:PublishContainer --nologo -v q \
  -p:PublishReadyToRun=true -p:ContainerRegistry="$registry" -p:ContainerRepository="$project/extensive-reading/web" -p:ContainerImageTag="$tag"

gcloud run deploy extensive-reading --project "$project" --region "$region" --quiet \
  --image "$registry/$project/extensive-reading/web:$tag" "$@"
