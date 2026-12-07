using System;
using System.Collections.Generic;
using System.Linq;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Server;
using Vintagestory.GameContent;

namespace AgentPC
{
    /// Puts what happens to players into the EventLog, next to the bots' own events, so agents
    /// can watch over them: "damaged" and "died" for players, and "threatened" (a creature started
    /// attacking or chasing someone) for players and bots. Player events carry player=true.
    public class PlayerWatch
    {
        const double ThreatRadius = 24;

        readonly AgentPCModSystem mod;
        readonly Dictionary<string, (EntityBehaviorHealth health, OnDamagedDelegate hook)> hooks = new();
        // (attacker id, target id) -> distance and time of the last report. A creature that keeps
        // circling flips between chasing and not; it's reported again only when it comes at least
        // ReportCloser blocks closer, or after it has left the target alone for ForgetMs.
        readonly Dictionary<(long, long), (double dist, long lastSeenMs)> reported = new();
        const double ReportCloser = 4;
        const long ForgetMs = 60_000;

        public PlayerWatch(AgentPCModSystem mod) { this.mod = mod; }

        ICoreServerAPI Api => mod.Api;

        public void Register()
        {
            Api.Event.PlayerNowPlaying += Hook;
            Api.Event.PlayerRespawn += Hook;
            Api.Event.PlayerDisconnect += Unhook;
            Api.Event.PlayerDeath += OnPlayerDeath;
            Api.Event.RegisterGameTickListener(ScanThreats, 500);
        }

        void Hook(IServerPlayer player)
        {
            Unhook(player);
            var health = player.Entity?.GetBehavior<EntityBehaviorHealth>();
            if (health == null) return;
            var entity = player.Entity;
            OnDamagedDelegate hook = (damage, src) =>
            {
                if (src.Type == EnumDamageType.Heal || damage <= 0 || !entity.Alive) return damage;
                var by = src.GetCauseEntity() ?? src.SourceEntity;
                float after = Math.Max(0, health.Health - damage);
                mod.Events.Add(player.PlayerName, "damaged", new
                {
                    player = true,
                    amount = Math.Round(damage, 2),
                    damageType = src.Type.ToString(),
                    source = src.Source.ToString(),
                    by = by == null ? null : Perception.Describe(by, entity),
                    healthAfter = Math.Round(after, 2),
                    healthFraction = health.MaxHealth > 0 ? Math.Round(after / health.MaxHealth, 2) : (double?)null
                });
                return damage;
            };
            health.onDamaged += hook;
            hooks[player.PlayerUID] = (health, hook);
        }

        void Unhook(IServerPlayer player)
        {
            if (hooks.Remove(player.PlayerUID, out var h)) h.health.onDamaged -= h.hook;
        }

        void OnPlayerDeath(IServerPlayer player, DamageSource src)
        {
            var by = src?.GetCauseEntity() ?? src?.SourceEntity;
            var p = player.Entity?.Pos;
            mod.Events.Add(player.PlayerName, "died", new
            {
                player = true,
                damageType = src?.Type.ToString(),
                source = src?.Source.ToString(),
                by = by == null || player.Entity == null ? null : Perception.Describe(by, player.Entity),
                pos = p == null ? null : new { x = Math.Round(p.X, 1), y = Math.Round(p.Y, 1), z = Math.Round(p.Z, 1) }
            });
        }

        /// Reports each creature once when it starts attacking or chasing a player or bot.
        void ScanThreats(float dt)
        {
            var targets = new List<(string name, Entity entity, bool player)>();
            foreach (var p in Api.World.AllOnlinePlayers.OfType<IServerPlayer>())
                if (p.Entity?.Alive == true) targets.Add((p.PlayerName, p.Entity, true));
            foreach (var n in mod.Npcs.All)
                if (mod.Npcs.EntityOf(n) is { Alive: true } e) targets.Add((n.Name, e, false));

            long nowMs = Api.World.ElapsedMilliseconds;
            foreach (var (name, target, isPlayer) in targets)
            {
                var near = Api.World.GetEntitiesAround(target.Pos.XYZ, (float)ThreatRadius, (float)ThreatRadius,
                                                       e => e.Alive && e.EntityId != target.EntityId && e is not EntityPlayer);
                foreach (var e in near)
                {
                    var threat = Perception.ThreatOf(e, target);
                    if (threat == null || !threat.targetingMe) continue;
                    if (!threat.activity.StartsWith("attacking") && !threat.activity.StartsWith("chasing")) continue;
                    var key = (e.EntityId, target.EntityId);
                    double dist = e.Pos.DistanceTo(target.Pos);
                    if (reported.TryGetValue(key, out var last) && nowMs - last.lastSeenMs < ForgetMs && dist > last.dist - ReportCloser)
                    {
                        reported[key] = (last.dist, nowMs);
                        continue;
                    }
                    reported[key] = (dist, nowMs);
                    mod.Events.Add(name, "threatened", new
                    {
                        player = isPlayer,
                        activity = threat.activity,
                        by = Perception.Describe(e, target)
                    });
                }
            }
            foreach (var key in reported.Where(kv => nowMs - kv.Value.lastSeenMs >= ForgetMs).Select(kv => kv.Key).ToList())
                reported.Remove(key);
        }
    }
}
