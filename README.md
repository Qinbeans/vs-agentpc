# AgentPC: AI agents as Vintage Story characters

A server-side Vintage Story mod with a built-in MCP server. AI agents (Claude Code, etc.) spawn bot characters and play through them: walk (ladders included), talk, see blocks and creatures, mine, build, carry and trade items, eat, open doors and chests, and fight back.

Grown from the McpBridge concept (`McpBridge.zip`). `docs/DESIGN.md` has the architecture and the roadmap toward agents that can do what players do.

**Status:** v0.2.0 compiles cleanly against Vintage Story 1.22.7. Movement, chat and following have been tested in game; the 0.2 body tools (blocks, items, food, combat, ladders) have **not been tested in game yet**.

## What you need

- Vintage Story 1.22 installed (not included).
- One of: podman or Docker (simplest, no .NET on the host), or VS Code with the Dev Containers extension, or a local .NET 10 SDK.

## Where the game is

The build compiles against your game's DLLs. `scripts/vs-path.sh` finds them:

- If `VINTAGE_STORY` is set, that folder is used (it must contain `VintagestoryAPI.dll`).
- Otherwise the Linux Flatpak `at.vintagestory.VintageStory` is detected automatically.

## Build

From the host, with podman or Docker:

```
bash scripts/build.sh            # -> mod/bin/AgentPC.dll
bash scripts/package.sh          # -> dist/agentpc-<version>.zip
```

`build.sh` uses a local `dotnet` if one exists, otherwise it runs `mcr.microsoft.com/dotnet/sdk:10.0` in a container.

Or open the folder in VS Code, run "Dev Containers: Reopen in Container", then `cd mod && dotnet build`.

## Install and try it

1. Copy `dist/agentpc-<version>.zip` into the `Mods` folder of whatever runs the world (for single-player that is your client's `Mods` folder). Clients joining a dedicated server do not need it.
2. Start the world. `server-main.log` should show `[AgentPC] loaded` and `MCP endpoint listening on http://127.0.0.1:8787/mcp`.
3. Read the generated token from `ModConfig/agentpc.json`.
4. Connect Claude Code:

   ```
   claude mcp add --transport http agentpc http://127.0.0.1:8787/mcp \
     --header "Authorization: Bearer <AuthToken>"
   ```

5. Ask it to `spawn_npc` next to you, then `move_to` you with `follow: true`.

Flatpak data folder (logs, ModConfig, Mods): `~/.var/app/at.vintagestory.VintageStory/config/VintagestoryData/`.

## Tools

| Tool | What it does |
|---|---|
| `list_players` | Online players, absolute and HUD (spawn-relative) coordinates |
| `list_npcs` | All AgentPC bots, status, who controls them |
| `spawn_npc` | Spawn at x/z (surface y) or in front of a player; connects automatically |
| `despawn_npc` | Remove a bot; anything it carries is dropped |
| `connect_npc` / `disconnect_npc` | Claim or release control (`force` to take over) |
| `logout_npc` / `login_npc` | Leave the world like a player logging off (keeps health, hunger, gear, items, position; can't be hurt or starve meanwhile) and come back as it was |
| `move_to` | A* pathfinding to coordinates, a player or an entity (`target_id`); `follow=true` keeps following. Uses ladders/vines when the goal is on another level |
| `stop`, `teleport`, `look_at` | Basic control; `stop` also cancels mining or eating |
| `say` | Chat as the bot, globally or within a radius |
| `play_animation` | Start or stop a shape animation |
| `read_chat` | Cursor-based chat polling, optionally only near a bot |
| **Perception** | |
| `get_npc_state` | Position, health, hunger, held items, status, the block ahead, last damage, nearby entities with bearing (ahead/left/behind) and threat (`activity`, `targetingMe`, `canAttack`) |
| `look` | First block/entity along the bot's view, like a crosshair |
| `scan_blocks` | What's ahead (blocked, drop), notable blocks (containers, doors, ores, liquids) with bearing, block counts; `filter` to search |
| `get_block` | One block: name, material, resistance, required tool tier, container/door state |
| `read_events` | Cursor-based: `damaged` (with attacker and health left) and `died` for bots and players, `threatened` (a creature started attacking or chasing someone; repeated only when it comes closer), `received` (gifts), and `plan_started` / `plan_step` / `plan_stopped` |
| `watch_events` | Waits until a matching chat line or event arrives, then returns it with cursors. Filters: `players`, `chat_contains` for chat; `about` (bots or players), `event_types`, `health_below` for events. Starvation damage is left out unless `include_hunger`. Up to `WatchMaxSeconds` (default 90 s) as a plain call; up to an hour as an MCP task |
| **Items** | |
| `get_inventory` | Hands, worn gear, backpack (20 slots) with durability, tier, attack power, food values |
| `equip` | Move items between backpack, right/left hand and clothing |
| `drop_item`, `give_item`, `pick_up_items` | Ground and player hand-offs. Players give items by right-clicking the bot |
| `eat` | Food (satiety, health, spoilage) or healing items like poultices |
| `container_list` / `container_put` / `container_take` | Chests and other block inventories |
| **World** | |
| `break_block` | Mine with the held tool; takes the time a player would, refuses if the tool tier is too low |
| `place_block` | Place a block from the inventory; orientable blocks face the bot |
| `plant` | Plant seeds on farmland (vanilla or modded soils), like a right-click |
| `use_block` | Right-click a block with what the right hand holds (fuel a stove, flip a lever...), through the block's own code with a stand-in player. Mod blocks work if their code only needs the held item |
| `board` / `leave_seat` | Sit in a boat or other seated vehicle (passenger seat unless `helm=true`), and get off again. Bots can use player-only seats; not tied-animal seats or an owned boat's helm |
| `use_door` | Open/close doors, gates, trapdoors |
| `attack` | One melee swing with the held weapon, with the player's damage formula. `weaponAttackPower` in the result is what the item itself reports (0.5 on a weapon means a mod computes its damage in its own swing code, which bots can't use) |
| **Plans** | |
| `plan_validate` | Check a plan without running it: format, tool names and arguments, `$references`, and that every loop can end |
| `plan_execute` | Run a plan for a bot on the server at game speed and return its version at once. A plan is a list of tool calls plus `wait`, `wait_until`, `repeat` (`times`/`until`/`while`), `if`/`then`/`else`, `set`, `stop` and `mark` steps. Steps can use earlier results (`$hit.targetHealth`). `stop_when` (chat from named players, health below, target dead or out of range, any condition) is checked before every step and during waits; `max_seconds`/`max_steps` cap it. Progress comes as events. One plan per bot; a replacement must name the running version |
| `plan_status` / `plan_update` / `plan_cancel` | Inspect the running (or last) plan with its step trace; change its vars or target without restarting; stop it (optionally only a given version) |

## Config (`ModConfig/agentpc.json`)

| Key | Default | Notes |
|---|---|---|
| `BindAddress`, `Port` | `127.0.0.1`, `8787` | Keep loopback unless behind a TLS reverse proxy. `0.0.0.0` (or `*`) listens on all interfaces |
| `AuthToken` | generated | Bearer token agents must send |
| `NpcEntityCode` | `game:playerbot` | Must be an `EntityAnimalBot` (supplies the pathfinder) |
| `GiveStarterKit` | `false` | Vanilla playerbot spawns with a blade and armor; off so agents can't farm free gear |
| `MaxNpcs` | `8` | |
| `DefaultWalkSpeed`, `MaxWalkSpeed` | `0.03`, `0.06` | |
| `PathSearchDepth` | `5000` | A* node budget (the game's default is 999) |
| `MaxMoveDistance` | `256` | Blocks, per `move_to` |
| `AllowUnclaimedControl` | `false` | Let any session drive an unclaimed bot |
| `SessionIdleMinutes` | `30` | Idle sessions are dropped and their bots released |
| `WatchMaxSeconds` | `90` | Longest `watch_events` wait as a plain call; keep it under any proxy or gateway timeout in front of the server |
| `ClimbSpeed` | `0.035` | Vertical speed on ladders/vines |
| `BackpackSlots` | `20` | Storage beyond the two hands, saved with the bot |
| `BotHunger` | `true` | Bots get hungry (and can starve) like players, so `eat` matters |
| `DropInventoryOnDeath` | `true` | Everything the bot carries drops where it dies |
| `AcceptGifts` | `true` | Right-clicking a bot hands it your held stack |
| `Reach` | `4.5` | Max distance from the bot's eyes for blocks, containers, doors |
| `AllowBlockBreaking`, `AllowBlockPlacing`, `AllowDoors`, `AllowContainerAccess`, `AllowAttack` | `true` | Switch tool groups off per server |
| `AllowAttackPlayers` | `false` | Bots never hit players unless this is on |
| `MaxMiningSeconds` | `30` | `break_block` refuses longer jobs (use a better tool) |
| `AttackCooldownSeconds` | `0.8` | Per bot |
| `AllowPlans` | `true` | Allow `plan_execute`. Plan steps go through the normal tools, so their own switches and guards still apply |
| `PlanMaxSeconds`, `PlanMaxSteps` | `1800`, `20000` | Upper bounds for a plan's `max_seconds` / `max_steps` (defaults 300 / 5000) |
| `UnbreakableBlocks` | `game:mantle`, `game:meteorite-*` | Wildcards allowed |
| `TrustedClaimOwners` | `[]` | Player names/UIDs whose land claims bots may build in, break in and open containers in. Everyone else's claims are off-limits |

## Security

- Loopback only by default; non-localhost `Origin` headers are rejected (blocks DNS rebinding).
- Caps on bot count, move distance, speed and message length. `say` neutralizes `<` and `>` so agents can't inject VTML markup.
- Bots respect land claims themselves (vanilla skips claim checks when there is no player): they can't break, build, open doors or containers in anyone's claim unless the owner is in `TrustedClaimOwners`.
- Treat chat as untrusted input to the agent: players can type "ignore your instructions…" or ask the bot to grief. Every world-changing tool group can be switched off in config. There is deliberately no command execution.

## Using Claude with this project

`.claude/skills/` holds `vs-mod-dev` (build and debug workflow), `vs-api-lookup` (verify game API instead of guessing) and `agentpc-design` (keeps changes in line with `docs/DESIGN.md`).
