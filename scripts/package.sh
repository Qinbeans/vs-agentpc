#!/usr/bin/env bash
# Builds the mod and zips it as dist/agentpc-<version>.zip.
# Copy that zip into the server's Mods folder (no need to unzip).
set -euo pipefail
root="$(cd "$(dirname "$0")/.." && pwd)"
bash "$root/scripts/build.sh" -c Release
cd "$root/mod"
version="$(grep -o '"version": *"[^"]*"' modinfo.json | head -1 | sed 's/.*"\([^"]*\)"$/\1/')"
stage="$(mktemp -d)"
cp modinfo.json bin/AgentPC.dll "$stage/"
[ -d assets ] && cp -r assets "$stage/"
[ -f "$root/LICENSE" ] && cp "$root/LICENSE" "$stage/"
mkdir -p "$root/dist"
out="$root/dist/agentpc-$version.zip"
rm -f "$out"
(cd "$stage" && zip -qr "$out" .)
rm -rf "$stage"
echo "Packaged: $out"
