using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;

namespace AgentPC
{
    /// A stand-in IServerPlayer for a bot, so block code written for players
    /// (Block.OnBlockInteractStart, BlockEntity.GetBlockInfo...) can run on the bot's behalf.
    ///
    /// InventoryManager.ActiveHotbarSlot / OffhandHotbarSlot are the bot's hands, PlayerName /
    /// PlayerUID name the bot, WorldData.CurrentGameMode is Survival. Entity is null: a bot is
    /// not an EntityPlayer, so code that needs the player's entity throws and use_block says so.
    ///
    /// IPlayer has an internal abstract member (IsInInteractionRangeOf(BlockPos, float)), so this
    /// class only compiles and loads because the csproj publicizes that one member (Krafs.Publicizer).
    public class BotPlayer : IServerPlayer
    {
        readonly EntityAgent bot;
        readonly string name;

        public BotPlayer(EntityAgent bot, string name)
        {
            this.bot = bot;
            this.name = name;
            InventoryManager = StandIn.Make<IPlayerInventoryManager>(bot);
            WorldData = StandIn.Make<IWorldPlayerData>(bot);
            Role = StandIn.Make<IPlayerRole>(bot);
            ServerData = StandIn.Make<IServerPlayerData>(bot);
        }

        public static IServerPlayer For(EntityAgent bot, string name) => new BotPlayer(bot, name);

        // ---- IPlayer ----
        public IPlayerRole Role { get; set; }
        public PlayerGroupMembership[] Groups => Array.Empty<PlayerGroupMembership>();
        public List<Entitlement> Entitlements { get; } = new();
        public BlockSelection CurrentBlockSelection => null;
        public EntitySelection CurrentEntitySelection => null;
        public string PlayerName => name;
        public string PlayerUID => "agentpc-bot:" + name;
        public int ClientId => 0;
        public EntityPlayer Entity => null;
        public IWorldPlayerData WorldData { get; }
        public IPlayerInventoryManager InventoryManager { get; }
        public string[] Privileges => Array.Empty<string>();
        public bool ImmersiveFpMode => false;

        public PlayerGroupMembership[] GetGroups() => Array.Empty<PlayerGroupMembership>();
        public PlayerGroupMembership GetGroup(int groupId) => null;
        public bool HasPrivilege(string privilegeCode) => false;
        public bool IsInInteractionRangeOf(BlockPos blockPos, float slack) =>
            bot.Pos.XYZ.DistanceTo(blockPos.ToVec3d().Add(0.5, 0.5, 0.5)) <= 5 + slack;
        public bool IsInInteractionRangeOf(Entity entity, float slack) =>
            bot.Pos.XYZ.DistanceTo(entity.Pos.XYZ) <= 5 + slack;

        // ---- IServerPlayer ----
        public int ItemCollectMode { get; set; }
        public int CurrentChunkSentRadius { get; set; }
        public EnumClientState ConnectionState => EnumClientState.Playing;
        public string IpAddress => "";
        public string LanguageCode => "en";
        public float Ping => 0;
        public IServerPlayerData ServerData { get; }

        public event OnEntityAction InWorldAction { add { } remove { } }
        public void BroadcastPlayerData(bool sendInventory = false) { }
        public void Disconnect() { }
        public void Disconnect(string message) { }
        public void SendIngameError(string code, string message = null, params object[] langparams) { }
        public void SendMessage(int groupId, string message, EnumChatType chatType, string data = null) { }
        public void SendLocalisedMessage(int groupId, string message, params object[] args) { }
        public void SetRole(string roleCode) { }
        public void SetSpawnPosition(PlayerSpawnPos pos) { }
        public void ClearSpawnPosition() { }
        public FuzzyEntityPos GetSpawnPosition(bool consumeSpawnUse) => null;
        public void SetModData<T>(string key, T data) { }
        public T GetModData<T>(string key, T defaultValue = default) => defaultValue;
        public void SetModdata(string key, byte[] data) { }
        public void RemoveModdata(string key) { }
        public byte[] GetModdata(string key) => null;

        public override string ToString() => "AgentPC bot " + name;
    }

    /// Generated stand-ins for the player's sub-objects (inventory manager, world data, role...).
    /// Hands and game mode answer for the bot; everything else is empty.
    public class StandIn : DispatchProxy
    {
        EntityAgent bot;
        static readonly ConcurrentDictionary<Type, object> Defaults = new();

        public static T Make<T>(EntityAgent bot) where T : class => (T)Make(typeof(T), bot);

        static object Make(Type iface, EntityAgent bot)
        {
            var p = DispatchProxy.Create(iface, typeof(StandIn));
            ((StandIn)p).bot = bot;
            return p;
        }

        protected override object Invoke(MethodInfo method, object[] args)
        {
            switch (method.Name)
            {
                case "get_ActiveHotbarSlot": return bot.RightHandItemSlot;
                case "get_OffhandHotbarSlot": return bot.LeftHandItemSlot;
                case "get_ActiveHotbarSlotNumber": return 0;
                case "get_CurrentGameMode": return EnumGameMode.Survival;
                case "get_Code": return "agentpc-bot";
                case "GetHashCode": return bot?.EntityId.GetHashCode() ?? 0;
                case "Equals": return ReferenceEquals(args?[0], this);
                case "ToString": return "AgentPC bot stand-in";
            }
            var rt = method.ReturnType;
            if (rt == typeof(void)) return null;
            if (rt == typeof(string)) return "";
            if (rt.IsValueType) return Defaults.GetOrAdd(rt, Activator.CreateInstance);
            if (rt.IsInterface && method.Name.StartsWith("get_")) return Make(rt, bot);
            return null;
        }
    }
}
