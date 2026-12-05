#!/usr/bin/env bash
# Builds the mod. Uses a local dotnet if there is one (e.g. inside the dev container);
# otherwise runs the official .NET 10 SDK image with podman or docker, so the host
# needs no .NET install. Extra arguments go to `dotnet build` (e.g. -c Release).
set -euo pipefail
root="$(cd "$(dirname "$0")/.." && pwd)"
vs="$(bash "$root/scripts/vs-path.sh")"

if command -v dotnet >/dev/null; then
  cd "$root/mod" && VINTAGE_STORY="$vs" exec dotnet build "$@"
fi

image="mcr.microsoft.com/dotnet/sdk:10.0"
if command -v podman >/dev/null; then
  engine=podman; user=(--userns=keep-id)
elif command -v docker >/dev/null; then
  engine=docker; user=(-u "$(id -u):$(id -g)")
else
  echo "Need dotnet, podman or docker." >&2; exit 1
fi

# label=disable: the game folder lives outside the project, and SELinux (Fedora)
# would otherwise block the container from reading it.
exec "$engine" run --rm "${user[@]}" --security-opt label=disable \
  -v "$vs":/vintagestory:ro -v "$root":/work -w /work/mod \
  -e VINTAGE_STORY=/vintagestory -e HOME=/tmp -e DOTNET_CLI_TELEMETRY_OPTOUT=1 -e DOTNET_NOLOGO=1 \
  "$image" dotnet build "$@"
