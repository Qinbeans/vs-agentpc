# AgentPC design

Goal: an MCP server inside a Vintage Story server that lets AI agents act roughly like players: walk, talk, carry items, mine, place, use doors and chests, use items, attack, craft, give and receive items.

## Architecture

```mermaid
flowchart TD
    Agent["Agent (Claude Code, etc.)"]
    Http["McpHttpServer<br/>HttpListener, thread pool"]
    Tools["McpTools + McpTools.Body"]
    Main["mod.OnMain(...)<br/>EnqueueMainThreadTask"]

    subgraph Game["Game main thread"]
        Npcs["NpcManager<br/>registry, follow tick 250 ms, climb tick 50 ms"]
        Path["wppathTraverser<br/>vanilla A*, ticked by the entity"]
        Ladders["Ladders<br/>find climbable column, drive WalkVector.Y"]
        Act["BotActions<br/>reach + claim guards; blocks, items, food, combat"]
        Body["AgentBehavior (added in code)<br/>backpack, damage/death hooks"]
        Logs["ChatLog / EventLog<br/>cursor ring buffers"]
    end

    Players((Players))

    Agent -- "POST /mcp<br/>JSON-RPC, Bearer token, Mcp-Session-Id" --> Http
    Http -- tools/call --> Tools
    Tools --> Main
    Main --> Npcs
    Main --> Act
    Main --> Logs
    Npcs -- "NavigateTo_Async / Stop" --> Path
    Npcs -- "A* failed, goal on another level" --> Ladders
    Act --> Body
    Body -- "damaged / died" --> Logs
    Players -- "PlayerChat" --> Logs
    Players -- "right-click with item" --> Body
```

- **Transport:** MCP Streamable HTTP, plain JSON responses only. No SSE, so agents poll `read_chat` and `get_npc_state`, or wait with `watch_events`.
- **Tasks:** `tools/call` on a tool registered with `AddLong` (today `watch_events`, `execution.taskSupport: optional`) can run as an MCP task, in either dialect:
  - 2025-11-25 core: the client sends `params.task`; the server returns `{task}`, and the client uses `tasks/get`, `tasks/result` (blocks until done), `tasks/list` and `tasks/cancel`. A tool result with `isError` makes the task `failed`.
  - `io.modelcontextprotocol/tasks` extension: the client declares it in `params._meta["io.modelcontextprotocol/clientCapabilities"]`; the server returns a flat `CreateTaskResult` (`resultType: "task"`), and `tasks/get` inlines the result once `completed`.
  - Task ids are 128 random bits, visible only to the session that made them, and live 1 hour. Each session can have at most 8 running. They are dropped with the session.
  - There is no push: `notifications/tasks*` would need an SSE stream, so clients poll (`pollInterval` 5 s) or block on `tasks/result`.
- **Threading:** every game-state access goes through `OnMain`. HTTP threads never touch entities.
- **Ownership:** an MCP session connects to a bot (`spawn_npc` connects automatically); control tools reject other sessions. `DELETE /mcp` or `SessionIdleMinutes` of inactivity releases it. Ownership is not persisted.
- **Bot entity:** vanilla `game:playerbot` (class `EntityPlayerBot : EntityAnimalBot : EntityAgent`). It brings hands (gear slots 15/16), clothing (slots 0–14), item pickup (`collectitems`), A* pathfinding and chunk saving. Because nothing custom is needed, the mod is server-only (`side: Server`, `requiredOnClient: false`).
- **Persistence:** bots save with the world, tagged by the `agentpcName` watched attribute, and are re-registered via `Event.OnEntityLoaded` when their chunk loads.
- **Body:** `NpcManager.AttachBody` inserts `AgentBehavior` at the front of the bot's server behaviors (on spawn and on every chunk load). It owns a 20-slot `InventoryGeneric` backpack kept in `Entity.Attributes`, takes picked-up items before the hands do, and reports damage (via `EntityBehaviorHealth.onDamaged`) and death to the `EventLog`. With `BotHunger`, a vanilla `EntityBehaviorHunger` is attached the same way.
- **Ladders:** vanilla A* only steps up one block or drops a few, so a ladder shaft is "no path". When navigation fails and the goal is 2+ blocks up or down, `Ladders.Find` scans a 24-block radius for a climbable column linking the two levels, the bot walks to its foot (or top), and `OnClimbTick` sets `WalkVector.Y` while it touches the column. Physics suspends gravity and adds `WalkVector` to motion while `Controls.IsClimbing`. Then it steps onto a landing and pathing resumes. Up to 4 ladders per move.

## Verified against 1.22.7 (decompiled / compiled, Dec 2026)

- `EntityAnimalBot.wppathTraverser` is a public `PathTraverserBase` (a `WaypointsTraverser`), ticked in the entity's `OnGameTick`.
- `NavigateTo_Async(Vec3d target, float speed, float targetDistance, Action goalReached, Action stuck, Action noPath = null, int searchDepth = 999, ...)`. Returns false if a search is already pending; call `Stop()` first. If `noPath` is null it silently walks in a straight line instead.
- `EntityPlayerBot.OnEntitySpawn` gives the items in the entity JSON's `attributes.inventory` (a blade and improvised armor). AgentPC discards them unless `GiveStarterKit`.
- `Entity.ServerPos` is obsolete in 1.22 ("Use Pos instead").
- `BoolRef` is in `Vintagestory.API.Datastructures`; the API also declares its own `Func<>` delegates, so `System.Func` must be qualified.
- `Entity.Attributes` is written by `ToBytes` only when `!forClient`: saved, never synced. Good for the backpack.
- `EntityAgent.OnInteract` (the player melee path) does `(byEntity as EntityPlayer).Player`, which throws for a bot. `BotActions.Attack` repeats its formula instead: `GetAttackPower` (0.5 bare-handed), `meleeWeaponsDamage` stat, `GetDamageToEntity`, `ReceiveDamage`, `DidAttack`. Since v0.3.0 it also applies `mechanicalsDamage` against mechanical targets and calls `Collectible.OnAttackingWith` before the hit (durability loss and any modded on-hit code), as the player path does. Checked on a headless 1.22.7 server: a bot with an iron Blackguard shortsword hits for 5.25 (its attack power) and the blade loses 1 durability.
- `CollectibleObject.tryEatStop` ends with `player.InventoryManager...` (null for bots). `BotActions.FinishEat` repeats the rest: spoilage multipliers, `ReceiveSaturation`, `EatenStack`, intoxication, heal/poison via `ReceiveDamage`.
- Non-player health regen ignores hunger (`EntityBehaviorHealth.ApplyRegenAndHunger`), so without `BotHunger` food would only matter for the few foods with a `health` value.
- Mining: `OnBlockBreaking` makes no progress when `RequiredMiningTier > 0` and the tool tier is lower, or the tool has no speed for the material. Time = `GetResistance` / (`MiningSpeed[material]` × `ToolMiningSpeedModifier`, or 1). `OnBlockBrokenWith` and `DamageItem` are bot-safe.
- `Block.CanPlaceBlock` skips the claim check when `byPlayer == null`, so AgentPC checks claims itself (`BotActions.RequireClaimAccess`).
- Gear inventory (`InventoryGear`, 19 slots): 0–14 clothing (`EnumCharacterDressType`), 15/16 hands, 17/18 bag slots that only take bags.
- AI threat: `EntityBehaviorTaskAI.TaskManager.ActiveTasksBySlot` → `AiTaskBaseTargetable.TargetEntity`. Task class names (`AiTaskMeleeAttack`, `AiTaskSeekEntity`, `AiTaskFleeEntity`…) give the activity.
- `Event.OnEntityLoaded` fires from `ServerMain.LoadEntity` after `Initialize`, for chunk-loaded entities only (not for `SpawnEntity`).

## Not yet verified in game

- v0.2.4: seat poses (the server logs "gave game:playerbot 190 player animations"; still not seen in a client). The `playerbot` entity type lists only some of the player's animations, so the boat seat's `StartAnimation("sitboatidle")` did nothing and seated bots looked like they were standing (seen in game). `AgentPCModSystem.AssetsFinalize` copies the player's untriggered animations the bot lacks. Assumed, not yet seen: clients get these from the server's entity types; if not, they still play from the shape's CRC with default blending.
- v0.2.3: bots in boat seats. `EntityRideableSeat.CanMount` (and so `EntityAgent.TryMount`) accepts only `EntityPlayer`, so `BotActions.Mount` repeats `TryMount` after the check, calling the protected `doMount` by reflection. Tied-animal seats and an owned boat's helm stay off limits. On chunk reload `EntityAgent.Initialize` re-runs `TryMount`, so a seated bot is dropped from the seat then.
- v0.2.3: `use_block` and `get_block` status/actions call player-facing block code (`OnBlockInteractStart/Step/Stop`, `GetPlacedBlockInfo`, `GetPlacedBlockInteractionHelp`) with `BotPlayer`, a stand-in `IServerPlayer`. Its hotbar slots are the bot's hands, its game mode is Survival and its `Entity` is null. `IPlayer` has an internal abstract member (`IsInInteractionRangeOf(BlockPos, float)`), so the csproj publicizes just that member with Krafs.Publicizer 2.3.2 (build-time only). Verified that the runtime loads `BotPlayer` against the unmodified API. Re-check after game updates.
- v0.3.0: threat events. A creature is reported again only when it comes at least 4 blocks closer than at its last report, or after it left the target alone for 60 s. (Before, one that flipped between chasing and idle was reported every time.)
- v0.2.3: `PlayerWatch` hooks each player's `EntityBehaviorHealth.onDamaged` (on `PlayerNowPlaying` and `PlayerRespawn`) and `PlayerDeath`, and every 500 ms scans 24 blocks around players and bots for creatures whose AI is attacking or chasing them (`threatened`, once per creature and target).
- `ChatLog.OnPlayerChat` strips VTML and a `Name:` prefix: an assumption about how the message is formatted when the event fires.
- Everything from v0.2: ladder climbing feel and `ClimbSpeed`, exiting at the top, entering from the top going down; swing/eat animations on a bot (driven through `ServerControls.LeftMouseDown` and `AnimManager`); placement fallback for orientable blocks (`side`/`horizontalorientation` variant facing the bot); gift right-click not clashing with vanilla's creative sneak-click that clears a playerbot's inventory; hunger on a bot.

## Plans (v0.3.0)

`plan_execute` runs a bot's step list on a thread-pool task (`McpTools.Plans.cs`). Each tool step calls the tool's normal handler with the starting session, so authorization, reach, claims, cooldowns and config switches all apply as if the agent had called it; conditions and stop checks run on the main thread through `OnMain`. Guarantees:

- One plan per bot. Replacing needs the running version (`replace_version`), so two agents (or one agent's stale loop) can't silently overwrite each other's plans.
- A plan always ends: every `repeat` needs `times`, `until` or `while`; `max_seconds` and `max_steps` are capped by config; a loop with no tool call or wait is paced at 20 checks a second.
- It stops by itself when the bot dies, despawns, unloads, or the session loses control (session expiry, `disconnect_npc`, another agent's `connect_npc force`), and at server shutdown.
- Plans can't call plan tools, `watch_events`, or tools that create, remove or hand over bots.
- `plan_stopped` carries the reason (`completed`, `stopped`, `chat`, `health`, `target_dead`, `target_lost`, `condition`, `step_failed`, `time_limit`, `step_limit`, `cancelled`, `replaced by vN`, `lost_control`, `bot_dead`, `bot_gone`, `bot_unloaded`, `server_stopping`, `error`) and the last 40 steps.

Tested on a headless 1.22.7 server (bots only): a fight loop (approach, attack with retry on cooldown, until the target is low) swings about once a second; chat stop, replace by version, `plan_update`, cancel, time limit, failed steps and lost control each end the plan with the right reason. Not yet tested with players or with modded weapons, and not moving: a server with no players doesn't simulate entities, so `move_to` (and so the chase part of a fight plan, `move_to(target_id)`) needs an in-game test.

Not done: notifying clients when the tool list changes (`notifications/tools/list_changed`). The server answers plain POSTs and has no stream to push it on; clients pick up new tools when they reconnect.

## Roadmap

Done in v0.2: gifts, backpack, hand/clothing sync, drop-all on death and despawn, `get_inventory`, `equip`, `drop_item`, `give_item`, `pick_up_items`, `break_block`, `place_block`, `use_door`, containers, `eat`, `attack`, `look`, `scan_blocks`, `get_block`, `read_events`, ladder climbing, reach and claim guards, per-group config switches, unbreakable list, attack cooldown.

Still open:

- **Crafting:** `list_craftable` / `craft` with a simplified grid matcher (vanilla `GridRecipe.Matches`/`ConsumeInput` need an `IPlayer`).
- **Use held item / right-click blocks:** `use_held_item`, `interact_entity`, and per-type support for levers, firepits, querns… (`Block.OnBlockInteractStart` needs an `IPlayer`).
- **Ranged attacks** (bows, spears, slings) and shields.
- **Swimming out of deep water**, jumping gaps, pillar-jumping (place a block under yourself).
- **Meals** in bowls/pots (`BlockMeal` has its own nutrition path).
- Per-bot rate limits beyond the attack cooldown; block allow-lists.

### What needs a real player

`IPlayer.Entity` is typed `EntityPlayer`, so a fake `IPlayer` is not workable. Use entity-based APIs.

| Action | API | Without a player? |
|---|---|---|
| Break block | `CollectibleObject.OnBlockBrokenWith(world, Entity, ItemSlot, BlockSelection, dropMul)`; empty hand: `block.OnBlockBroken(world, pos, null)` | Yes |
| Mining time | Compute from `Block.Resistance`, `RequiredMiningTier` vs `ToolTier`, `MiningSpeed[material]` | Don't call `GetMiningSpeed`/`OnGettingBroken` (use `forPlayer.Entity`) |
| Place block | `Block.TryPlaceBlock(world, IPlayer, ItemStack, BlockSelection, ref string failureCode)` | Partly: orientable blocks and doors use `byPlayer.Entity`. try/catch, fall back to `SetBlock` |
| Doors | `BEBehaviorDoor.ToggleDoorState(IPlayer, bool)` | Yes (the game passes null itself) |
| Containers | `IBlockEntityContainer.Inventory` + `ItemSlot.TryPutInto` | Yes |
| Right-click block | `Block.OnBlockInteractStart(world, IPlayer, BlockSelection)` | No: support per type |
| Use held item | `OnHeldInteractStart(...)`, `OnHeldAttackStart(...)` | In principle; items may cast to `EntityPlayer`, test each |
| Interact entity | `Entity.OnInteract(EntityAgent, ItemSlot, Vec3d, EnumInteractMode)` | Yes |
| Attack | `target.ReceiveDamage(new DamageSource{...}, dmg)`; `GetAttackPower`, `AttackRange` | Yes |
| Craft (grid) | `world.GridRecipes`, `ResolvedIngredients`, `Output.ResolvedItemStack` | Write a simplified matcher; vanilla `Matches`/`ConsumeInput` need `IPlayer` |
| Land claims | `world.Claims.Get(BlockPos)` | Check yourself; `TryAccess` needs `IPlayer` |

These signatures came from reading source; recheck each with `ilspycmd` before use.

### Later

- SSE stream or resource subscriptions to push chat instead of polling.
- Per-agent tokens with scopes (chat-only vs full control).
