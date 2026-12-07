using System;
using System.Collections.Generic;
using System.Linq;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace AgentPC
{
    /// What a bot can see. Directions are always relative to where the bot faces, because an
    /// agent reasons far better with "ahead-left, 6 blocks" than with raw coordinates.
    public static class Perception
    {
        static readonly string[] Bearings = { "ahead", "ahead-left", "left", "behind-left", "behind", "behind-right", "right", "ahead-right" };

        public static object P(Vec3d v) => v == null ? null : new { x = Math.Round(v.X, 2), y = Math.Round(v.Y, 2), z = Math.Round(v.Z, 2) };
        public static object P(BlockPos b) => b == null ? null : new { x = b.X, y = b.Y, z = b.Z };

        public static Vec3d EyePos(Entity e) => e.Pos.XYZ.Add(e.LocalEyePos);

        /// Unit vector the bot is looking along. Same convention as NpcManager.FaceTowards:
        /// yaw = atan2(dx, dz); positive pitch looks down.
        public const string LookPitchKey = "agentpcLookPitch";

        /// Positive pitch looks down. Bots keep Pos.Pitch at 0 (see NpcManager.FaceTowards).
        public static Vec3d ViewDir(Entity e)
        {
            double yaw = e.Pos.Yaw, pitch = e.Attributes.GetFloat(LookPitchKey, e.Pos.HeadPitch);
            return new Vec3d(Math.Sin(yaw) * Math.Cos(pitch), -Math.Sin(pitch), Math.Cos(yaw) * Math.Cos(pitch));
        }

        /// The horizontal block face the bot is looking toward (dominant axis of its view).
        public static BlockFacing FacingOf(Entity e)
        {
            double dx = Math.Sin(e.Pos.Yaw), dz = Math.Cos(e.Pos.Yaw);
            return Math.Abs(dx) > Math.Abs(dz) ? (dx > 0 ? BlockFacing.EAST : BlockFacing.WEST)
                                               : (dz > 0 ? BlockFacing.SOUTH : BlockFacing.NORTH);
        }

        /// Angle of `target` relative to the bot's facing, in degrees: 0 ahead, +90 left, ±180 behind.
        public static double RelativeAngle(Entity self, Vec3d target)
        {
            double dx = target.X - self.Pos.X, dz = target.Z - self.Pos.Z;
            double abs = Math.Atan2(dx, dz);
            double rel = (abs - self.Pos.Yaw) * GameMath.RAD2DEG;
            rel = ((rel + 540) % 360) - 180;
            return Math.Round(rel);
        }

        public static string Bearing(double relDeg)
        {
            int i = (int)Math.Round(((relDeg % 360) + 360) % 360 / 45.0) % 8;
            return Bearings[i];
        }

        public static string NameOf(Entity e) =>
            e is EntityPlayer p ? p.Player?.PlayerName ?? "player"
            : e.WatchedAttributes.GetString(NpcManager.NameAttr) ?? e.GetName();

        public static string KindOf(Entity e) =>
            e is EntityPlayer ? "player"
            : e.WatchedAttributes.HasAttribute(NpcManager.NameAttr) ? "agent"
            : e is EntityItem ? "item"
            : e is EntityAgent ? "creature" : "object";

        /// A compact description of `e` as seen from `self`, including whether it is a threat.
        public static object Describe(Entity e, Entity self)
        {
            var rel = RelativeAngle(self, e.Pos.XYZ);
            var health = e.WatchedAttributes.GetTreeAttribute("health");
            var threat = ThreatOf(e, self);
            return new
            {
                id = e.EntityId,
                kind = KindOf(e),
                name = NameOf(e),
                code = e.Code?.ToShortString(),
                item = e is EntityItem ei ? ItemInfo.Short(ei.Itemstack) : null,
                distance = Math.Round(e.Pos.DistanceTo(self.Pos), 1),
                bearing = Bearing(rel),
                relativeAngleDeg = rel,
                dy = Math.Round(e.Pos.Y - self.Pos.Y, 1),
                alive = e.Alive,
                health = health == null ? (float?)null : (float)Math.Round(health.GetFloat("currenthealth"), 1),
                threat?.activity,
                targetingMe = threat?.targetingMe,
                canAttack = threat?.canAttack,
                pos = P(e.Pos.XYZ)
            };
        }

        public record Threat(string activity, bool targetingMe, bool canAttack);

        static readonly string[] AttackTaskWords = { "Attack", "Shoot", "Throw", "Slam", "Dive", "Swoop", "Turret" };

        /// Reads the creature's AI: what its active targeted task is, and whether it is aimed
        /// at this bot. Players and items return null.
        public static Threat ThreatOf(Entity e, Entity self)
        {
            var ai = e.GetBehavior<EntityBehaviorTaskAI>()?.TaskManager;
            if (ai == null) return null;

            bool canAttack = ai.AllTasks.Any(t => AttackTaskWords.Any(w => t.GetType().Name.Contains(w)));
            string activity = null;
            bool targetingMe = false;
            foreach (var t in ai.ActiveTasksBySlot)
            {
                if (t is not AiTaskBaseTargetable tt || tt.TargetEntity == null) continue;
                string n = t.GetType().Name;
                string act = AttackTaskWords.Any(n.Contains) ? "attacking"
                           : n.Contains("Seek") ? "chasing"
                           : n.Contains("Flee") ? "fleeing"
                           : n.Contains("LookAt") ? "watching"
                           : n.Contains("StayClose") || n.Contains("FollowLead") ? "following"
                           : "targeting";
                bool me = tt.TargetEntity.EntityId == self.EntityId;
                // Prefer reporting a task aimed at us, and attacking over milder activities.
                if (me && !targetingMe || activity == null || act == "attacking")
                {
                    activity = act + (me ? "" : " " + NameOf(tt.TargetEntity));
                    targetingMe |= me;
                }
            }
            return new Threat(activity ?? "idle", targetingMe, canAttack);
        }

        public static List<object> Nearby(IWorldAccessor world, Entity self, double radius, int max = 24) =>
            world.GetEntitiesAround(self.Pos.XYZ, (float)radius, (float)radius, o => o.EntityId != self.EntityId)
                 .OrderByDescending(o => ThreatOf(o, self)?.targetingMe == true)
                 .ThenBy(o => o.Pos.DistanceTo(self.Pos))
                 .Take(max).Select(o => Describe(o, self)).ToList();

        // ---------- blocks ----------

        public static object BlockInfo(IWorldAccessor world, BlockPos pos, Entity self = null)
        {
            var ba = world.BlockAccessor;
            var block = ba.GetBlock(pos);
            var be = ba.GetBlockEntity(pos);
            var door = Doors.Find(world, pos);
            object container = null;
            if (be is IBlockEntityContainer c && c.Inventory != null)
                container = new { slots = c.Inventory.Count, used = c.Inventory.Count(s => !s.Empty) };
            Vec3d center = pos.ToVec3d().Add(0.5, 0.5, 0.5);
            return new
            {
                pos = P(pos),
                code = block.Code?.ToShortString(),
                name = block.GetPlacedBlockName(world, pos),
                material = block.BlockMaterial.ToString(),
                solid = block.SideSolid.Any,
                liquid = block.IsLiquid(),
                replaceable = block.Replaceable >= 6000,
                resistance = block.GetResistance(ba, pos),
                requiredTier = block.GetRequiredMiningTier(world, pos),
                container,
                door = door == null ? null : new { opened = door.Opened },
                status = StatusText(world, block, pos, self),
                actions = Actions(world, block, pos, self),
                distance = self == null ? (double?)null : Math.Round(EyePos(self).DistanceTo(center), 1),
                bearing = self == null ? null : Bearing(RelativeAngle(self, center))
            };
        }

        static IPlayer Viewer(Entity self) => self is EntityAgent a ? BotPlayer.For(a, NameOf(a)) : null;

        /// The text a player sees when looking at the block (fuel, temperature, progress, contents...),
        /// from the block's and its block entity's own GetBlockInfo. Works for mod blocks too.
        public static string[] StatusText(IWorldAccessor world, Block block, BlockPos pos, Entity self)
        {
            try
            {
                string text = block.GetPlacedBlockInfo(world, pos, Viewer(self));
                if (string.IsNullOrWhiteSpace(text)) return null;
                text = System.Text.RegularExpressions.Regex.Replace(text, "<[^>]+>", "");
                var lines = text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).Take(30).ToArray();
                return lines.Length == 0 ? null : lines;
            }
            catch { return null; } // some blocks only build this text for a real player
        }

        /// What right-clicking does and with which items, when the block lists it on the server
        /// (many blocks only build this list client-side, so it is often missing).
        public static object[] Actions(IWorldAccessor world, Block block, BlockPos pos, Entity self)
        {
            try
            {
                var sel = new BlockSelection { Position = pos.Copy(), Face = BlockFacing.UP, HitPosition = new Vec3d(0.5, 1, 0.5) };
                var help = block.GetPlacedBlockInteractionHelp(world, sel, Viewer(self));
                if (help == null || help.Length == 0) return null;
                return help.Where(h => h != null).Select(h => (object)new
                {
                    action = Vintagestory.API.Config.Lang.Get(h.ActionLangCode),
                    button = h.MouseButton.ToString(),
                    sneak = h.HotKeyCode == "shift" || h.HotKeyCode == "sneak" ? true : (bool?)null,
                    items = h.Itemstacks?.Take(8).Select(i => i.Collectible?.Code?.ToShortString()).Distinct().ToArray()
                }).Take(12).ToArray();
            }
            catch { return null; }
        }

        /// Casts a ray from the bot's eyes along its view (or toward `target`), like a player's crosshair.
        public static (BlockSelection block, EntitySelection entity) RayCast(IWorldAccessor world, Entity self, Vec3d to)
        {
            BlockSelection bs = null;
            EntitySelection es = null;
            world.RayTraceForSelection(EyePos(self), to, ref bs, ref es, null,
                                       e => e.EntityId != self.EntityId && e.IsInteractable);
            return (bs, es);
        }

        public static object Look(IWorldAccessor world, Entity self, double range)
        {
            var eye = EyePos(self);
            var (bs, es) = RayCast(world, self, eye.AddCopy(ViewDir(self).Mul(range)));
            double bd = bs == null ? double.MaxValue : eye.DistanceTo(bs.Position.ToVec3d().Add(bs.HitPosition));
            double ed = es == null ? double.MaxValue : eye.DistanceTo(es.Entity.Pos.XYZ);
            return new
            {
                yawDeg = Math.Round(self.Pos.Yaw * GameMath.RAD2DEG),
                pitchDeg = Math.Round(self.Attributes.GetFloat(LookPitchKey, self.Pos.HeadPitch) * GameMath.RAD2DEG),
                range,
                entity = es != null && ed <= bd ? Describe(es.Entity, self) : null,
                block = bs == null ? null : BlockInfo(world, bs.Position, self),
                face = bs?.Face?.Code,
                nothing = bs == null && es == null
            };
        }

        /// Summary of the blocks around the bot. Common terrain is only counted; anything an
        /// agent might want to act on (containers, doors, ores, liquids, block entities) is listed.
        public static object Scan(IWorldAccessor world, Entity self, int radius, string filter)
        {
            var ba = world.BlockAccessor;
            var origin = self.Pos.AsBlockPos;
            var counts = new Dictionary<string, int>();
            var notable = new List<(double dist, object info)>();
            var pos = new BlockPos(origin.dimension);

            for (int dx = -radius; dx <= radius; dx++)
            for (int dy = -radius; dy <= radius; dy++)
            for (int dz = -radius; dz <= radius; dz++)
            {
                pos.Set(origin.X + dx, origin.Y + dy, origin.Z + dz);
                var block = ba.GetBlock(pos);
                if (block.Id == 0) continue;
                string code = block.Code?.ToShortString() ?? "?";
                bool match = filter == null || code.Contains(filter, StringComparison.OrdinalIgnoreCase);
                if (!match) continue;

                counts[code] = counts.GetValueOrDefault(code) + 1;
                bool interesting = filter != null || ba.GetBlockEntity(pos) != null
                                   || block.BlockMaterial == EnumBlockMaterial.Ore
                                   || (block.IsLiquid() && dy >= -1);
                if (interesting)
                {
                    double d = Math.Sqrt(dx * dx + dy * dy + dz * dz);
                    notable.Add((d, new
                    {
                        code, pos = P(pos.Copy()), distance = Math.Round(d, 1),
                        bearing = Bearing(RelativeAngle(self, pos.ToVec3d().Add(0.5, 0.5, 0.5)))
                    }));
                }
            }

            return new
            {
                center = P(origin), radius, filter,
                ahead = Ahead(world, self),
                notable = notable.OrderBy(n => n.dist).Take(40).Select(n => n.info).ToList(),
                counts = counts.OrderByDescending(kv => kv.Value).Take(30).ToDictionary(kv => kv.Key, kv => kv.Value)
            };
        }

        /// The block column directly in front of the bot: is the way blocked, is there ground, how far down.
        public static object Ahead(IWorldAccessor world, Entity self)
        {
            var ba = world.BlockAccessor;
            var face = FacingOf(self);
            var feet = self.Pos.AsBlockPos;
            var front = feet.AddCopy(face);
            string C(BlockPos p) { var b = ba.GetBlock(p); return b.Id == 0 ? "air" : b.Code?.ToShortString(); }
            int drop = 0;
            var probe = front.DownCopy();
            while (drop < 6 && ba.GetBlock(probe).CollisionBoxes == null) { drop++; probe.Down(); }
            return new
            {
                facing = face.Code,
                feetLevel = C(front),
                headLevel = C(front.UpCopy()),
                ground = C(front.DownCopy()),
                dropBlocks = drop >= 6 ? "6+" : drop.ToString()
            };
        }
    }

    public static class ItemInfo
    {
        public static string Short(ItemStack s) =>
            s == null ? null : $"{s.StackSize}x {s.Collectible.Code.ToShortString()}";

        public static object Full(IWorldAccessor world, ItemSlot slot, string id, Entity forEntity)
        {
            var s = slot.Itemstack;
            if (s == null) return null;
            var c = s.Collectible;
            int max = c.GetMaxDurability(s);
            var food = c.GetNutritionProperties(world, s, forEntity);
            return new
            {
                slot = id,
                code = c.Code.ToShortString(),
                name = s.GetName(),
                quantity = s.StackSize,
                durability = max > 0 ? $"{c.GetRemainingDurability(s)}/{max}" : null,
                tool = c.GetTool(slot)?.ToString(),
                tier = c.ToolTier > 0 ? c.ToolTier : (int?)null,
                attackPower = c.GetAttackPower(s) > 0.5f ? Math.Round(c.GetAttackPower(s), 1) : (double?)null,
                food = food == null ? null : new { satiety = food.Satiety, health = food.Health, category = food.FoodCategory.ToString() },
                heals = c.Attributes?["health"].Exists == true ? c.Attributes["health"].AsFloat() : (float?)null,
                placeable = s.Block != null
            };
        }
    }
}
