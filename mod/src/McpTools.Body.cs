using System;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.MathTools;

namespace AgentPC
{
    /// Perception, inventory, block, food and combat tools.
    public partial class McpTools
    {
        BotActions act;

        void RegisterBodyTools((string, JObject, bool) nameArg, (string, JObject, bool)[] xyz)
        {
            act = new BotActions(mod);
            var bx = new[] { P("x", "integer", "Block X", true), P("y", "integer", "Block Y", true), P("z", "integer", "Block Z", true) };
            var item = P("item", "string", "Slot id from get_inventory (right, left, bp0…, wear:Head) or part of an item code (e.g. 'bread')");
            var qty = P("quantity", "integer", "How many (default: the whole stack)");

            // ---------- perception ----------

            Add("look", "What the bot is looking at, like a player's crosshair: the first block and/or entity along its view. " +
                        "Give x/y/z or player to turn toward something first.",
                Schema(nameArg, P("range", "number", $"How far to look (default {mod.Config.Reach}, max 64)"),
                       P("player", "string", "Look at this player first"), xyz[0], xyz[1], xyz[2]),
                Control((n, a) =>
                {
                    var e = Loaded(n);
                    if (a["player"] != null) NpcManager.FaceTowards(e, Perception.EyePos(PlayerEntity(Str(a, "player"))));
                    else if (a["x"] != null) NpcManager.FaceTowards(e, new Vec3d(Num(a, "x"), Num(a, "y"), Num(a, "z")));
                    return Perception.Look(Api.World, e, Math.Clamp((double?)a["range"] ?? mod.Config.Reach, 1, 64));
                }));

            Add("scan_blocks", "Summarize blocks around the bot: what's directly ahead (blocked? drop?), notable blocks " +
                               "(containers, doors, ores, liquids) with bearing, and counts of everything else. " +
                               "Use filter to find something specific, e.g. 'log', 'ore', 'chest', 'berrybush'.",
                Schema(nameArg, P("radius", "integer", "Cube radius (default 6, max 12)"), P("filter", "string", "Only blocks whose code contains this")),
                (s, a) => mod.OnMain<object>(() =>
                {
                    var e = Loaded(Npcs.Find(Str(a, "name")));
                    return Perception.Scan(Api.World, e, Math.Clamp((int?)a["radius"] ?? 6, 1, 12), (string)a["filter"]);
                }));

            Add("get_block", "Details of one block: code, name, material, mining resistance and required tool tier, " +
                             "container/door state, distance from the bot, 'status' (the text a player sees when looking at it: " +
                             "fuel, temperature, progress...) and, when the block lists them server-side, 'actions' (what right-click " +
                             "does and with which items). Use it before and after use_block to see what changed.",
                Schema(nameArg, bx[0], bx[1], bx[2]),
                (s, a) => mod.OnMain<object>(() =>
                    Perception.BlockInfo(Api.World, BP(a), Npcs.EntityOf(Npcs.Find(Str(a, "name"))))));

            Add("read_events", "Things that happened to bots and players, after a cursor: 'damaged' (amount, type, WHO hit it " +
                               "with bearing and distance, healthFraction), 'died', 'threatened' (a creature started attacking or chasing), " +
                               "'received' (a player gave a bot items). Player events have player=true and the player's name as npc. " +
                               "Start with after=0, then pass back cursor.",
                Schema(P("after", "integer", "Return events with seq greater than this"),
                       P("name", "string", "Only this NPC"), P("limit", "integer", "Max events (default 50)")),
                (s, a) =>
                {
                    var (items, cursor) = mod.Events.Read((long?)a["after"] ?? 0, (int?)a["limit"] ?? 50, (string)a["name"]);
                    return Task.FromResult<object>(new
                    {
                        cursor,
                        events = items.Select(ev => new { seq = ev.Seq, time = ev.TimeUtc.ToString("o"), npc = ev.Npc, type = ev.Type, data = ev.Data })
                    });
                });

            // ---------- inventory ----------

            Add("get_inventory", "What the bot carries: both hands, worn clothing/armor and the backpack, with slot ids, " +
                                 "durability, tool tier, attack power and food values.",
                Schema(nameArg), Control((n, a) => act.Inventory(Loaded(n))));

            Add("equip", "Move an item between backpack, hands and clothing. to=right (main hand: tools, weapons, blocks to place), " +
                         "left (offhand: shield, torch), wear (clothing/armor), or backpack.",
                Schema(nameArg, item, P("to", "string", "right | left | wear | backpack (default right)")),
                Control((n, a) => act.Equip(Loaded(n), Str(a, "item"), (string)a["to"])));

            Add("drop_item", "Throw an item on the ground in front of the bot.",
                Schema(nameArg, item, qty), Control((n, a) => act.Drop(Loaded(n), Str(a, "item"), (int?)a["quantity"] ?? 0)));

            Add("give_item", "Hand an item to a nearby player (within reach). If their inventory is full it drops at their feet.",
                Schema(nameArg, item, P("player", "string", "Player name", true), qty),
                Control((n, a) => act.Give(Loaded(n), Str(a, "item"), (int?)a["quantity"] ?? 0, PlayerByName(Str(a, "player")))));

            Add("pick_up_items", "Pick up dropped items lying within reach (the bot also collects items it walks over).",
                Schema(nameArg, P("radius", "number", $"Default and max {mod.Config.Reach}")),
                Control((n, a) => act.PickUp(Loaded(n), (double?)a["radius"] ?? mod.Config.Reach)));

            // ---------- blocks ----------

            Add("break_block", "Mine/chop/dig a block within reach with whatever is in the right hand. Takes as long as it would " +
                               "for a player with that tool (the call waits). Fails with a reason if the tool tier is too low. " +
                               "Drops land on the ground.",
                Schema(nameArg, bx[0], bx[1], bx[2]),
                async (s, a) =>
                {
                    var (n, plan, gen) = await mod.OnMain(() =>
                    {
                        var n = Authorize(s, a);
                        if (n.Busy != null) throw new ToolException($"Busy ({n.Busy}); call stop to cancel");
                        var plan = act.BeginBreak(Loaded(n), BP(a));
                        n.Busy = $"mining {plan.Code}";
                        return (n, plan, ++n.ActionGeneration);
                    });
                    await Task.Delay(TimeSpan.FromSeconds(plan.Seconds));
                    return await mod.OnMain<object>(() =>
                    {
                        if (n.ActionGeneration != gen) throw new ToolException("Mining was cancelled");
                        n.Busy = null;
                        return act.FinishBreak(Loaded(n), plan);
                    });
                });

            Add("place_block", "Place a block from the bot's inventory at x/y/z (must be empty or replaceable, within reach, " +
                               "next to a solid block). Orientable blocks face the bot.",
                Schema(nameArg, bx[0], bx[1], bx[2], P("item", "string", "Slot id or item code of the block (default: right hand)")),
                Control((n, a) => act.Place(Loaded(n), BP(a), (string)a["item"])));

            Add("plant", "Plant seeds on farmland within reach, like a player's right-click. x/y/z is the farmland block " +
                         "(the crop's position also works). Harvest by break_block on a ripe crop, then plant again.",
                Schema(nameArg, bx[0], bx[1], bx[2], P("item", "string", "Slot id or seed code, e.g. 'seeds-flax' (default: any seeds)")),
                Control((n, a) => act.Plant(Loaded(n), BP(a), (string)a["item"])));

            Add("board", "Sit in a boat, cart or other seated vehicle within reach (a passenger seat unless helm=true). " +
                         "The bot rides along while whoever steers moves it. Use leave_seat to get off.",
                Schema(nameArg, P("target_id", "integer", "Entity id of the vehicle (from get_npc_state.nearby)"),
                       P("target", "string", "Or part of its name/code, e.g. 'boat' (nearest is chosen)"),
                       P("helm", "boolean", "Allow taking the steering seat (default false)")),
                Control((n, a) =>
                {
                    var e = Loaded(n);
                    if (a["target_id"] == null && a["target"] == null) a["target"] = "boat";
                    Npcs.Stop(n);
                    var r = act.Board(e, ResolveTarget(e, a), (bool?)a["helm"] ?? false);
                    n.Status = "riding";
                    return r;
                }));

            Add("leave_seat", "Get out of the boat or vehicle the bot is sitting in.",
                Schema(nameArg), Control((n, a) => { var r = act.LeaveSeat(Loaded(n)); n.Status = "idle"; return r; }));

            Add("use_door", "Open or close a door, gate or trapdoor within reach.",
                Schema(nameArg, bx[0], bx[1], bx[2], P("open", "boolean", "true = open, false = close, omit = toggle")),
                Control((n, a) => act.UseDoor(Loaded(n), BP(a), (bool?)a["open"])));

            Add("use_block", "Right-click a block within reach with what the bot holds in its right hand, like a player would: " +
                             "add fuel to a stove or firepit, flip a lever, use a quern... Equip the item first (or empty the hand). " +
                             "Works for blocks whose code only needs the held item; some need a real player and say so.",
                Schema(nameArg, bx[0], bx[1], bx[2],
                       P("hold_seconds", "number", "Keep holding right-click this long, for blocks that act over time (default 0, max 10)")),
                Control((n, a) => act.UseBlock(Loaded(n), n.Name, BP(a), Math.Clamp((double?)a["hold_seconds"] ?? 0, 0, 10))));

            Add("container_list", "List the contents of a chest, crate, barrel or other container within reach.",
                Schema(nameArg, bx[0], bx[1], bx[2]), Control((n, a) => act.ContainerList(Loaded(n), BP(a))));

            Add("container_put", "Put an item from the bot's inventory into a container within reach.",
                Schema(nameArg, bx[0], bx[1], bx[2], item, qty),
                Control((n, a) => act.ContainerPut(Loaded(n), BP(a), Str(a, "item"), (int?)a["quantity"] ?? 0)));

            Add("container_take", "Take an item from a container within reach into the bot's backpack.",
                Schema(nameArg, bx[0], bx[1], bx[2], P("item", "string", "Container slot number (from container_list) or part of an item code", true), qty),
                Control((n, a) => act.ContainerTake(Loaded(n), BP(a), Str(a, "item"), (int?)a["quantity"] ?? 0)));

            // ---------- body ----------

            Add("eat", "Eat food (or apply a healing item like a poultice) from the inventory. Restores satiety and/or health; " +
                       "rotten food may poison. Takes about a second.",
                Schema(nameArg, item),
                async (s, a) =>
                {
                    var (n, slotId, what, gen) = await mod.OnMain(() =>
                    {
                        var n = Authorize(s, a);
                        if (n.Busy != null) throw new ToolException($"Busy ({n.Busy}); call stop to cancel");
                        var (slotId, what) = act.BeginEat(Loaded(n), Str(a, "item"));
                        n.Busy = "eating";
                        return (n, slotId, what, ++n.ActionGeneration);
                    });
                    await Task.Delay(1100);
                    return await mod.OnMain<object>(() =>
                    {
                        if (n.ActionGeneration != gen) throw new ToolException("Eating was cancelled");
                        n.Busy = null;
                        return act.FinishEat(Loaded(n), slotId, what);
                    });
                });

            Add("attack", "Hit a creature (or, if the server allows it, a player) with what's in the right hand. Must be within " +
                          "weapon reach (~2.5 blocks) with nothing in between. One swing per call; check targetHealth and repeat.",
                Schema(nameArg, P("target_id", "integer", "Entity id from get_npc_state.nearby or read_events"),
                       P("target", "string", "Or: a player/agent name, or a creature code like 'wolf' (nearest is chosen)")),
                Control((n, a) =>
                {
                    var e = Loaded(n);
                    return act.Attack(e, ResolveTarget(e, a));
                }));
        }

        Entity ResolveTarget(Entity self, JObject a)
        {
            if (a["target_id"] != null)
                return Api.World.GetEntityById((long)a["target_id"]) ?? throw new ToolException("No entity with that id is loaded");
            string t = Str(a, "target");
            return Api.World.GetEntitiesAround(self.Pos.XYZ, 12, 12, o => o.EntityId != self.EntityId && o.Alive && o is not EntityItem)
                       .Where(o => string.Equals(Perception.NameOf(o), t, StringComparison.OrdinalIgnoreCase)
                                   || (o.Code?.Path.Contains(t, StringComparison.OrdinalIgnoreCase) ?? false))
                       .OrderBy(o => o.Pos.DistanceTo(self.Pos)).FirstOrDefault()
                   ?? throw new ToolException($"Nothing called '{t}' within 12 blocks");
        }

        ControlledNpc Authorize(string session, JObject a)
        {
            var n = Npcs.Find(Str(a, "name"));
            if (n.Dead) throw new ToolException($"'{n.Name}' is dead; spawn_npc with the same name to respawn it");
            bool allowed = n.OwnerSession == session || (n.OwnerSession == null && mod.Config.AllowUnclaimedControl);
            if (!allowed) throw new ToolException(n.OwnerSession == null
                ? $"Call connect_npc for '{n.Name}' first"
                : $"'{n.Name}' is controlled by another agent");
            return n;
        }

        static BlockPos BP(JObject a) =>
            new BlockPos((int)Math.Floor(Num(a, "x")), (int)Math.Floor(Num(a, "y")), (int)Math.Floor(Num(a, "z")), 0);
    }
}
