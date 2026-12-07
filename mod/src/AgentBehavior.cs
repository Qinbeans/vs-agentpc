using System;
using System.Collections.Generic;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace AgentPC
{
    /// Server-side behavior attached in code to every AgentPC bot (it is not in the entity JSON,
    /// so clients never need it). Gives the bot a backpack, reports damage and death to the
    /// event log, and makes sure items are never lost when it dies.
    public class AgentBehavior : EntityBehavior
    {
        public const string BackpackAttr = "agentpcBackpack";

        readonly AgentPCModSystem mod;
        public InventoryGeneric Backpack { get; private set; }

        public AgentBehavior(Entity entity, AgentPCModSystem mod) : base(entity) { this.mod = mod; }

        public override string PropertyName() => "agentpc";

        string NpcName => entity.WatchedAttributes.GetString(NpcManager.NameAttr) ?? "?";

        /// Called once right after the behavior is attached (the entity is already initialized).
        public void Setup()
        {
            int slots = Math.Clamp(mod.Config.BackpackSlots, 0, 64);
            Backpack = new InventoryGeneric(slots, "agentpcbackpack", entity.EntityId.ToString(), entity.Api);
            var tree = entity.Attributes.GetTreeAttribute(BackpackAttr);
            if (tree != null) Backpack.FromTreeAttributes(tree);
            Backpack.SlotModified += _ => StoreBackpack();

            var health = entity.GetBehavior<EntityBehaviorHealth>();
            if (health != null) health.onDamaged += OnDamaged;
        }

        /// Entity.Attributes is written to the save file but never sent to clients.
        public void StoreBackpack()
        {
            if (Backpack == null) return;
            var tree = new TreeAttribute();
            Backpack.ToTreeAttributes(tree);
            entity.Attributes[BackpackAttr] = tree;
            entity.World.BlockAccessor.GetChunkAtBlockPos(entity.Pos.AsBlockPos)?.MarkModified();
        }

        /// Items the bot collects go into the backpack first, so hands only ever hold what
        /// the agent chose with `equip`. Overflow falls through to the vanilla gear inventory.
        public override bool TryGiveItemStack(ItemStack itemstack, ref EnumHandling handling)
        {
            if (Backpack == null || itemstack == null || itemstack.StackSize <= 0) return false;
            int moved = Inventories.PutInto(entity.World, Backpack, itemstack);
            if (moved <= 0) return false;
            handling = itemstack.StackSize <= 0 ? EnumHandling.PreventSubsequent : EnumHandling.Handled;
            return true;
        }

        float OnDamaged(float damage, DamageSource src)
        {
            if (src.Type == EnumDamageType.Heal || damage <= 0 || !entity.Alive) return damage;
            var by = src.GetCauseEntity() ?? src.SourceEntity;
            mod.Events.Add(NpcName, "damaged", new
            {
                amount = Math.Round(damage, 2),
                damageType = src.Type.ToString(),
                source = src.Source.ToString(),
                by = by == null ? null : Perception.Describe(by, entity),
                projectile = src.SourceEntity != null && src.SourceEntity != by ? src.SourceEntity.Code?.ToShortString() : null,
                healthAfter = Math.Round(Math.Max(0, (entity.GetBehavior<EntityBehaviorHealth>()?.Health ?? 0) - damage), 2),
                healthFraction = entity.GetBehavior<EntityBehaviorHealth>() is { MaxHealth: > 0 } h
                    ? Math.Round(Math.Max(0, h.Health - damage) / h.MaxHealth, 2) : (double?)null
            });
            return damage;
        }

        public override void OnEntityDeath(DamageSource src)
        {
            var by = src?.GetCauseEntity() ?? src?.SourceEntity;
            mod.Events.Add(NpcName, "died", new
            {
                damageType = src?.Type.ToString(),
                source = src?.Source.ToString(),
                by = by == null ? null : Perception.Describe(by, entity),
                pos = new { x = Math.Round(entity.Pos.X, 1), y = Math.Round(entity.Pos.Y, 1), z = Math.Round(entity.Pos.Z, 1) }
            });

            if (mod.Config.DropInventoryOnDeath) DropEverything();
            mod.Npcs.OnNpcDied(entity);
        }

        public void DropEverything()
        {
            var pos = entity.Pos.XYZ.AddCopy(0, 0.5, 0);
            Backpack?.DropAll(pos);
            entity.GetBehavior<EntityBehaviorSeraphInventory>()?.Inventory?.DropAll(pos);
            entity.WatchedAttributes.MarkAllDirty();
        }

        public override void OnEntityDespawn(EntityDespawnData despawn)
        {
            var health = entity.GetBehavior<EntityBehaviorHealth>();
            if (health != null) health.onDamaged -= OnDamaged;
        }
    }

    public static class Inventories
    {
        /// Moves as much of `stack` as fits into `inv`, merging into matching stacks first.
        /// Reduces stack.StackSize by the amount moved and returns that amount.
        public static int PutInto(IWorldAccessor world, IInventory inv, ItemStack stack)
        {
            var src = new DummySlot(stack.Clone());
            int before = src.StackSize;
            var skip = new List<ItemSlot>();
            while (!src.Empty)
            {
                var best = inv.GetBestSuitedSlot(src, null, skip);
                if (best?.slot == null || best.weight <= 0) break;
                var op = new ItemStackMoveOperation(world, EnumMouseButton.Left, 0, EnumMergePriority.AutoMerge, src.StackSize);
                src.TryPutInto(best.slot, ref op);
                best.slot.MarkDirty();
                skip.Add(best.slot);
            }
            int moved = before - (src.Itemstack?.StackSize ?? 0);
            stack.StackSize -= moved;
            return moved;
        }
    }
}
