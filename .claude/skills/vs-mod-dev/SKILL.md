---
name: vs-mod-dev
description: Build, package, install and debug the AgentPC Vintage Story mod in this repo. Use when asked to compile, package, install, test, or troubleshoot the mod or its MCP endpoint.
---

# AgentPC mod workflow

## Layout

- `mod/`: `modinfo.json`, `AgentPC.csproj`, `src/*.cs`. Server-only; no assets yet.
- `docs/DESIGN.md`: architecture, verified API facts, roadmap. Read it before changing behavior.
- The game's DLLs are not in the repo. `scripts/vs-path.sh` finds them (`VINTAGE_STORY`, else the Flatpak install).

## Commands

- Build: `bash scripts/build.sh` (local dotnet, or the .NET 10 SDK image via podman/docker). Inside the dev container: `cd mod && dotnet build`.
- Package: `bash scripts/package.sh` → `dist/agentpc-<version>.zip`.
- Stale caches: delete `mod/obj` and `mod/bin`, rebuild.

## Rules

1. Game 1.22 = net10.0. Keep `AgentPC.csproj`, `devcontainer.json`, `build.sh` and the release workflow in sync.
2. Never invent game API names. Check with `vs-api-lookup` first.
3. Every tool's game logic runs inside `mod.OnMain(...)`. Never touch entities from an HTTP thread.
4. Use `Entity.Pos`, not the obsolete `ServerPos`. Qualify `System.Func` (the API declares its own `Func`).
5. After a change, build and report the real compiler output.
6. Testing in game happens on the host; neither the container nor Claude can run the game window.

## Testing the endpoint

With the world running, from the host:

```
TOKEN=$(jq -r .AuthToken ~/.var/app/at.vintagestory.VintageStory/config/VintagestoryData/ModConfig/agentpc.json)
curl -si http://127.0.0.1:8787/mcp -H "Authorization: Bearer $TOKEN" -H 'Content-Type: application/json' \
  -d '{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18"}}'
```

Reuse the returned `Mcp-Session-Id` header for `tools/list` and `tools/call`.

## Debugging

- Logs: `Logs/server-main.log` in the data folder (Flatpak: `~/.var/app/at.vintagestory.VintageStory/config/VintagestoryData/`). Search for `[AgentPC]`.
- "Could not start MCP endpoint": port in use or bind address not allowed.
- Bot doesn't move: check `get_npc_state` status (`no path`, `stuck`); raise `PathSearchDepth` for long routes.
