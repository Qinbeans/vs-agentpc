using System;
using System.Collections.Generic;
using System.Linq;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Config;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.GameContent;

namespace AgentPC
{
    public class ControlledNpc
    {
        public string Name;
        public long EntityId;
        public string OwnerSession;      // MCP session currently "connected" to this NPC
        public Vec3d MoveTarget;
        public string FollowPlayerUid;
        public float Speed;
        public double ArriveDistance = 1.0;
        public string Status = "idle";
        public bool Dead;
        /// Bumped by stop/new actions so a long action (mining, eating) knows it was cancelled.
        public int ActionGeneration;
        public string Busy;
        /// Set while walking to or climbing a ladder (see Ladders.cs).
        public LadderPlan Ladder;
        public ClimbState Climb;
        public int LaddersUsed;
        /// Bumped on every new move/stop so callbacks from an older path request are ignored.
        public int MoveGeneration;
        /// Where the current path request was aimed (follow mode re-paths when the player moves away from it).
        public Vec3d PathedTo;
    }

    /// Owns the NPC registry and drives movement. Everything here runs on the main thread.
    public class NpcManager
    {
        public const string NameAttr = "agentpcName";
        const double FollowRepathDistance = 2.0;

        readonly AgentPCModSystem mod;
        readonly BotActions actions;
        ICoreServerAPI Api => mod.Api;
        readonly Dictionary<string, ControlledNpc> byName = new(StringComparer.OrdinalIgnoreCase);

        public NpcManager(AgentPCModSystem mod) { this.mod = mod; actions = new BotActions(mod); }

        public IEnumerable<ControlledNpc> All => byName.Values;

        /// NPCs are saved with the world; re-attach to the ones already loaded.
        public void Rediscover()
        {
            foreach (var e in Api.World.LoadedEntities.Values) OnEntityLoaded(e);
        }

        /// Also fires when a chunk holding a saved NPC loads later in the session.
        public void OnEntityLoaded(Entity e)
        {
            string name = e.WatchedAttributes.GetString(NameAttr);
            if (name == null || !e.Alive) return;
            if (byName.TryGetValue(name, out var known)) { known.EntityId = e.EntityId; known.Dead = false; }
            else byName[name] = new ControlledNpc { Name = name, EntityId = e.EntityId };
            AttachBody(e);
        }

        /// Adds the server-only parts of an AgentPC bot: backpack, damage/death reporting and
        /// (optionally) hunger. Idempotent; called on spawn and whenever the bot's chunk loads.
        public void AttachBody(Entity e)
        {
            if (e.GetBehavior<AgentBehavior>() == null)
            {
                var body = new AgentBehavior(e, mod);
                // First in the list, so picked-up items land in the backpack before the hands.
                e.SidedProperties.Behaviors.Insert(0, body);
                e.CacheServerBehaviors();
                body.Setup();
            }
            if (mod.Config.BotHunger && e.GetBehavior<EntityBehaviorHunger>() == null)
            {
                var hunger = new EntityBehaviorHunger(e);
                hunger.Initialize(e.Properties, new JsonObject(new Newtonsoft.Json.Linq.JObject()));
                e.AddBehavior(hunger);
            }
        }

        public void OnNpcDied(Entity e)
        {
            var npc = byName.Values.FirstOrDefault(n => n.EntityId == e.EntityId);
            if (npc == null) return;
            Stop(npc, "dead");
            npc.Dead = true;
        }

        /// A player right-clicking a bot hands it the stack they are holding.
        public void OnPlayerInteractEntity(Entity entity, IPlayer byPlayer, ItemSlot slot, Vec3d hit, int mode, ref EnumHandling handling)
        {
            if (!mod.Config.AcceptGifts || mode != (int)EnumInteractMode.Interact || !entity.Alive) return;
            string name = entity.WatchedAttributes.GetString(NameAttr);
            if (name == null || slot == null || slot.Empty) return;

            var stack = slot.TakeOutWhole();
            int before = stack.StackSize;
            string code = stack.Collectible.Code.ToShortString();
            entity.TryGiveItemStack(stack);
            if (stack.StackSize > 0) slot.Itemstack = stack; // give back what didn't fit
            slot.MarkDirty();

            int given = before - stack.StackSize;
            if (given <= 0) return;
            BotActions.SyncGear(entity);
            mod.Events.Add(name, "received", new { from = byPlayer.PlayerName, item = code, quantity = given, keptByGiver = stack.StackSize });
            handling = EnumHandling.PreventSubsequent;
        }

        public EntityAnimalBot EntityOf(ControlledNpc npc) =>
            Api.World.GetEntityById(npc.EntityId) as EntityAnimalBot;

        public ControlledNpc Find(string name)
        {
            if (name == null || !byName.TryGetValue(name, out var npc))
                throw new ToolException($"No NPC named '{name}'. Use list_npcs.");
            return npc;
        }

        public ControlledNpc Spawn(string name, Vec3d pos, string session)
        {
            if (Logouts?.Has(name) == true)
                throw new ToolException($"'{name}' is logged out; use login_npc to bring it back with its things");
            if (byName.TryGetValue(name, out var old))
            {
                var oldEntity = EntityOf(old);
                if (old.Dead || (oldEntity != null && !oldEntity.Alive)) byName.Remove(name); // respawning a dead bot
                else throw new ToolException($"An NPC named '{name}' already exists");
            }
            if (byName.Count >= mod.Config.MaxNpcs) throw new ToolException($"NPC limit ({mod.Config.MaxNpcs}) reached");

            var type = Api.World.GetEntityType(new AssetLocation(mod.Config.NpcEntityCode))
                       ?? throw new ToolException($"Entity type {mod.Config.NpcEntityCode} not found");

            Entity e = Api.World.ClassRegistry.CreateEntity(type);
            if (e is not EntityAnimalBot bot)
                throw new ToolException($"{mod.Config.NpcEntityCode} is not an EntityAnimalBot; set NpcEntityCode to game:playerbot");

            e.Pos.SetPos(pos);
            e.WatchedAttributes.SetString(NameAttr, name);
            Api.World.SpawnEntity(e);

            // Behaviors only exist once the entity has been initialized by SpawnEntity.
            e.GetBehavior<EntityBehaviorNameTag>()?.SetName(name);
            bot.Name = name;
            if (!mod.Config.GiveStarterKit) ClearStarterKit(e);
            AttachBody(e);

            var npc = new ControlledNpc { Name = name, EntityId = e.EntityId, OwnerSession = session };
            byName[name] = npc;
            return npc;
        }

        static void ClearStarterKit(Entity e)
        {
            var inv = e.GetBehavior<EntityBehaviorSeraphInventory>()?.Inventory;
            if (inv == null) return;
            inv.DiscardAll();
            e.WatchedAttributes.MarkAllDirty();
        }

        public LogoutStore Logouts { get; set; }

        public void Logout(ControlledNpc npc)
        {
            var e = EntityOf(npc) ?? throw new ToolException($"'{npc.Name}' is not loaded");
            if (!e.Alive) throw new ToolException($"'{npc.Name}' is dead");
            Stop(npc, "logged out");
            Logouts.Store(npc.Name, e);
            e.Die(EnumDespawnReason.Removed);   // no item drop: everything went into the store
            byName.Remove(npc.Name);
        }

        public ControlledNpc Login(string name, Vec3d at, string session)
        {
            if (byName.ContainsKey(name)) throw new ToolException($"'{name}' is already in the world");
            if (byName.Count >= mod.Config.MaxNpcs) throw new ToolException($"NPC limit ({mod.Config.MaxNpcs}) reached");
            var e = Logouts.Restore(name, at);
            e.GetBehavior<EntityBehaviorNameTag>()?.SetName(name);
            if (e is EntityAnimalBot bot) bot.Name = name;
            AttachBody(e);
            var npc = new ControlledNpc { Name = name, EntityId = e.EntityId, OwnerSession = session };
            byName[name] = npc;
            return npc;
        }

        public void Despawn(ControlledNpc npc)
        {
            var e = EntityOf(npc);
            if (e != null)
            {
                // Never let items vanish with the NPC.
                if (e.Alive) e.GetBehavior<AgentBehavior>()?.DropEverything();
                e.Die(EnumDespawnReason.Removed);
            }
            byName.Remove(npc.Name);
        }

        public void ReleaseSession(string session)
        {
            foreach (var npc in byName.Values.Where(n => n.OwnerSession == session))
                npc.OwnerSession = null;
        }

        public void MoveTo(ControlledNpc npc, Vec3d target, float speed, double arrive, string followUid = null)
        {
            var e = EntityOf(npc) ?? throw new ToolException($"'{npc.Name}' is not loaded");
            if (e.MountedOn != null) throw new ToolException("The bot is sitting in a vehicle; call leave_seat first");
            npc.MoveTarget = target.Clone();
            npc.FollowPlayerUid = followUid;
            npc.Speed = Math.Clamp(speed, 0.005f, mod.Config.MaxWalkSpeed);
            npc.ArriveDistance = Math.Max(0.5, arrive);
            npc.Status = followUid != null ? "following" : "pathing";
            npc.LaddersUsed = 0;
            npc.Ladder = null;
            npc.Climb = null;
            Navigate(npc, e);
        }

        /// Starts an async A* search toward npc.MoveTarget. Callbacks run on the main thread
        /// from the traverser's OnGameTick.
        void Navigate(ControlledNpc npc, EntityAnimalBot e)
        {
            int gen = ++npc.MoveGeneration;
            npc.PathedTo = npc.MoveTarget.Clone();
            var trav = e.wppathTraverser;
            trav.Stop(); // NavigateTo_Async refuses to start while a previous search is pending

            bool following = npc.FollowPlayerUid != null;
            // Callbacks are positional: goal reached, stuck, no path.
            bool started = trav.NavigateTo_Async(npc.MoveTarget, npc.Speed, (float)npc.ArriveDistance,
                () =>
                {
                    if (gen != npc.MoveGeneration) return;
                    if (following) npc.Status = "following";
                    else Stop(npc, "arrived");
                },
                () => { if (gen == npc.MoveGeneration) OnNavFailed(npc, e, "stuck"); },
                () => { if (gen == npc.MoveGeneration) OnNavFailed(npc, e, "no path"); },
                mod.Config.PathSearchDepth);

            if (!started) OnNavFailed(npc, e, "no path");
            else if (!following) npc.Status = "moving";
        }

        /// The vanilla A* can't use ladders. When it gives up on a goal at another height,
        /// look for a climbable column that links the levels and take that instead.
        void OnNavFailed(ControlledNpc npc, EntityAnimalBot e, string reason)
        {
            if (npc.MoveTarget == null) return;
            if (TryLadder(npc, e)) return;
            if (npc.FollowPlayerUid != null) { npc.Status = $"following ({reason})"; return; }
            Stop(npc, reason);
        }

        const int MaxLaddersPerMove = 4;

        bool TryLadder(ControlledNpc npc, EntityAnimalBot e)
        {
            if (npc.LaddersUsed >= MaxLaddersPerMove) return false;
            var last = npc.Ladder;
            var plan = Ladders.Find(Api.World, e, npc.MoveTarget, last?.X ?? int.MinValue, last?.Z ?? int.MinValue);
            if (plan == null) return false;

            npc.Ladder = plan;
            npc.Status = $"walking to {plan}";
            if (e.Pos.XYZ.HorizontalSquareDistanceTo(plan.Approach) < 0.6 * 0.6 && Math.Abs(e.Pos.Y - plan.Approach.Y) < 1.2)
            {
                StartClimb(npc, e);
                return true;
            }
            int gen = ++npc.MoveGeneration;
            var trav = e.wppathTraverser;
            trav.Stop();
            bool started = trav.NavigateTo_Async(plan.Approach, npc.Speed, 0.5f,
                () => { if (gen == npc.MoveGeneration) StartClimb(npc, e); },
                () => { if (gen == npc.MoveGeneration) LadderFailed(npc, "stuck reaching the ladder"); },
                () => { if (gen == npc.MoveGeneration) LadderFailed(npc, "no path to the ladder"); },
                mod.Config.PathSearchDepth);
            if (!started) LadderFailed(npc, "no path to the ladder");
            return true;
        }

        void LadderFailed(ControlledNpc npc, string reason)
        {
            npc.Ladder = null;
            if (npc.FollowPlayerUid != null) npc.Status = $"following ({reason})";
            else Stop(npc, reason);
        }

        void StartClimb(ControlledNpc npc, EntityAnimalBot e)
        {
            var plan = npc.Ladder;
            npc.MoveGeneration++;
            e.wppathTraverser.Stop();
            int span = plan.TopY - plan.BottomY + 2;
            npc.Climb = new ClimbState { Plan = plan, DeadlineMs = Api.World.ElapsedMilliseconds + span * 2500 + 6000 };
            npc.Status = $"climbing {(plan.Up ? "up" : "down")}";
            // A hatch on top of the shaft blocks both directions; open it like a player would.
            var hatch = new BlockPos(plan.X, plan.TopY + 1, plan.Z, e.Pos.Dimension);
            if (actions.TryOpenForPassage(hatch))
                mod.Events.Add(npc.Name, "opened", new { what = "trapdoor", pos = new { x = hatch.X, y = hatch.Y, z = hatch.Z } });
        }

        /// Fast tick (50 ms) for bots on a ladder; everything else uses the traverser.
        public void OnClimbTick(float dt)
        {
            foreach (var npc in byName.Values)
            {
                if (npc.Climb == null) continue;
                var e = EntityOf(npc);
                if (e == null || !e.Alive) { npc.Climb = null; continue; }
                string result = Ladders.Tick(e, npc.Climb, mod.Config.ClimbSpeed, Api.World.ElapsedMilliseconds);
                if (result == null) continue;

                npc.Climb = null;
                npc.LaddersUsed++;
                e.Controls.WalkVector.Set(0, 0, 0);
                if (result != "done") { LadderFailed(npc, result); continue; }
                if (npc.MoveTarget == null) { npc.Ladder = null; npc.Status = "idle"; continue; }
                npc.Status = npc.FollowPlayerUid != null ? "following" : "pathing";
                Navigate(npc, e); // keeps npc.Ladder so the same column isn't picked again right away
            }
        }

        public void Stop(ControlledNpc npc, string status = "idle")
        {
            npc.MoveGeneration++;
            npc.ActionGeneration++;
            npc.Busy = null;
            npc.MoveTarget = null;
            npc.PathedTo = null;
            npc.FollowPlayerUid = null;
            npc.Ladder = null;
            npc.Climb = null;
            npc.Status = status;
            var e = EntityOf(npc);
            if (e == null) return;
            e.wppathTraverser.Stop();
            e.Controls.WalkVector.Set(0, 0, 0);
            e.Controls.Jump = false;
            e.Controls.LeftMouseDown = e.ServerControls.LeftMouseDown = false;
        }

        /// Turns body and head toward `target`. Yaw = atan2(dx, dz); pitch is positive looking down,
        /// measured from the eyes. Perception.ViewDir uses the same convention.
        public static void FaceTowards(Entity e, Vec3d target)
        {
            var eye = e.Pos.XYZ.Add(e.LocalEyePos);
            double dx = target.X - eye.X, dy = target.Y - eye.Y, dz = target.Z - eye.Z;
            float yaw = (float)Math.Atan2(dx, dz);
            float pitch = (float)Math.Atan2(-dy, Math.Sqrt(dx * dx + dz * dz));
            e.Pos.Yaw = yaw;
            e.Pos.HeadYaw = yaw;
            // For non-player entities the renderer tilts the whole model by Pos.Pitch, so a bot
            // told to look down would lean back and stare at the sky. Keep the body level, bend
            // only the head (players' heads are limited to about 40 degrees), and remember the
            // real aim for look/scan ray casts.
            e.Pos.Pitch = 0;
            e.Pos.HeadPitch = Math.Clamp(pitch, -0.7f, 0.7f);
            e.Attributes.SetFloat(Perception.LookPitchKey, pitch);
        }

        /// Pathfinding itself is ticked by the entity. This tick only tracks state the
        /// traverser doesn't know about: follow targets, unloads and deaths.
        public void OnTick(float dt)
        {
            foreach (var npc in byName.Values)
            {
                if (npc.MoveTarget == null) continue;

                var e = EntityOf(npc);
                if (e == null) { npc.Status = "unloaded"; continue; }
                if (!e.Alive) { Stop(npc, "dead"); continue; }
                if (npc.FollowPlayerUid == null) continue;
                if (e.MountedOn != null) continue; // riding: the vehicle moves the bot
                if (npc.Climb != null || (npc.Ladder != null && npc.Status.StartsWith("walking to"))) continue;

                var p = Api.World.PlayerByUid(npc.FollowPlayerUid)?.Entity;
                if (p == null) { Stop(npc, "follow target left"); continue; }
                npc.MoveTarget = p.Pos.XYZ;

                bool close = e.Pos.DistanceTo(p.Pos) <= npc.ArriveDistance;
                bool targetMoved = npc.PathedTo == null || npc.PathedTo.DistanceTo(npc.MoveTarget) > FollowRepathDistance;
                if (!close && (targetMoved || !e.wppathTraverser.Active)) Navigate(npc, e);
            }
        }

        /// Chat is VTML: '<' starts a tag, but entities like &#39; are NOT decoded (they show
        /// literally). So only neutralize angle brackets; leave quotes and ampersands alone.
        static string Vtml(string s) => s.Replace('<', '‹').Replace('>', '›');

        public void Say(ControlledNpc npc, string text, double range)
        {
            var e = EntityOf(npc) ?? throw new ToolException("NPC is not loaded");
            string line = $"<strong>{Vtml(npc.Name)}:</strong> {Vtml(text)}";

            if (range <= 0)
                Api.SendMessageToGroup(GlobalConstants.GeneralChatGroup, line, EnumChatType.OthersMessage);
            else
                foreach (IServerPlayer p in Api.World.AllOnlinePlayers)
                    if (p.Entity != null && p.Entity.Pos.DistanceTo(e.Pos) <= range)
                        p.SendMessage(GlobalConstants.GeneralChatGroup, line, EnumChatType.OthersMessage);

            mod.Chat.Add(npc.Name, "npc:" + npc.EntityId, GlobalConstants.GeneralChatGroup, text, true,
                         e.Pos.X, e.Pos.Y, e.Pos.Z);
        }
    }
}
