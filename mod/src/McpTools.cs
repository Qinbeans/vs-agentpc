using System;
using System.Collections.Generic;
using System.Linq;
using Func2 = System.Func<AgentPC.ChatEntry, bool>;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;

namespace AgentPC
{
    /// Tool catalogue. Each handler runs its game logic inside mod.OnMain(...).
    public partial class McpTools
    {
        static readonly Regex ValidName = new(@"^[A-Za-z0-9_\- ]{1,24}$");

        delegate Task<object> Handler(string session, JObject args);
        delegate Task<object> LongHandler(string session, JObject args, ToolRun run);

        readonly AgentPCModSystem mod;
        readonly Dictionary<string, Handler> handlers = new();
        readonly Dictionary<string, LongHandler> longHandlers = new();
        public JArray Definitions { get; } = new();

        ICoreServerAPI Api => mod.Api;
        NpcManager Npcs => mod.Npcs;

        public McpTools(AgentPCModSystem mod)
        {
            this.mod = mod;
            var nameArg = P("name", "string", "NPC name", true);
            var xyz = new[] { P("x", "number", "World X"), P("y", "number", "World Y"), P("z", "number", "World Z") };

            Add("list_players", "List online players with absolute and spawn-relative positions.",
                Schema(), (s, a) => mod.OnMain<object>(() =>
                    Api.World.AllOnlinePlayers.Where(p => p.Entity != null).Select(p => new
                    {
                        name = p.PlayerName, uid = p.PlayerUID,
                        pos = Pos(p.Entity.Pos.XYZ), hudPos = Hud(p.Entity.Pos.XYZ)
                    }).ToList()));

            Add("list_npcs", "List all MCP-managed NPCs, who controls them and what they are doing.",
                Schema(), (s, a) => mod.OnMain<object>(() => Npcs.All.Select(n =>
                {
                    var e = Npcs.EntityOf(n);
                    return new
                    {
                        name = n.Name, loaded = e != null, pos = e == null ? null : Pos(e.Pos.XYZ),
                        status = n.Status, controlledByYou = n.OwnerSession == s, claimed = n.OwnerSession != null
                    };
                }).Concat(Npcs.Logouts.Names.Select(n => new
                {
                    name = n, loaded = false, pos = (object)null, status = "logged out", controlledByYou = false, claimed = false
                })).ToList()));

            Add("logout_npc", "Log a bot out like a player leaving: it disappears from the world with everything it has " +
                              "(health, hunger, clothes, items, position) and can't be hurt or starve until login_npc.",
                Schema(nameArg), Control((n, a) => { Npcs.Logout(n); return new { loggedOut = n.Name }; }));

            Add("login_npc", "Bring a logged-out bot back where it left, as it was, and connect to it.",
                Schema(nameArg, P("near_player", "string", "Log in next to this player instead of where it left")),
                (s, a) => mod.OnMain<object>(() =>
                {
                    Vec3d at = null;
                    if (a["near_player"] != null)
                    {
                        var pe = PlayerEntity(Str(a, "near_player"));
                        at = pe.Pos.XYZ.Add(pe.Pos.GetViewVector().ToVec3d().Mul(2));
                    }
                    var npc = Npcs.Login(Str(a, "name"), at, s);
                    var e = Npcs.EntityOf(npc);
                    return new { loggedIn = npc.Name, pos = Pos(e.Pos.XYZ) };
                }));

            Add("spawn_npc", "Spawn a new NPC and connect to it. Give near_player, or x/z (y optional: surface).",
                Schema(nameArg, P("near_player", "string", "Spawn 2 blocks in front of this player"), xyz[0], xyz[1], xyz[2]),
                (s, a) => mod.OnMain<object>(() =>
                {
                    string name = Str(a, "name");
                    if (!ValidName.IsMatch(name)) throw new ToolException("Name must be 1-24 letters, digits, space, _ or -");

                    Vec3d pos;
                    if (a["near_player"] != null)
                    {
                        var pe = PlayerEntity(Str(a, "near_player"));
                        pos = pe.Pos.XYZ.Add(pe.Pos.GetViewVector().ToVec3d().Mul(2));
                    }
                    else
                    {
                        double x = Num(a, "x"), z = Num(a, "z");
                        double y = a["y"] != null ? Num(a, "y")
                                 : Api.World.BlockAccessor.GetRainMapHeightAt((int)x, (int)z) + 1;
                        pos = new Vec3d(x, y, z);
                    }
                    pos = SafeSpot(pos) ?? throw new ToolException(
                        "No safe spot to stand near there (solid ground, room for feet and head, not in water); try elsewhere");
                    var npc = Npcs.Spawn(name, pos, s);
                    return new { spawned = npc.Name, entityId = npc.EntityId, pos = Pos(pos) };
                }));

            Add("despawn_npc", "Remove an NPC you control (or an unclaimed one).",
                Schema(nameArg), (s, a) => mod.OnMain<object>(() =>
                {
                    var n = Npcs.Find(Str(a, "name"));
                    if (n.OwnerSession != null && n.OwnerSession != s) throw new ToolException("Controlled by another agent");
                    Npcs.Despawn(n);
                    return new { despawned = n.Name };
                }));

            Add("connect_npc", "Take control of an existing NPC. Fails if another agent holds it unless force=true.",
                Schema(nameArg, P("force", "boolean", "Take over from another agent")), (s, a) => mod.OnMain<object>(() =>
                {
                    var n = Npcs.Find(Str(a, "name"));
                    if (n.OwnerSession != null && n.OwnerSession != s && (bool?)a["force"] != true)
                        throw new ToolException("Controlled by another agent; pass force=true to take over");
                    n.OwnerSession = s;
                    return new { connected = n.Name };
                }));

            Add("disconnect_npc", "Release control of an NPC. It stops and stays in the world.",
                Schema(nameArg), Control((n, a) => { Npcs.Stop(n); n.OwnerSession = null; return new { disconnected = n.Name }; }));

            Add("move_to", "Walk toward a position, a player, or any entity (target_id). Returns immediately; poll get_npc_state for status " +
                           "(pathing/moving/following/arrived/stuck/no path). Uses the game's A* pathfinder.",
                Schema(nameArg, xyz[0], xyz[1], xyz[2],
                       P("player", "string", "Walk to (or with follow=true keep following) this player instead"),
                       P("target_id", "integer", "Or walk to where this entity (bot, creature) is now; no following"),
                       P("follow", "boolean", "Keep following the player"),
                       P("speed", "number", $"Walk speed, default {mod.Config.DefaultWalkSpeed}, max {mod.Config.MaxWalkSpeed}"),
                       P("arrive_distance", "number", "Stop within this many blocks (default 1)")),
                Control((n, a) =>
                {
                    var e = Loaded(n);
                    float speed = (float?)a["speed"] ?? mod.Config.DefaultWalkSpeed;
                    double arrive = (double?)a["arrive_distance"] ?? 1.0;
                    if (a["target_id"] != null)
                    {
                        var other = Api.World.GetEntityById((long)a["target_id"]) ?? throw new ToolException("No entity with that id is loaded");
                        if (other.Pos.DistanceTo(e.Pos) > mod.Config.MaxMoveDistance)
                            throw new ToolException($"Target is more than {mod.Config.MaxMoveDistance} blocks away");
                        Npcs.MoveTo(n, other.Pos.XYZ, speed, arrive);
                    }
                    else if (a["player"] != null)
                    {
                        var pl = PlayerByName(Str(a, "player"));
                        Npcs.MoveTo(n, pl.Entity.Pos.XYZ, speed, Math.Max(arrive, 2),
                                    (bool?)a["follow"] == true ? pl.PlayerUID : null);
                    }
                    else
                    {
                        var t = new Vec3d(Num(a, "x"), (double?)a["y"] ?? e.Pos.Y, Num(a, "z"));
                        if (t.DistanceTo(e.Pos.XYZ) > mod.Config.MaxMoveDistance)
                            throw new ToolException($"Target is more than {mod.Config.MaxMoveDistance} blocks away");
                        Npcs.MoveTo(n, t, speed, arrive);
                    }
                    return new { status = n.Status, target = Pos(n.MoveTarget) };
                }));

            Add("stop", "Stop moving.", Schema(nameArg), Control((n, a) => { Npcs.Stop(n); return new { status = n.Status }; }));

            Add("teleport", "Instantly move the NPC to a position.",
                Schema(nameArg, xyz[0], xyz[1], xyz[2]), Control((n, a) =>
                {
                    Npcs.Stop(n);
                    Loaded(n).TeleportToDouble(Num(a, "x"), Num(a, "y"), Num(a, "z"));
                    return new { teleported = true };
                }));

            Add("look_at", "Turn body and head to face a position or a player (also aims up/down, which look and break_block use).",
                Schema(nameArg, P("player", "string", "Player name"), xyz[0], xyz[1], xyz[2]), Control((n, a) =>
                {
                    var target = a["player"] != null ? Perception.EyePos(PlayerEntity(Str(a, "player")))
                                                     : new Vec3d(Num(a, "x"), Num(a, "y"), Num(a, "z"));
                    NpcManager.FaceTowards(Loaded(n), target);
                    return new { facing = Pos(target) };
                }));

            Add("say", "Speak in chat as the NPC. range>0 limits delivery to players within that many blocks.",
                Schema(nameArg, P("text", "string", "Message (max 256 chars)", true), P("range", "number", "Blocks; 0 = everyone")),
                Control((n, a) =>
                {
                    string text = Str(a, "text").Trim();
                    if (text.Length == 0 || text.Length > 256) throw new ToolException("Text must be 1-256 characters");
                    Npcs.Say(n, text, (double?)a["range"] ?? 0);
                    return new { said = text };
                }));

            Add("play_animation", "Start (or stop) an animation defined by the NPC's shape, e.g. 'wave', 'sit', 'walk'.",
                Schema(nameArg, P("animation", "string", "Animation code", true), P("stop", "boolean", "Stop it instead")),
                Control((n, a) =>
                {
                    var e = Loaded(n);
                    string code = Str(a, "animation");
                    if ((bool?)a["stop"] == true) e.AnimManager.StopAnimation(code);
                    else e.AnimManager.StartAnimation(code);
                    return new { animation = code, playing = (bool?)a["stop"] != true };
                }));

            Add("get_npc_state", "Position, health, hunger, what it holds, movement status, the block ahead, recent damage, " +
                                 "and nearby entities with bearing (ahead/left/behind…) and threat info (activity, targetingMe).",
                Schema(nameArg, P("radius", "number", "Scan radius for nearby things (default 16, max 48)")),
                (s, a) => mod.OnMain<object>(() =>
                {
                    var n = Npcs.Find(Str(a, "name"));
                    if (n.Dead) return new { name = n.Name, alive = false, status = "dead", hint = "spawn_npc with the same name respawns it" };
                    var e = Loaded(n);
                    double r = Math.Clamp((double?)a["radius"] ?? 16, 1, 48);
                    var health = e.WatchedAttributes.GetTreeAttribute("health");
                    var hunger = e.GetBehavior<Vintagestory.GameContent.EntityBehaviorHunger>();
                    var below = Api.World.BlockAccessor.GetBlock(e.Pos.AsBlockPos.DownCopy());
                    var lastHit = mod.Events.LastOfType(n.Name, "damaged");
                    return new
                    {
                        name = n.Name, pos = Pos(e.Pos.XYZ), hudPos = Hud(e.Pos.XYZ),
                        yawDeg = Math.Round(e.Pos.Yaw * GameMath.RAD2DEG), facing = Perception.FacingOf(e).Code,
                        health = health == null ? null : $"{health.GetFloat("currenthealth"):0.#}/{health.GetFloat("maxhealth"):0.#}",
                        saturation = hunger == null ? null : $"{hunger.Saturation:0}/{hunger.MaxSaturation:0}",
                        alive = e.Alive, onGround = e.OnGround, inWater = e.Swimming, climbing = e.Controls.IsClimbing,
                        ridingIn = e.MountedOn?.Entity == null ? null : Perception.NameOf(e.MountedOn.Entity),
                        status = n.Status, busy = n.Busy, target = n.MoveTarget == null ? null : Pos(n.MoveTarget),
                        holding = new { right = ItemInfo.Short(e.RightHandItemSlot?.Itemstack), left = ItemInfo.Short(e.LeftHandItemSlot?.Itemstack) },
                        standingOn = below?.Code?.ToShortString(),
                        ahead = Perception.Ahead(Api.World, e),
                        lastDamage = lastHit == null ? null : new { secondsAgo = Math.Round((DateTime.UtcNow - lastHit.TimeUtc).TotalSeconds), lastHit.Data },
                        controlledByYou = n.OwnerSession == s,
                        nearby = Perception.Nearby(Api.World, e, r)
                    };
                }));

            Add("read_chat", "Read chat messages after a cursor (seq). Start with after=0, then pass back the returned cursor.",
                Schema(P("after", "integer", "Return messages with seq greater than this"),
                       P("limit", "integer", "Max messages (default 50, max 200)"),
                       P("near_npc", "string", "Only messages sent within 'radius' blocks of this NPC"),
                       P("radius", "number", "Radius for near_npc (default 32)"),
                       P("include_npc_messages", "boolean", "Include lines spoken by NPCs (default true)")),
                async (s, a) =>
                {
                    Func2 filter = null;
                    bool includeNpc = (bool?)a["include_npc_messages"] ?? true;
                    Vec3d center = null; double radius = (double?)a["radius"] ?? 32;
                    if (a["near_npc"] != null)
                        center = await mod.OnMain(() => Loaded(Npcs.Find(Str(a, "near_npc"))).Pos.XYZ);
                    filter = e => (includeNpc || !e.FromNpc) &&
                                  (center == null || center.DistanceTo(new Vec3d(e.X, e.Y, e.Z)) <= radius);

                    var (items, cursor, truncated) = mod.Chat.Read((long?)a["after"] ?? 0, (int?)a["limit"] ?? 50, filter);
                    return new
                    {
                        cursor, truncated,
                        messages = items.Select(m => new
                        {
                            seq = m.Seq, time = m.TimeUtc.ToString("o"), from = m.Sender, fromNpc = m.FromNpc, text = m.Text
                        })
                    };
                });
            RegisterBodyTools(nameArg, xyz);
            RegisterWatchTools();
            RegisterPlanTools(nameArg);   // last: plans check steps against the tools above
        }

        // ---------- dispatch ----------

        /// Tools that may run as an MCP task (execution.taskSupport = optional).
        public bool SupportsTask(string name) => name != null && longHandlers.ContainsKey(name);

        public async Task<JObject> Call(string session, string name, JObject args, ToolRun run = null)
        {
            if (name == null || !handlers.TryGetValue(name, out var h))
                return ToolResult("Unknown tool: " + name, true);
            try
            {
                object result = run != null && longHandlers.TryGetValue(name, out var lh)
                    ? await lh(session, args, run)
                    : await h(session, args);
                return ToolResult(JsonConvert.SerializeObject(result, Formatting.None), false);
            }
            catch (ToolException e) { return ToolResult(e.Message, true); }
            catch (Exception e)
            {
                mod.Api.Logger.Warning($"[AgentPC] tool {name} failed: {e}");
                return ToolResult("Tool failed: " + e.Message, true);
            }
        }

        static JObject ToolResult(string text, bool isError) => new()
        {
            ["content"] = new JArray(new JObject { ["type"] = "text", ["text"] = text }),
            ["isError"] = isError
        };

        void Add(string name, string description, JObject schema, Handler h)
        {
            handlers[name] = h;
            Definitions.Add(new JObject { ["name"] = name, ["description"] = description, ["inputSchema"] = schema });
        }

        /// A tool that waits: callable inline (bounded wait) or as an MCP task (long wait, cancellable).
        void AddLong(string name, string description, JObject schema, LongHandler h)
        {
            longHandlers[name] = h;
            handlers[name] = (s, a) => h(s, a, ToolRun.Inline);
            Definitions.Add(new JObject
            {
                ["name"] = name, ["description"] = description, ["inputSchema"] = schema,
                ["execution"] = new JObject { ["taskSupport"] = "optional" }
            });
        }

        /// Wraps a handler that requires the caller to be connected to the named NPC.
        Handler Control(System.Func<ControlledNpc, JObject, object> body) => (s, a) => mod.OnMain(() => body(Authorize(s, a), a));

        // ---------- helpers ----------

        EntityAgent Loaded(ControlledNpc n) =>
            Npcs.EntityOf(n) ?? throw new ToolException($"'{n.Name}' is in an unloaded chunk (or gone)");

        IServerPlayer PlayerByName(string name) =>
            Api.World.AllOnlinePlayers.OfType<IServerPlayer>()
               .FirstOrDefault(p => string.Equals(p.PlayerName, name, StringComparison.OrdinalIgnoreCase) && p.Entity != null)
            ?? throw new ToolException($"Player '{name}' is not online");

        EntityPlayer PlayerEntity(string name) => PlayerByName(name).Entity;

        static object Pos(Vec3d v) => v == null ? null : new { x = Math.Round(v.X, 2), y = Math.Round(v.Y, 2), z = Math.Round(v.Z, 2) };

        object Hud(Vec3d v)
        {
            var spawn = Api.World.DefaultSpawnPosition;
            return new { x = Math.Round(v.X - spawn.X), y = Math.Round(v.Y), z = Math.Round(v.Z - spawn.Z) };
        }

        static string Str(JObject a, string key) =>
            (string)a[key] ?? throw new ToolException($"Missing argument '{key}'");

        static double Num(JObject a, string key)
        {
            double? v = (double?)a[key];
            if (v == null || double.IsNaN(v.Value) || double.IsInfinity(v.Value))
                throw new ToolException($"Missing or invalid number '{key}'");
            return v.Value;
        }

        static (string name, JObject schema, bool required) P(string name, string type, string desc, bool required = false) =>
            (name, new JObject { ["type"] = type, ["description"] = desc }, required);

        static JObject Schema(params (string name, JObject schema, bool required)[] props) => new()
        {
            ["type"] = "object",
            ["properties"] = new JObject(props.Select(p => new JProperty(p.name, p.schema))),
            ["required"] = new JArray(props.Where(p => p.required).Select(p => p.name))
        };

        /// Nearest spot to `want` where a bot can stand: feet and head free of colliding blocks and
        /// liquid, something solid underfoot. Spawning blind put bots inside walls (suffocation)
        /// or over open sea.
        Vec3d SafeSpot(Vec3d want)
        {
            var ba = Api.World.BlockAccessor;
            int dim = 0;
            bool Free(BlockPos p)
            {
                var b = ba.GetBlock(p);
                if (b.IsLiquid() || ba.GetBlock(p, BlockLayersAccess.Fluid).IsLiquid()) return false;
                var boxes = b.GetCollisionBoxes(ba, p);
                return boxes == null || boxes.Length == 0;
            }
            bool Solid(BlockPos p)
            {
                var boxes = ba.GetBlock(p).GetCollisionBoxes(ba, p);
                return boxes != null && boxes.Length > 0;
            }
            int bx = (int)Math.Floor(want.X), by = (int)Math.Floor(want.Y), bz = (int)Math.Floor(want.Z);
            Vec3d best = null; double bestD = double.MaxValue;
            for (int dx = -4; dx <= 4; dx++)
            for (int dz = -4; dz <= 4; dz++)
            for (int dy = 3; dy >= -4; dy--)
            {
                var feet = new BlockPos(bx + dx, by + dy, bz + dz, dim);
                if (!Free(feet) || !Free(feet.UpCopy()) || !Solid(feet.DownCopy())) continue;
                var c = new Vec3d(feet.X + 0.5, feet.Y, feet.Z + 0.5);
                double d = c.SquareDistanceTo(want);
                if (d < bestD) { bestD = d; best = c; }
            }
            return best;
        }
    }
}
