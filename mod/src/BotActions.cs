using System;
using System.Collections.Generic;
using System.Linq;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.API.Util;
using Vintagestory.GameContent;

namespace AgentPC
{
    /// Everything a bot can do to the world. All methods run on the main thread.
    /// Vanilla code paths that need an IPlayer are avoided or wrapped (see docs/DESIGN.md).
    public class BotActions
    {
        readonly AgentPCModSystem mod;
        AgentPCConfig Cfg => mod.Config;
        IWorldAccessor World => mod.Api.World;

        public BotActions(AgentPCModSystem mod) { this.mod = mod; }

        // ================= guards =================

        public static void Require(bool enabled, string what)
        {
            if (!enabled) throw new ToolException($"{what} is disabled in ModConfig/agentpc.json");
        }

        /// Distance from the bot's eyes to the nearest point of the block.
        public static double BlockDistance(Entity bot, BlockPos pos)
        {
            var eye = Perception.EyePos(bot);
            double cx = Math.Clamp(eye.X, pos.X, pos.X + 1), cy = Math.Clamp(eye.Y, pos.Y, pos.Y + 1), cz = Math.Clamp(eye.Z, pos.Z, pos.Z + 1);
            return eye.DistanceTo(new Vec3d(cx, cy, cz));
        }

        public void RequireReach(Entity bot, BlockPos pos)
        {
            double d = BlockDistance(bot, pos);
            if (d > Cfg.Reach)
                throw new ToolException($"Out of reach ({d:0.0} blocks, reach {Cfg.Reach}). move_to within {Math.Max(1, Cfg.Reach - 1.5):0} blocks first.");
        }

        /// Bots have no IPlayer, so vanilla claim checks are skipped for them; do it here.
        public void RequireClaimAccess(BlockPos pos, bool useOnly = false)
        {
            var claims = World.Claims.Get(pos);
            if (claims == null || claims.Length == 0) return;
            var trusted = Cfg.TrustedClaimOwners ?? Array.Empty<string>();
            foreach (var c in claims)
            {
                bool ok = trusted.Any(t => string.Equals(t, c.OwnedByPlayerUid, StringComparison.OrdinalIgnoreCase)
                                        || string.Equals(t, c.LastKnownOwnerName, StringComparison.OrdinalIgnoreCase))
                          || (useOnly && c.AllowUseEveryone);
                if (!ok) throw new ToolException($"That spot is in a land claim owned by {c.LastKnownOwnerName ?? "someone"}; bots may not touch it. " +
                                                 "The server owner can add them to TrustedClaimOwners.");
            }
        }

        /// Opens a closed door/trapdoor in the bot's way if the server allows it. Returns true if it opened one.
        public bool TryOpenForPassage(BlockPos pos)
        {
            if (!Cfg.AllowDoors) return false;
            var d = Doors.Find(World, pos);
            if (d == null || d.Opened) return false;
            try { RequireClaimAccess(d.Pos, useOnly: true); } catch (ToolException) { return false; }
            d.Set(true);
            return true;
        }

        // ================= inventory =================

        public static AgentBehavior Body(Entity bot) =>
            bot.GetBehavior<AgentBehavior>() ?? throw new ToolException("Bot is not initialized yet; try again in a moment");

        static IInventory Gear(Entity bot) => bot.GetBehavior<EntityBehaviorSeraphInventory>()?.Inventory;

        /// Every slot the agent can address: "right", "left", "bp0".., "wear:Head"..
        public static IEnumerable<(string id, ItemSlot slot)> Slots(EntityAgent bot)
        {
            yield return ("right", bot.RightHandItemSlot);
            yield return ("left", bot.LeftHandItemSlot);
            var bp = Body(bot).Backpack;
            for (int i = 0; i < bp.Count; i++) yield return ("bp" + i, bp[i]);
            var gear = Gear(bot);
            if (gear != null)
                for (int i = 0; i < Math.Min(15, gear.Count); i++)
                    yield return ("wear:" + (EnumCharacterDressType)i, gear[i]);
        }

        /// Finds a slot by id ("right", "bp3", "wear:Head") or by item code substring ("bread").
        public static (string id, ItemSlot slot) FindSlot(EntityAgent bot, string slotOrItem, bool mustHaveItem = true)
        {
            if (string.IsNullOrWhiteSpace(slotOrItem)) throw new ToolException("Give a slot id (right, left, bp0…) or an item code");
            var all = Slots(bot).ToList();
            var hit = all.FirstOrDefault(s => string.Equals(s.id, slotOrItem, StringComparison.OrdinalIgnoreCase));
            if (hit.slot == null)
                hit = all.FirstOrDefault(s => !s.slot.Empty &&
                    s.slot.Itemstack.Collectible.Code.ToShortString().Contains(slotOrItem, StringComparison.OrdinalIgnoreCase));
            if (hit.slot == null) throw new ToolException($"No slot or carried item matches '{slotOrItem}'. Use get_inventory.");
            if (mustHaveItem && hit.slot.Empty) throw new ToolException($"Slot {hit.id} is empty");
            return hit;
        }

        public object Inventory(EntityAgent bot) => new
        {
            hands = new[] { ("right", bot.RightHandItemSlot), ("left", bot.LeftHandItemSlot) }
                    .Select(s => ItemInfo.Full(World, s.Item2, s.Item1, bot) ?? new { slot = s.Item1, empty = true }).ToList(),
            worn = Slots(bot).Where(s => s.id.StartsWith("wear:") && !s.slot.Empty).Select(s => ItemInfo.Full(World, s.slot, s.id, bot)).ToList(),
            backpack = Slots(bot).Where(s => s.id.StartsWith("bp") && !s.slot.Empty).Select(s => ItemInfo.Full(World, s.slot, s.id, bot)).ToList(),
            backpackFree = Body(bot).Backpack.Count(s => s.Empty),
            backpackSize = Body(bot).Backpack.Count
        };

        /// Moves a stack between hands, clothing and backpack.
        public object Equip(EntityAgent bot, string from, string to)
        {
            var (fromId, src) = FindSlot(bot, from);
            to = (to ?? "right").ToLowerInvariant();
            int moved;
            switch (to)
            {
                case "right": case "left":
                    var hand = to == "right" ? bot.RightHandItemSlot : bot.LeftHandItemSlot;
                    if (!hand.Empty && hand != src)
                    {
                        // Swap: put what the hand held into the backpack first.
                        var held = hand.Itemstack;
                        if (Inventories.PutInto(World, Body(bot).Backpack, held) == 0 || held.StackSize > 0)
                            throw new ToolException($"No room in the backpack for what the {to} hand holds");
                        hand.Itemstack = null;
                    }
                    moved = MoveAll(src, hand);
                    break;
                case "wear":
                    var gear = Gear(bot) ?? throw new ToolException("This bot cannot wear clothing");
                    var best = gear.GetBestSuitedSlot(src, null, new List<ItemSlot> { bot.RightHandItemSlot, bot.LeftHandItemSlot });
                    if (best?.slot == null || best.weight <= 0) throw new ToolException("That item cannot be worn, or the slot is taken");
                    moved = MoveAll(src, best.slot);
                    break;
                case "backpack":
                    var stack = src.Itemstack;
                    moved = Inventories.PutInto(World, Body(bot).Backpack, stack);
                    if (stack.StackSize <= 0) src.Itemstack = null;
                    src.MarkDirty();
                    break;
                default:
                    throw new ToolException("'to' must be right, left, wear or backpack");
            }
            if (moved == 0) throw new ToolException("Nothing could be moved (target slot full or incompatible)");
            SyncGear(bot);
            return new { moved, from = fromId, to, inventory = Inventory(bot) };
        }

        int MoveAll(ItemSlot src, ItemSlot dst)
        {
            var op = new ItemStackMoveOperation(World, EnumMouseButton.Left, 0, EnumMergePriority.AutoMerge, src.StackSize);
            int n = src.TryPutInto(dst, ref op);
            src.MarkDirty(); dst.MarkDirty();
            return n;
        }

        /// Hand and clothing changes are only visible to clients once the gear inventory is re-stored.
        public static void SyncGear(Entity bot)
        {
            bot.GetBehavior<EntityBehaviorSeraphInventory>()?.storeInv();
            bot.WatchedAttributes.MarkAllDirty();
        }

        public object Drop(EntityAgent bot, string slotOrItem, int quantity)
        {
            var (id, slot) = FindSlot(bot, slotOrItem);
            var stack = slot.TakeOut(Math.Clamp(quantity <= 0 ? slot.StackSize : quantity, 1, slot.StackSize));
            slot.MarkDirty();
            var dir = Perception.ViewDir(bot);
            var at = Perception.EyePos(bot).Add(dir.X * 0.6, -0.5, dir.Z * 0.6);
            World.SpawnItemEntity(stack, at, new Vec3d(dir.X * 0.1, 0.1, dir.Z * 0.1));
            SyncGear(bot);
            return new { dropped = ItemInfo.Short(stack), from = id };
        }

        public object Give(EntityAgent bot, string slotOrItem, int quantity, IServerPlayer player)
        {
            if (player.Entity.Pos.DistanceTo(bot.Pos) > Cfg.Reach + 1)
                throw new ToolException($"{player.PlayerName} is too far away to hand things to; move closer");
            var (id, slot) = FindSlot(bot, slotOrItem);
            var stack = slot.TakeOut(Math.Clamp(quantity <= 0 ? slot.StackSize : quantity, 1, slot.StackSize));
            slot.MarkDirty();
            string desc = ItemInfo.Short(stack);
            NpcManager.FaceTowards(bot, player.Entity.Pos.XYZ);
            bool all = player.InventoryManager.TryGiveItemstack(stack, true);
            if (!all && stack.StackSize > 0) World.SpawnItemEntity(stack, player.Entity.Pos.XYZ);
            SyncGear(bot);
            return new { gave = desc, to = player.PlayerName, droppedAtTheirFeet = !all };
        }

        public object PickUp(EntityAgent bot, double radius)
        {
            radius = Math.Clamp(radius, 0.5, Cfg.Reach);
            var items = World.GetEntitiesAround(bot.Pos.XYZ, (float)radius, (float)radius, e => e is EntityItem && e.Alive);
            var got = new List<string>();
            bool full = false;
            foreach (var e in items)
            {
                var stack = e.OnCollected(bot);
                if (stack == null) continue;
                var before = stack.Clone();
                bool ok = bot.TryGiveItemStack(stack);
                if (stack.StackSize <= 0) e.Die(EnumDespawnReason.PickedUp);
                else full = true;
                if (ok) { before.StackSize -= stack.StackSize; got.Add(ItemInfo.Short(before)); }
            }
            if (got.Count > 0) World.PlaySoundAt(new AssetLocation("sounds/player/collect"), bot);
            SyncGear(bot);
            return new { pickedUp = got, inventoryFull = full };
        }

        // ================= blocks =================

        public record BreakPlan(BlockPos Pos, int BlockId, string Code, double Seconds);

        /// Validates a break and starts the swing animation. The tool layer waits plan.Seconds
        /// and then calls FinishBreak, the same timing a player would get with that tool.
        public BreakPlan BeginBreak(EntityAgent bot, BlockPos pos)
        {
            Require(Cfg.AllowBlockBreaking, "Breaking blocks");
            var ba = World.BlockAccessor;
            var block = ba.GetBlock(pos);
            if (block.Id == 0) throw new ToolException("There is no block there (air)");
            if (block.IsLiquid()) throw new ToolException("Liquids can't be broken");
            if ((Cfg.UnbreakableBlocks ?? Array.Empty<string>()).Any(p => WildcardUtil.Match(new AssetLocation(p), block.Code)))
                throw new ToolException($"{block.Code.ToShortString()} is on the server's unbreakable list");
            RequireReach(bot, pos);
            RequireClaimAccess(pos);
            RequireLineOfSight(bot, pos);

            var slot = bot.RightHandItemSlot;
            var stack = slot.Itemstack;
            var material = block.GetBlockMaterial(ba, pos);
            int required = block.GetRequiredMiningTier(World, pos);
            int tier = stack?.Collectible.GetToolTier(slot) ?? 0;
            var speeds = stack?.Collectible.GetMiningSpeeds(slot);
            bool toolFits = speeds != null && speeds.ContainsKey(material);

            // Mirrors CollectibleObject.OnBlockBreaking: below the required tier there is no progress at all.
            if (required > 0 && (tier < required || (stack != null && !toolFits)))
                throw new ToolException($"{block.GetPlacedBlockName(World, pos)} needs a tier {required} tool for {material} " +
                                        $"(holding: {(stack == null ? "nothing" : $"{stack.GetName()}, tier {tier}")}). equip a better tool.");

            double speed = toolFits ? speeds[material] * GlobalConstants.ToolMiningSpeedModifier : 1;
            if (material is EnumBlockMaterial.Stone or EnumBlockMaterial.Ore) speed *= bot.Stats.GetBlended("miningSpeedMul");
            float resistance = block.GetResistance(ba, pos);
            double seconds = Math.Max(0.1, resistance / Math.Max(0.01, speed));
            if (seconds > Cfg.MaxMiningSeconds)
                throw new ToolException($"That would take {seconds:0} s with {(stack == null ? "bare hands" : stack.GetName())} (limit {Cfg.MaxMiningSeconds} s). Use a better tool.");

            NpcManager.FaceTowards(bot, pos.ToVec3d().Add(0.5, 0.5, 0.5));
            SetSwing(bot, true);
            return new BreakPlan(pos.Copy(), block.Id, block.Code.ToShortString(), seconds);
        }

        public object FinishBreak(EntityAgent bot, BreakPlan plan)
        {
            SetSwing(bot, false);
            var block = World.BlockAccessor.GetBlock(plan.Pos);
            if (block.Id != plan.BlockId) throw new ToolException($"The block changed while mining (now {block.Code?.ToShortString() ?? "air"})");
            RequireReach(bot, plan.Pos);

            var sel = new BlockSelection { Position = plan.Pos.Copy(), Face = FaceToward(bot, plan.Pos), HitPosition = new Vec3d(0.5, 0.5, 0.5) };
            var slot = bot.RightHandItemSlot;
            if (!slot.Empty) slot.Itemstack.Collectible.OnBlockBrokenWith(World, bot, slot, sel);
            else block.OnBlockBroken(World, plan.Pos, null);
            slot.MarkDirty();
            SyncGear(bot);

            var after = World.BlockAccessor.GetBlock(plan.Pos);
            return new
            {
                broke = plan.Code,
                pos = Perception.P(plan.Pos),
                seconds = Math.Round(plan.Seconds, 1),
                nowAtPos = after.Id == 0 ? "air" : after.Code?.ToShortString(),
                tool = slot.Empty ? null : ItemInfo.Full(World, slot, "right", bot),
                hint = "Drops lie on the ground; walk over them or call pick_up_items."
            };
        }

        /// Plants a seed on farmland (vanilla or modded) the way a player's right-click does:
        /// runs the seed's own held-interact code with the bot as the user.
        public object Plant(EntityAgent bot, BlockPos farmland, string slotOrItem)
        {
            Require(Cfg.AllowBlockPlacing, "Planting");
            var (slotId, slot) = FindSlot(bot, string.IsNullOrWhiteSpace(slotOrItem) ? "seeds" : slotOrItem);
            var seed = slot.Itemstack.Collectible;
            if (seed is not ItemPlantableSeed && !(seed.Code?.Path.Contains("seed") ?? false))
                throw new ToolException($"{slot.Itemstack.GetName()} isn't a seed");
            var ba = World.BlockAccessor;
            // Agents often give the crop's position instead of the soil under it.
            if (ba.GetBlock(farmland).BlockMaterial != EnumBlockMaterial.Soil && ba.GetBlock(farmland.DownCopy()).BlockMaterial == EnumBlockMaterial.Soil)
                farmland = farmland.DownCopy();
            RequireReach(bot, farmland);
            RequireClaimAccess(farmland);
            // Vanilla farmland and modded soils that subclass it; other modded soils are tried as-is.
            var above = ba.GetBlock(farmland.UpCopy());
            if ((ba.GetBlockEntity(farmland) is BlockEntityFarmland field && !field.CanPlant()) || above.BlockMaterial != EnumBlockMaterial.Air)
                throw new ToolException($"Something is already growing there ({above.Code?.ToShortString()})");

            var before = ba.GetBlock(farmland.UpCopy()).Id;
            var sel = new BlockSelection { Position = farmland.Copy(), Face = BlockFacing.UP, HitPosition = new Vec3d(0.5, 1, 0.5) };
            var handling = EnumHandHandling.NotHandled;
            NpcManager.FaceTowards(bot, farmland.ToVec3d().Add(0.5, 1, 0.5));
            seed.OnHeldInteractStart(slot, bot, sel, null, true, ref handling);
            var now = ba.GetBlock(farmland.UpCopy());
            if (now.Id == before)
                throw new ToolException($"{slot.Itemstack?.GetName() ?? "That seed"} didn't take (wrong season/soil, or not plantable here)");
            slot.MarkDirty();
            return new { planted = now.Code?.ToShortString(), farmland = Perception.P(farmland), seedsLeft = slot.Empty ? 0 : slot.StackSize };
        }

        /// Sits the bot in a free seat of a boat, cart or other mountable entity within reach.
        /// Passenger seats are preferred so a bot never takes the helm from a player.
        public object Board(EntityAgent bot, Entity vehicle, bool allowHelm)
        {
            var seats = vehicle.GetInterface<IMountable>()?.Seats
                        ?? throw new ToolException($"{Perception.NameOf(vehicle)} has no seats");
            if (vehicle.Pos.DistanceTo(bot.Pos) > Cfg.Reach + 2)
                throw new ToolException($"Too far from {Perception.NameOf(vehicle)} ({vehicle.Pos.DistanceTo(bot.Pos):0.0} blocks); move_to it first");
            var free = seats.Where(st => st != null && st.Passenger == null && BotMayUse(st, bot))
                            .OrderBy(st => st.CanControl ? 1 : 0).ToList();
            var seat = free.FirstOrDefault(st => allowHelm || !st.CanControl)
                       ?? throw new ToolException(free.Count > 0 ? "Only the helm is free; pass helm=true to take it"
                                                                  : $"No free seat on {Perception.NameOf(vehicle)}");
            if (!Mount(bot, seat)) throw new ToolException("The game refused the seat");
            return new { boarded = Perception.NameOf(vehicle), seat = seat.SeatId, helm = seat.CanControl };
        }

        static readonly System.Reflection.MethodInfo DoMount =
            typeof(EntityAgent).GetMethod("doMount", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);

        /// Boat and rideable seats (EntityRideableSeat.CanMount) accept only EntityPlayer. A bot may still
        /// sit in them, except seats meant for tied animals and the helm of a boat someone owns.
        static bool BotMayUse(IMountableSeat seat, EntityAgent bot)
        {
            if (seat.CanMount(bot)) return true;
            if (seat is not EntityRideableSeat rs) return false;
            if (rs.Config?.Attributes?["ropeTieablesOnly"].AsBool() == true) return false;
            if (seat.CanControl && seat.Entity?.GetBehavior<EntityBehaviorOwnable>() != null) return false;
            return true;
        }

        /// EntityAgent.TryMount without its CanMount check (the rest is copied from 1.22.7).
        static bool Mount(EntityAgent bot, IMountableSeat seat)
        {
            if (seat.CanMount(bot)) return bot.TryMount(seat);
            if (DoMount == null) return false;
            if (bot.MountedOn != null && !bot.TryUnmount()) return false;
            seat.Controls.FromInt(bot.Controls.ToInt());
            DoMount.Invoke(bot, new object[] { seat });
            var tree = new Vintagestory.API.Datastructures.TreeAttribute();
            seat.MountableToTreeAttributes(tree);
            bot.WatchedAttributes["mountedOn"] = tree;
            var vehicle = bot.MountedOn?.MountSupplier?.OnEntity;
            var seatable = vehicle?.GetBehavior("seatable");
            if (seatable != null)
            {
                seatable.ToBytes(forClient: true);
                vehicle.WatchedAttributes.MarkPathDirty("seatdata");
            }
            bot.WatchedAttributes.MarkPathDirty("mountedOn");
            return bot.MountedOn == seat;
        }

        public object LeaveSeat(EntityAgent bot)
        {
            if (bot.MountedOn == null) throw new ToolException("Not sitting in anything");
            string what = bot.MountedOn.Entity == null ? "seat" : Perception.NameOf(bot.MountedOn.Entity);
            if (!bot.TryUnmount()) throw new ToolException("Can't get up here (the game refused)");
            return new { left = what, pos = Perception.P(bot.Pos.XYZ) };
        }

        public object Place(EntityAgent bot, BlockPos pos, string slotOrItem)
        {
            Require(Cfg.AllowBlockPlacing, "Placing blocks");
            var (slotId, slot) = FindSlot(bot, slotOrItem ?? "right");
            var block = slot.Itemstack.Block ?? throw new ToolException($"{slot.Itemstack.GetName()} is not a placeable block");
            RequireReach(bot, pos);
            RequireClaimAccess(pos);
            var ba = World.BlockAccessor;
            var existing = ba.GetBlock(pos);
            if (!existing.IsReplacableBy(block)) throw new ToolException($"The spot is occupied by {existing.Code?.ToShortString()}");

            var face = SupportFace(pos) ?? throw new ToolException("Nothing to place it against: a block needs a neighbor to attach to");
            var n = face.Normali;
            var sel = new BlockSelection
            {
                Position = pos.Copy(),
                Face = face,
                HitPosition = new Vec3d(0.5 - n.X * 0.5, 0.5 - n.Y * 0.5, 0.5 - n.Z * 0.5),
                DidOffset = true
            };
            NpcManager.FaceTowards(bot, pos.ToVec3d().Add(0.5, 0.5, 0.5));

            string failure = "";
            bool placed;
            string via = "vanilla";
            var placeStack = slot.Itemstack.Clone();
            placeStack.StackSize = 1;
            try
            {
                placed = block.TryPlaceBlock(World, null, placeStack, sel, ref failure);
            }
            catch (NullReferenceException)
            {
                // Orientable blocks read byPlayer.Entity to pick a rotation. Do that part ourselves.
                via = "oriented-fallback";
                var oriented = Oriented(block, Perception.FacingOf(bot).Opposite);
                failure = "";
                placed = oriented.CanPlaceBlock(World, null, sel, ref failure);
                if (placed) ba.SetBlock(oriented.BlockId, pos, placeStack);
            }
            if (!placed) throw new ToolException($"Could not place {block.Code.ToShortString()}: {(string.IsNullOrEmpty(failure) ? "refused" : failure)}");

            slot.TakeOut(1);
            slot.MarkDirty();
            SyncGear(bot);
            bot.AnimManager?.StartAnimation("placeblock");
            var now = ba.GetBlock(pos);
            return new { placed = now.Code?.ToShortString(), pos = Perception.P(pos), from = slotId, via, remaining = slot.StackSize };
        }

        /// Picks the face a player would click: the top of the block below if solid, else a side, else the bottom of the block above.
        BlockFacing SupportFace(BlockPos pos)
        {
            var ba = World.BlockAccessor;
            foreach (var f in new[] { BlockFacing.UP, BlockFacing.NORTH, BlockFacing.EAST, BlockFacing.SOUTH, BlockFacing.WEST, BlockFacing.DOWN })
            {
                var support = pos.AddCopy(f.Opposite);
                var b = ba.GetBlock(support);
                if (b.Id != 0 && !b.IsLiquid() && b.SideSolid.OnSide(f)) return f;
            }
            return null;
        }

        Block Oriented(Block block, BlockFacing toward)
        {
            foreach (var key in new[] { "horizontalorientation", "side" })
                if (block.Variant != null && block.Variant.ContainsKey(key))
                {
                    var b = World.GetBlock(block.CodeWithVariant(key, toward.Code));
                    if (b != null) return b;
                }
            return block;
        }

        static BlockFacing FaceToward(Entity bot, BlockPos pos)
        {
            var eye = Perception.EyePos(bot);
            double dx = eye.X - (pos.X + 0.5), dy = eye.Y - (pos.Y + 0.5), dz = eye.Z - (pos.Z + 0.5);
            double ax = Math.Abs(dx), ay = Math.Abs(dy), az = Math.Abs(dz);
            if (ay >= ax && ay >= az) return dy > 0 ? BlockFacing.UP : BlockFacing.DOWN;
            if (ax >= az) return dx > 0 ? BlockFacing.EAST : BlockFacing.WEST;
            return dz > 0 ? BlockFacing.SOUTH : BlockFacing.NORTH;
        }

        void RequireLineOfSight(Entity bot, BlockPos pos)
        {
            var (bs, _) = Perception.RayCast(World, bot, pos.ToVec3d().Add(0.5, 0.5, 0.5));
            if (bs == null || bs.Position.Equals(pos)) return;
            // Grass, flowers and other non-collidable plants don't hide what's behind them.
            var ba = World.BlockAccessor;
            var boxes = ba.GetBlock(bs.Position).GetCollisionBoxes(ba, bs.Position);
            if (boxes == null || boxes.Length == 0) return;
            throw new ToolException($"Can't see it: {World.BlockAccessor.GetBlock(bs.Position).Code?.ToShortString()} at " +
                                        $"{bs.Position.X},{bs.Position.Y},{bs.Position.Z} is in the way");
        }

        static void SetSwing(EntityAgent bot, bool down)
        {
            bot.Controls.LeftMouseDown = down;
            bot.ServerControls.LeftMouseDown = down;
        }

        // ================= doors & containers =================

        /// Right-clicks a block with whatever the bot holds in its right hand, through the block's
        /// own interaction code and a stand-in player (BotPlayer). hold > 0 keeps "holding the mouse"
        /// for that many seconds, for blocks that act over time.
        public object UseBlock(EntityAgent bot, string botName, BlockPos pos, double hold)
        {
            Require(Cfg.AllowUseBlock, "Using blocks");
            var ba = World.BlockAccessor;
            var block = ba.GetBlock(pos);
            if (block == null || block.Id == 0) throw new ToolException("There's no block there (air)");
            RequireReach(bot, pos);
            RequireClaimAccess(pos, useOnly: true);

            // Click the face that looks toward the bot.
            var center = pos.ToVec3d().Add(0.5, 0.5, 0.5);
            var d = Perception.EyePos(bot).Sub(center);
            BlockFacing face = Math.Abs(d.Y) >= Math.Abs(d.X) && Math.Abs(d.Y) >= Math.Abs(d.Z) ? (d.Y > 0 ? BlockFacing.UP : BlockFacing.DOWN)
                             : Math.Abs(d.X) >= Math.Abs(d.Z) ? (d.X > 0 ? BlockFacing.EAST : BlockFacing.WEST)
                             : (d.Z > 0 ? BlockFacing.SOUTH : BlockFacing.NORTH);
            var n = face.Normali;
            var sel = new BlockSelection
            {
                Position = pos.Copy(), Face = face,
                HitPosition = new Vec3d(0.5 + n.X * 0.5, 0.5 + n.Y * 0.5, 0.5 + n.Z * 0.5)
            };
            NpcManager.FaceTowards(bot, center);

            var hand = bot.RightHandItemSlot;
            string heldBefore = ItemInfo.Short(hand?.Itemstack);
            int qtyBefore = hand?.StackSize ?? 0;
            string blockBefore = block.Code?.ToShortString();
            string blockName = block.GetPlacedBlockName(World, pos);

            var player = BotPlayer.For(bot, botName);
            bool used;
            float held = 0;
            try
            {
                used = block.OnBlockInteractStart(World, player, sel);
                if (used && hold > 0)
                {
                    while (held < hold)
                    {
                        held += 0.1f;
                        if (!block.OnBlockInteractStep(held, World, player, sel)) break;
                    }
                    block.OnBlockInteractStop(held, World, player, sel);
                }
            }
            catch (Exception e)
            {
                throw new ToolException($"{blockName} can't be used by a bot: its code needs a real player " +
                                        $"({e.GetType().Name}: {e.Message})");
            }

            hand?.MarkDirty();
            SyncGear(bot);
            string blockAfter = ba.GetBlock(pos).Code?.ToShortString();
            return new
            {
                block = blockName,
                used,
                heldBefore,
                heldAfter = ItemInfo.Short(hand?.Itemstack),
                handChanged = heldBefore != ItemInfo.Short(hand?.Itemstack) || qtyBefore != (hand?.StackSize ?? 0),
                blockChanged = blockBefore != blockAfter ? blockAfter : null,
                note = used ? null : "The block didn't react. It may need a different item in the right hand, an empty hand, or a real player."
            };
        }

        public object UseDoor(EntityAgent bot, BlockPos pos, bool? open)
        {
            Require(Cfg.AllowDoors, "Using doors");
            var door = Doors.Find(World, pos) ?? throw new ToolException("No door, gate or trapdoor there");
            RequireReach(bot, door.Pos);
            RequireClaimAccess(door.Pos, useOnly: true);
            bool target = open ?? !door.Opened;
            door.Set(target);
            NpcManager.FaceTowards(bot, door.Pos.ToVec3d().Add(0.5, 0.5, 0.5));
            return new { door = World.BlockAccessor.GetBlock(door.Pos).Code?.ToShortString(), opened = door.Opened };
        }

        IBlockEntityContainer Container(EntityAgent bot, BlockPos pos)
        {
            Require(Cfg.AllowContainerAccess, "Container access");
            RequireReach(bot, pos);
            RequireClaimAccess(pos, useOnly: true);
            return World.BlockAccessor.GetBlockEntity(pos) as IBlockEntityContainer
                   ?? throw new ToolException("That block has no inventory");
        }

        public object ContainerList(EntityAgent bot, BlockPos pos)
        {
            var c = Container(bot, pos);
            var items = new List<object>();
            for (int i = 0; i < c.Inventory.Count; i++)
                if (!c.Inventory[i].Empty) items.Add(ItemInfo.Full(World, c.Inventory[i], i.ToString(), bot));
            return new { container = World.BlockAccessor.GetBlock(pos).Code?.ToShortString(), slots = c.Inventory.Count, items };
        }

        public object ContainerPut(EntityAgent bot, BlockPos pos, string slotOrItem, int quantity)
        {
            var c = Container(bot, pos);
            var (id, src) = FindSlot(bot, slotOrItem);
            int want = Math.Clamp(quantity <= 0 ? src.StackSize : quantity, 1, src.StackSize);
            var part = src.TakeOut(want);
            int moved = Inventories.PutInto(World, c.Inventory, part);
            if (part.StackSize > 0)
            {
                // Return what didn't fit.
                if (src.Empty) src.Itemstack = part; else src.Itemstack.StackSize += part.StackSize;
            }
            src.MarkDirty();
            (c as BlockEntity)?.MarkDirty(true);
            SyncGear(bot);
            return new { put = moved, from = id, containerFull = part.StackSize > 0 };
        }

        public object ContainerTake(EntityAgent bot, BlockPos pos, string containerSlotOrItem, int quantity)
        {
            var c = Container(bot, pos);
            ItemSlot src = null;
            if (int.TryParse(containerSlotOrItem, out int idx) && idx >= 0 && idx < c.Inventory.Count) src = c.Inventory[idx];
            else src = c.Inventory.FirstOrDefault(s => !s.Empty && s.Itemstack.Collectible.Code.ToShortString()
                                                      .Contains(containerSlotOrItem ?? "", StringComparison.OrdinalIgnoreCase));
            if (src == null || src.Empty) throw new ToolException("No such item in the container; use container_list");
            int want = Math.Clamp(quantity <= 0 ? src.StackSize : quantity, 1, src.StackSize);
            var part = src.TakeOut(want);
            string desc = ItemInfo.Short(part);
            bot.TryGiveItemStack(part);
            if (part.StackSize > 0)
            {
                if (src.Empty) src.Itemstack = part; else src.Itemstack.StackSize += part.StackSize;
            }
            src.MarkDirty();
            (c as BlockEntity)?.MarkDirty(true);
            SyncGear(bot);
            return new { took = desc, keptInContainer = part.StackSize, inventoryFull = part.StackSize > 0 };
        }

        // ================= eating =================

        public (string slotId, ItemStack what) BeginEat(EntityAgent bot, string slotOrItem)
        {
            var (id, slot) = FindSlot(bot, slotOrItem);
            var s = slot.Itemstack;
            var food = s.Collectible.GetNutritionProperties(World, s, bot);
            bool heals = s.Collectible.Attributes?["health"].Exists == true;
            bool meal = s.Collectible is BlockMeal m && m.GetContentNutritionProperties(World, slot, bot) != null;
            if (meal && bot.GetBehavior<EntityBehaviorHunger>() == null)
                throw new ToolException("Meals need BotHunger on in ModConfig/agentpc.json");
            if (food == null && !heals && !meal)
                throw new ToolException($"{s.GetName()} isn't edible");
            bot.AnimManager?.StartAnimation("eat");
            return (id, s.Clone());
        }

        /// BlockMeal.tryFinishEatMeal/Consume for a bot: they need an IPlayer, so this mirrors them
        /// with the bot's own hunger behavior and backpack.
        object EatMeal(EntityAgent bot, ItemSlot slot, BlockMeal meal)
        {
            var stack = slot.Itemstack;
            var contents = meal.GetNonEmptyContents(World, stack);
            float servings = contents.Length == 0 ? 0 : meal.GetQuantityServings(World, stack);
            var hunger = bot.GetBehavior<EntityBehaviorHunger>();
            var mul = meal.GetNutritionHealthMul(null, slot, bot);
            var props = BlockMeal.GetContentNutritionProperties(World, slot, contents, bot,
                string.IsNullOrEmpty(meal.GetRecipeCode(World, stack)), mul[0], mul[1]);
            if (props == null || servings <= 0) throw new ToolException($"{stack.GetName()} is empty");

            float total = props.Where(p => p != null).Sum(p => p.Satiety);
            float portion = Math.Min(servings, GameMath.Clamp((hunger.MaxSaturation - hunger.Saturation) / Math.Max(1f, total), 0f, 1f));
            if (portion <= 0) throw new ToolException("Bot is full; eat later");

            float sat = 0, heal = 0, intox = 0;
            foreach (var p in props.Where(p => p != null))
            {
                float s = portion * p.Satiety;
                bot.ReceiveSaturation(s, p.FoodCategory, Math.Min(1.3f, portion * 3f) * 10f + s / 70f * 60f);
                sat += s; heal += portion * p.Health; intox += portion * p.Intoxication;
                var eaten = p.EatenStack?.ResolvedItemstack?.Clone();
                if (eaten != null && !bot.TryGiveItemStack(eaten)) World.SpawnItemEntity(eaten, bot.Pos.XYZ);
            }
            bot.WatchedAttributes.SetFloat("intoxication", Math.Min(1.1f, bot.WatchedAttributes.GetFloat("intoxication") + intox));
            if (heal != 0)
                bot.ReceiveDamage(new DamageSource { Source = EnumDamageSource.Internal,
                    Type = heal > 0 ? EnumDamageType.Heal : EnumDamageType.Poison }, Math.Abs(heal));

            float left = Math.Max(0, servings - portion);
            string container = null;
            if (left > 0)
            {
                var one = slot.StackSize == 1 ? stack : slot.TakeOut(1);
                meal.SetQuantityServings(World, one, left);
                if (one != stack && !bot.TryGiveItemStack(one)) World.SpawnItemEntity(one, bot.Pos.XYZ);
            }
            else if (meal.Attributes?["eatenBlock"].Exists == true)
            {
                var bowl = new ItemStack(World.GetBlock(new AssetLocation(meal.Attributes["eatenBlock"].AsString())));
                container = bowl.GetName();
                if (slot.StackSize == 1) slot.Itemstack = bowl;
                else { slot.TakeOut(1); if (!bot.TryGiveItemStack(bowl)) World.SpawnItemEntity(bowl, bot.Pos.XYZ); }
            }
            else slot.TakeOut(1);
            slot.MarkDirty();

            var h = bot.GetBehavior<EntityBehaviorHunger>();
            return new
            {
                ate = $"{Math.Round(portion, 2)} serving(s) of {stack.GetName()}",
                satiety = Math.Round(sat, 1), health = Math.Round(heal, 1), servingsLeft = Math.Round(left, 2),
                emptyContainer = container,
                saturation = h == null ? null : $"{Math.Round(h.Saturation)}/{Math.Round(h.MaxSaturation)}"
            };
        }

        /// Applies food like CollectibleObject.tryEatStop does for players, minus the player-only parts.
        public object FinishEat(EntityAgent bot, string slotId, ItemStack expected)
        {
            bot.AnimManager?.StopAnimation("eat");
            var slot = Slots(bot).FirstOrDefault(s => s.id == slotId).slot;
            if (slot == null || slot.Empty || !slot.Itemstack.Equals(World, expected, GlobalConstants.IgnoredStackAttributes))
                throw new ToolException("The item moved or changed before it was eaten");

            var stack = slot.Itemstack;
            var c = stack.Collectible;
            var food = c.GetNutritionProperties(World, stack, bot);
            float healed = 0, satiety = 0;

            if (c is BlockMeal meal)
                return EatMeal(bot, slot, meal);

            if (food != null)
            {
                float spoil = c.UpdateAndGetTransitionState(World, slot, EnumTransitionType.Perish)?.TransitionLevel ?? 0f;
                float satMul = GlobalConstants.FoodSpoilageSatLossMul(spoil, stack, bot);
                float hpMul = GlobalConstants.FoodSpoilageHealthLossMul(spoil, stack, bot);
                satiety = food.Satiety * satMul;
                bot.ReceiveSaturation(satiety, food.FoodCategory, food.SaturationLossDelay);
                healed = food.Health * hpMul;
                var eaten = food.EatenStack?.ResolvedItemstack?.Clone();
                slot.TakeOut(1);
                if (eaten != null)
                {
                    if (slot.Empty) slot.Itemstack = eaten;
                    else if (!bot.TryGiveItemStack(eaten) || eaten.StackSize > 0) World.SpawnItemEntity(eaten, bot.Pos.XYZ);
                }
                bot.WatchedAttributes.SetFloat("intoxication", Math.Min(1.1f, bot.WatchedAttributes.GetFloat("intoxication") + food.Intoxication));
            }
            else
            {
                healed = c.Attributes["health"].AsFloat();
                slot.TakeOut(1);
            }

            if (healed != 0)
                bot.ReceiveDamage(new DamageSource
                {
                    Source = EnumDamageSource.Internal,
                    Type = healed > 0 ? EnumDamageType.Heal : EnumDamageType.Poison
                }, Math.Abs(healed));
            bot.PlayEntitySound("eat");
            slot.MarkDirty();
            SyncGear(bot);

            var hunger = bot.GetBehavior<EntityBehaviorHunger>();
            return new
            {
                ate = expected.GetName(),
                satiety = Math.Round(satiety),
                health = Math.Round(healed, 2),
                poisoned = healed < 0,
                saturation = hunger == null ? null : $"{hunger.Saturation:0}/{hunger.MaxSaturation:0}"
            };
        }

        // ================= combat =================

        readonly Dictionary<long, long> lastAttackMs = new();

        public object Attack(EntityAgent bot, Entity target)
        {
            Require(Cfg.AllowAttack, "Attacking");
            if (target == null || !target.Alive) throw new ToolException("Target is not alive");
            if (target.EntityId == bot.EntityId) throw new ToolException("A bot can't attack itself");
            if (target is EntityPlayer && !Cfg.AllowAttackPlayers) throw new ToolException("Bots may not attack players on this server");
            if (target is EntityItem) throw new ToolException("That's an item on the ground; use pick_up_items");

            long now = World.ElapsedMilliseconds;
            if (lastAttackMs.TryGetValue(bot.EntityId, out long last) && now - last < Cfg.AttackCooldownSeconds * 1000)
                throw new ToolException($"Still recovering from the last swing ({Cfg.AttackCooldownSeconds}s cooldown)");

            var slot = bot.RightHandItemSlot;
            var stack = slot.Itemstack;
            float range = Math.Max(stack?.Collectible.GetAttackRange(stack) ?? GlobalConstants.DefaultAttackRange, 2.5f);
            var eye = Perception.EyePos(bot);
            var center = target.Pos.XYZ.AddCopy(0, (target.SelectionBox?.Y2 ?? 1) / 2, 0);
            double reach = eye.DistanceTo(center) - (target.SelectionBox?.XSize ?? 0.6) / 2;
            if (reach > range + 0.5) throw new ToolException($"Too far to hit ({reach:0.0} blocks, weapon reach {range:0.0}). Get closer first.");

            var (bs, _) = Perception.RayCast(World, bot, center);
            if (bs != null && eye.DistanceTo(bs.Position.ToVec3d().Add(bs.HitPosition)) < eye.DistanceTo(center) - 0.3)
                throw new ToolException($"A block ({World.BlockAccessor.GetBlock(bs.Position).Code?.ToShortString()}) is in the way");

            NpcManager.FaceTowards(bot, center);
            lastAttackMs[bot.EntityId] = now;

            // Same formula as EntityAgent.OnInteract for players, which can't be called directly:
            // it casts the attacker to EntityPlayer and throws for a bot.
            float basePower = stack == null ? 0.5f : stack.Collectible.GetAttackPower(stack);
            float damage = basePower;
            int tier = stack?.Collectible.GetToolTier(slot) ?? 0;
            float mult = bot.Stats.GetBlended("meleeWeaponsDamage");
            if (target.Properties.Attributes?["isMechanical"].AsBool() == true) mult *= bot.Stats.GetBlended("mechanicalsDamage");
            damage *= mult;
            bool crit = false;
            if (stack != null) damage = stack.Collectible.GetDamageToEntity(damage, target, stack, ref crit);

            var src = new DamageSource
            {
                Source = EnumDamageSource.Entity,
                SourceEntity = bot,
                CauseEntity = bot,
                Type = EnumDamageType.BluntAttack,
                HitPosition = center.SubCopy(target.Pos.XYZ),
                DamageTier = tier,
                KnockbackStrength = 1
            };
            // The game calls this before every player hit: durability loss, plus whatever on-hit code
            // the weapon (or a weapon mod) adds.
            if (stack != null && !target.IsActivityRunning("invulnerable"))
                stack.Collectible.OnAttackingWith(World, bot, target, slot);
            bool hit = target.ReceiveDamage(src, damage);
            if (hit)
            {
                if (target is EntityAgent ta) bot.DidAttack(src, ta);
                World.PlaySoundAt(new AssetLocation("sounds/player/slap"), target);
            }
            SetSwing(bot, true);
            World.RegisterCallback(_ => SetSwing(bot, false), 400);
            SyncGear(bot);

            var hp = target.WatchedAttributes.GetTreeAttribute("health");
            return new
            {
                hit, damage = Math.Round(damage, 2), critical = crit,
                target = Perception.NameOf(target),
                targetHealth = hp == null ? (float?)null : (float)Math.Round(hp.GetFloat("currenthealth"), 1),
                targetAlive = target.Alive,
                weapon = stack?.GetName() ?? "fists",
                // What the item itself says it hits for. 0.5 on a weapon means it gets its damage some
                // other way (e.g. a weapon mod with its own swing code), which bots can't use.
                weaponAttackPower = Math.Round(basePower, 2)
            };
        }
    }

    /// Doors/gates (BEBehaviorDoor) and trapdoors (BEBehaviorTrapDoor) behind one interface.
    public class DoorHandle
    {
        readonly BEBehaviorDoor door;
        readonly BEBehaviorTrapDoor trap;
        public DoorHandle(BEBehaviorDoor d) { door = d; }
        public DoorHandle(BEBehaviorTrapDoor t) { trap = t; }
        public BlockPos Pos => door?.Pos ?? trap.Pos;
        public bool Opened => door?.Opened ?? trap.Opened;
        public bool IsTrapdoor => trap != null;
        public void Set(bool open)
        {
            if (Opened == open) return;
            if (door != null) door.ToggleDoorState(null, open);
            else trap.ToggleDoorState(null, open);
        }
    }

    public static class Doors
    {
        /// Door blocks span two blocks; the behavior lives on one of them. Trapdoors are single blocks.
        public static DoorHandle Find(IWorldAccessor world, BlockPos pos)
        {
            var ba = world.BlockAccessor;
            var be = ba.GetBlockEntity(pos);
            if (be?.GetBehavior<BEBehaviorTrapDoor>() is { } t) return new DoorHandle(t);
            if (be?.GetBehavior<BEBehaviorDoor>() is { } d) return new DoorHandle(d);
            if (ba.GetBlockEntity(pos.DownCopy())?.GetBehavior<BEBehaviorDoor>() is { } d2) return new DoorHandle(d2);
            return null;
        }
    }
}
