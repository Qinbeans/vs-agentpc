#!/usr/bin/env bash
# Runs once after the dev container is created.
set -u

echo "== .NET SDK =="
dotnet --list-sdks

echo
echo "== Vintage Story install check =="
if [ -f "$VINTAGE_STORY/VintagestoryAPI.dll" ]; then
  echo "OK: found VintagestoryAPI.dll in $VINTAGE_STORY"
else
  echo "WARNING: VintagestoryAPI.dll not found in $VINTAGE_STORY"
  echo "Set VINTAGE_STORY on your host machine to your game folder, then rebuild the container."
  echo "See README.md, step 1."
fi

echo
echo "== Installing ilspycmd (decompiler, used to check game API signatures) =="
dotnet tool install -g ilspycmd >/dev/null 2>&1 && echo "OK" || echo "ilspycmd install failed (offline?). Optional."

echo
echo "Setup finished. Next: cd mod && dotnet build"
