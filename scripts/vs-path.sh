#!/usr/bin/env bash
# Prints the Vintage Story install folder (the one holding VintagestoryAPI.dll).
# VINTAGE_STORY wins; otherwise the Linux Flatpak install is detected.
set -eu
dir="${VINTAGE_STORY:-}"
if [ -z "$dir" ] && command -v flatpak >/dev/null; then
  loc="$(flatpak info --show-location at.vintagestory.VintageStory 2>/dev/null || true)"
  [ -n "$loc" ] && dir="$loc/files/extra/vintagestory"
fi
if [ -z "$dir" ] || [ ! -f "$dir/VintagestoryAPI.dll" ]; then
  echo "Could not find VintagestoryAPI.dll. Set VINTAGE_STORY to the game folder." >&2
  exit 1
fi
echo "$dir"
