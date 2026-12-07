using System;
using System.Threading.Tasks;
using Vintagestory.API.Common;
using Vintagestory.API.Server;

namespace AgentPC
{
    public class AgentPCConfig
    {
        /// Keep this on loopback unless you put a TLS reverse proxy in front.
        public string BindAddress = "127.0.0.1";
        public int Port = 8787;
        /// Bearer token agents must send. Generated on first run if empty.
        public string AuthToken = "";
        /// Must be an entity whose class derives from EntityAnimalBot (it supplies the pathfinder).
        public string NpcEntityCode = "game:playerbot";
        /// The vanilla playerbot spawns holding a blade and wearing armor. Off by default so
        /// agents start empty-handed and can't conjure free gear by spawning and despawning.
        public bool GiveStarterKit = false;
        public int MaxNpcs = 8;
        public int ChatBufferSize = 500;
        public float DefaultWalkSpeed = 0.03f;
        public float MaxWalkSpeed = 0.06f;
        /// A* search budget for move_to. The game's own default is 999 nodes.
        public int PathSearchDepth = 5000;
        /// Vertical speed on ladders and vines (blocks per tick-ish; raise if climbing looks slow).
        public float ClimbSpeed = 0.035f;
        /// If true, any session may drive an NPC nobody has connected to.
        public bool AllowUnclaimedControl = false;
        public double MaxMoveDistance = 256;
        /// Longest watch_events wait as a plain call (seconds). Keep it a little under the request
        /// timeout of any proxy or gateway in front of the server (e.g. 90 behind a 100 s gateway).
        public int WatchMaxSeconds = 90;
        /// MCP sessions idle this long are dropped and their NPCs released.
        public int SessionIdleMinutes = 30;

        // ---- Body ----
        /// Extra storage beyond the two hands. Saved with the bot (server-side only).
        public int BackpackSlots = 20;
        /// Gives bots the vanilla hunger behavior, so food matters and they can starve.
        public bool BotHunger = true;
        /// Drop hands, clothing and backpack where the bot dies, like a player.
        public bool DropInventoryOnDeath = true;
        /// Players can hand a bot the stack they hold by right-clicking it.
        public bool AcceptGifts = true;

        // ---- Actions (each tool group can be switched off) ----
        /// Max distance from the bot's eyes to a block or entity it acts on (players: ~4.5–5).
        public double Reach = 4.5;
        public bool AllowBlockBreaking = true;
        public bool AllowBlockPlacing = true;
        public bool AllowDoors = true;
        /// use_block: right-click any block with what the bot holds (stoves, querns, levers...).
        public bool AllowUseBlock = true;
        public bool AllowContainerAccess = true;
        public bool AllowAttack = true;
        /// Bots never hit players unless this is on.
        public bool AllowAttackPlayers = false;
        /// A single break_block refuses anything that would take longer than this.
        public double MaxMiningSeconds = 30;
        // ---- Plans (plan_execute runs a bot's step list on the server) ----
        public bool AllowPlans = true;
        /// Longest a plan may run, and the most steps it may take.
        public int PlanMaxSeconds = 1800;
        public int PlanMaxSteps = 20000;

        /// Seconds between attacks per bot.
        public double AttackCooldownSeconds = 0.8;
        /// Block codes (wildcards allowed) bots may never break.
        public string[] UnbreakableBlocks = { "game:mantle", "game:meteorite-*" };
        /// Bots may build, break and open containers inside land claims only when the claim's
        /// owner is listed here (player name or UID). Unclaimed land is always allowed.
        public string[] TrustedClaimOwners = Array.Empty<string>();
    }

    public class AgentPCModSystem : ModSystem
    {
        public const string Version = "0.3.0";
        public const string ConfigFile = "agentpc.json";

        public ICoreServerAPI Api { get; private set; }
        public AgentPCConfig Config { get; private set; }
        public NpcManager Npcs { get; private set; }
        public ChatLog Chat { get; private set; }
        public EventLog Events { get; private set; }

        McpHttpServer server;
        McpTools tools;

        public override bool ShouldLoad(EnumAppSide side) => side == EnumAppSide.Server;

        public override void StartServerSide(ICoreServerAPI api)
        {
            Api = api;

            Config = api.LoadModConfig<AgentPCConfig>(ConfigFile) ?? new AgentPCConfig();
            if (string.IsNullOrWhiteSpace(Config.AuthToken))
            {
                Config.AuthToken = Guid.NewGuid().ToString("N");
                api.Logger.Notification($"[AgentPC] Generated auth token, see ModConfig/{ConfigFile}");
            }
            api.StoreModConfig(Config, ConfigFile);

            Chat = new ChatLog(Config.ChatBufferSize);
            Events = new EventLog(Config.ChatBufferSize);
            Npcs = new NpcManager(this);

            api.Event.PlayerChat += Chat.OnPlayerChat;
            new PlayerWatch(this).Register();
            api.Event.OnEntityLoaded += Npcs.OnEntityLoaded;
            api.Event.OnPlayerInteractEntity += Npcs.OnPlayerInteractEntity;
            api.Event.RegisterGameTickListener(Npcs.OnTick, 250);
            api.Event.RegisterGameTickListener(Npcs.OnClimbTick, 50);

            api.Event.ServerRunPhase(EnumServerRunPhase.RunGame, () =>
            {
                Npcs.Logouts = new LogoutStore(api);
                Npcs.Rediscover();
                tools = new McpTools(this);
                server = new McpHttpServer(this, tools);
                try { server.Start(); }
                catch (Exception e) { api.Logger.Error($"[AgentPC] Could not start MCP endpoint: {e.Message}"); }
            });
            api.Event.ServerRunPhase(EnumServerRunPhase.Shutdown, () => { tools?.StopAllPlans("server_stopping"); server?.Stop(); });

            api.Logger.Notification($"[AgentPC] loaded v{Version}");
        }

        public override void Dispose() => server?.Stop();

        /// The playerbot shares the player's shape but its entity type lists only a few of the
        /// player's animations, so poses the game starts by name (sitboatidle in a boat, riding
        /// poses on mounts) do nothing. Copy the player's untriggered animations it lacks.
        public override void AssetsFinalize(ICoreAPI api)
        {
            var player = api.World.GetEntityType(new AssetLocation("game:player"))?.Client;
            var cfg = api.LoadModConfig<AgentPCConfig>(ConfigFile) ?? new AgentPCConfig();
            var bot = api.World.GetEntityType(new AssetLocation(cfg.NpcEntityCode))?.Client;
            if (player?.Animations == null || bot == null) return;

            var anims = new System.Collections.Generic.List<AnimationMetaData>(bot.Animations ?? Array.Empty<AnimationMetaData>());
            int added = 0;
            foreach (var a in player.Animations)
            {
                if (a?.Code == null || a.TriggeredBy != null || bot.AnimationsByMetaCode.ContainsKey(a.Code)) continue;
                var copy = a.Clone();
                copy.ClientSide = false; // the server starts these for bots; no client code does
                anims.Add(copy);
                bot.AnimationsByMetaCode[copy.Code] = copy;
                bot.AnimationsByCrc32[copy.CodeCrc32] = copy;
                added++;
            }
            bot.Animations = anims.ToArray();
            api.Logger.Notification($"[AgentPC] gave {cfg.NpcEntityCode} {added} player animations (seat and riding poses)");
        }

        /// Game state may only be touched on the main thread. HTTP requests arrive on
        /// thread-pool threads, so every tool marshals its work through here.
        public async Task<T> OnMain<T>(Func<T> fn, int timeoutMs = 5000)
        {
            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            Api.Event.EnqueueMainThreadTask(() =>
            {
                try { tcs.SetResult(fn()); }
                catch (Exception e) { tcs.SetException(e); }
            }, "agentpc");

            var done = await Task.WhenAny(tcs.Task, Task.Delay(timeoutMs));
            if (done != tcs.Task) throw new ToolException("Server main thread did not respond in time");
            return await tcs.Task;
        }
    }

    public class ToolException : Exception
    {
        public ToolException(string msg) : base(msg) { }
    }
}
