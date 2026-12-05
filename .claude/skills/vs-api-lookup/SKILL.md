---
name: vs-api-lookup
description: Look up Vintage Story modding API classes, method signatures, entity JSON and vanilla behavior. Use before writing code that touches the game API (entities, inventories, blocks, recipes, pathfinding, events).
---

# Looking things up without guessing

Memory of the Vintage Story API is often wrong or out of date. Verify against the installed game.

## Sources, in order

1. The installed game (`bash scripts/vs-path.sh` prints its folder):
   - `VintagestoryAPI.xml`: doc comments for the API; grep for `T:`, `M:`, `P:` member names.
   - Decompile a type: `ilspycmd -t Vintagestory.GameContent.EntityPlayerBot -r $VS -r $VS/Lib -r $VS/Mods $VS/Mods/VSSurvivalMod.dll`. On the host without .NET, run it in `mcr.microsoft.com/dotnet/sdk:10.0` (`dotnet tool install -g ilspycmd`; mount the game with `--security-opt label=disable`).
   - `assets/survival/entities/`, `blocktypes/`, `itemtypes/`, `recipes/` for vanilla JSON.
2. Source on GitHub: github.com/anegostudios (`vsapi`, `vsessentialsmod`, `vssurvivalmod`). May be ahead of or behind the installed version.
3. The wiki (https://wiki.vintagestory.at, "Modding:" pages); note each page's verified version.

## Where things live

- `VintagestoryAPI.dll`: `Vintagestory.API.*` (Entity, IServerEventAPI, ItemSlot, BoolRef in `.Datastructures`).
- `Mods/VSEssentials.dll`: `Vintagestory.Essentials` (WaypointsTraverser, PathTraverserBase), `Vintagestory.GameContent` behaviors (EntityBehaviorNameTag).
- `Mods/VSSurvivalMod.dll`: `Vintagestory.GameContent` (EntityPlayerBot, EntityAnimalBot, EntityBehaviorSeraphInventory, BEBehaviorDoor).

## Reporting

- Say where each fact came from (decompiled type, XML, file path or URL).
- Record newly verified facts in `docs/DESIGN.md` under "Verified against".
