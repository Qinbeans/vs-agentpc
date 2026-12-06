using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.API.Util;
using Vintagestory.GameContent;

namespace AgentPC
{
    /// Player-style log out: the bot leaves the world with everything it has (health, hunger,
    /// clothes, hands, backpack, position) and comes back exactly as it was. While logged out
    /// it can't be hurt, starve or be robbed. Stored in the world save, like player data.
    public class LogoutStore
    {
        const string SaveKey = "agentpc-loggedout";

        readonly ICoreServerAPI api;
        Dictionary<string, byte[]> stored = new(StringComparer.OrdinalIgnoreCase);

        public LogoutStore(ICoreServerAPI api)
        {
            this.api = api;
            var data = api.WorldManager.SaveGame.GetData(SaveKey);
            if (data != null)
            {
                try { stored = new Dictionary<string, byte[]>(SerializerUtil.Deserialize<Dictionary<string, byte[]>>(data), StringComparer.OrdinalIgnoreCase); }
                catch (Exception e) { api.Logger.Error("[AgentPC] Could not read logged-out bots: " + e.Message); }
            }
            api.Event.GameWorldSave += Save;
        }

        public IEnumerable<string> Names => stored.Keys;
        public bool Has(string name) => stored.ContainsKey(name);

        void Save() => api.WorldManager.SaveGame.StoreData(SaveKey, SerializerUtil.Serialize(stored));

        public void Store(string name, Entity e)
        {
            e.GetBehavior<AgentBehavior>()?.StoreBackpack();
            BotActions.SyncGear(e);

            using var ms = new MemoryStream();
            using (var w = new BinaryWriter(ms))
            {
                w.Write(api.ClassRegistry.GetEntityClassName(e.GetType()));
                e.ToBytes(w, false);
                // Gear (clothes + hands) separately: spawning hands out the entity type's starter
                // kit, which would otherwise mix with what the bot really had.
                var gear = new TreeAttribute();
                e.GetBehavior<EntityBehaviorSeraphInventory>()?.Inventory?.ToTreeAttributes(gear);
                gear.ToBytes(w);
            }
            stored[name] = ms.ToArray();
            Save();
        }

        /// Recreates the bot at its saved position (or `at`, if given). Caller re-registers it.
        public Entity Restore(string name, Vec3d at)
        {
            if (!stored.TryGetValue(name, out var bytes)) throw new ToolException($"'{name}' is not logged out");

            using var r = new BinaryReader(new MemoryStream(bytes));
            var e = api.ClassRegistry.CreateEntity(r.ReadString());
            e.FromBytes(r, false);
            var gear = new TreeAttribute();
            gear.FromBytes(r);

            if (at != null) e.Pos.SetPos(at);
            var bp = e.Pos.AsBlockPos;
            if (api.World.BlockAccessor.GetChunkAtBlockPos(bp) == null)
                throw new ToolException($"The area where '{name}' logged out ({bp.X}, {bp.Y}, {bp.Z}) isn't loaded; " +
                                        "have a player go there, or pass near_player");
            e.Pos.Motion.Set(0, 0, 0);
            api.World.SpawnEntity(e);

            var inv = e.GetBehavior<EntityBehaviorSeraphInventory>()?.Inventory;
            if (inv != null)
            {
                inv.DiscardAll();
                inv.FromTreeAttributes(gear);
                BotActions.SyncGear(e);
            }
            stored.Remove(name);
            Save();
            return e;
        }
    }
}
