using System;
using System.Collections.Generic;
using System.Linq;
using Func2 = System.Func<AgentPC.ChatEntry, bool>;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace AgentPC
{
    public partial class McpTools
    {
        /// Plain-call cap; keep it under every proxy/gateway request timeout in front of the server.
        int InlineMaxWait => Math.Clamp(mod.Config.WatchMaxSeconds, 1, TaskMaxWaitSeconds);

        const int TaskMaxWaitSeconds = 3300;   // under the task TTL (McpHttpServer.TaskTtlMs)

        static HashSet<string> NameSet(JObject a, string key)
        {
            var list = ((string)a[key] ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            return list.Length == 0 ? null : new HashSet<string>(list, StringComparer.OrdinalIgnoreCase);
        }

        /// For health_below: a damaged event whose healthFraction is under the threshold.
        static bool BelowHealth(BotEvent ev, double threshold)
        {
            if (ev.Type != "damaged" || ev.Data == null) return false;
            var f = Newtonsoft.Json.Linq.JObject.FromObject(ev.Data)["healthFraction"];
            return f != null && f.Type != Newtonsoft.Json.Linq.JTokenType.Null && (double)f < threshold;
        }

        /// Starvation ticks arrive every few seconds and drown out real damage.
        static bool IsHungerDamage(BotEvent ev) =>
            ev.Type == "damaged" && ev.Data != null &&
            (string)JObject.FromObject(ev.Data)["damageType"] == nameof(Vintagestory.API.Common.EnumDamageType.Hunger);

        void RegisterWatchTools()
        {
            AddLong("watch_events",
                "Wait until something happens, then return it: chat lines and/or events. Event types: 'damaged' and 'died' " +
                "(bots and players; player events have player=true), 'threatened' (a creature started attacking or chasing " +
                "a player or bot; reported again only if it comes closer), 'received' (a player gave a bot items), and " +
                "'plan_started' / 'plan_step' / 'plan_stopped' for plans (see plan_execute). Hunger damage is left out unless include_hunger. " +
                "Subscribe narrowly with players / chat_contains for chat and about / event_types / health_below for events. " +
                "Returns as soon as there is at least one match, or when the wait times out. Pass the returned cursors " +
                "back as chat_after / events_after to keep watching without missing anything. " +
                $"As a plain call it waits up to {InlineMaxWait}s; run as an MCP task it can wait up to an hour " +
                "and the task completes when something arrives.",
                Schema(P("players", "string", "Only chat from these players (comma-separated names). Default: anyone"),
                       P("chat", "boolean", "Watch chat (default true)"),
                       P("events", "boolean", "Watch bot events (default true)"),
                       P("chat_contains", "string", "Only chat containing one of these words (comma-separated, case-insensitive)"),
                       P("about", "string", "Only events about these bots or players (comma-separated names). Default: everyone"),
                       P("npc", "string", "Same as about, for one NPC (kept for compatibility)"),
                       P("health_below", "number", "Only 'damaged' events that left the victim below this fraction of max health (0-1). Bots report it too"),
                       P("event_types", "string", "Only these event types (comma-separated, e.g. damaged,died). Default: all"),
                       P("include_npc_messages", "boolean", "Include lines spoken by NPCs (default false)"),
                       P("include_hunger", "boolean", "Include 'damaged' events from starving (default false)"),
                       P("chat_after", "integer", "Chat cursor to continue from. Default: now (only new messages)"),
                       P("events_after", "integer", "Event cursor to continue from. Default: now"),
                       P("timeout_seconds", "integer",
                         $"How long to wait (inline default and max {InlineMaxWait}; as a task default 1800, max {TaskMaxWaitSeconds})")),
                WatchEvents);
        }

        async Task<object> WatchEvents(string session, JObject a, ToolRun run)
        {
            bool watchChat = (bool?)a["chat"] ?? true;
            bool watchEvents = (bool?)a["events"] ?? true;
            if (!watchChat && !watchEvents) throw new ToolException("Nothing to watch: chat and events are both false");

            var players = NameSet(a, "players");
            var types = NameSet(a, "event_types");
            var about = NameSet(a, "about") ?? NameSet(a, "npc");
            var words = ((string)a["chat_contains"] ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            double? healthBelow = (double?)a["health_below"];
            bool includeNpc = (bool?)a["include_npc_messages"] ?? false;
            bool includeHunger = (bool?)a["include_hunger"] ?? false;

            int max = run.AsTask ? TaskMaxWaitSeconds : InlineMaxWait;
            int timeout = Math.Clamp((int?)a["timeout_seconds"] ?? (run.AsTask ? 1800 : InlineMaxWait), 0, max);
            var deadline = DateTime.UtcNow.AddSeconds(timeout);

            long chatAfter = (long?)a["chat_after"] ?? mod.Chat.Latest;
            long eventsAfter = (long?)a["events_after"] ?? mod.Events.Latest;

            var what = new List<string>();
            if (watchChat) what.Add(players == null ? "chat" : "chat from " + string.Join(", ", players));
            if (watchEvents) what.Add(about == null ? "events" : "events about " + string.Join(", ", about));
            run.Status("Waiting for " + string.Join(" and ", what));

            Func2 chatFilter = e => (includeNpc || !e.FromNpc) && (players == null || players.Contains(e.Sender)) &&
                                    (words.Length == 0 || words.Any(w => e.Text.Contains(w, StringComparison.OrdinalIgnoreCase)));

            while (true)
            {
                // Take the wake-up handles before reading, so nothing added in between is missed.
                var chatWake = mod.Chat.Changed.Next;
                var eventWake = mod.Events.Changed.Next;

                List<ChatEntry> messages = new();
                bool truncated = false;
                if (watchChat)
                {
                    (messages, chatAfter, truncated) = mod.Chat.Read(chatAfter, 50, chatFilter);
                }

                List<BotEvent> events = new();
                if (watchEvents)
                {
                    List<BotEvent> read;
                    (read, eventsAfter) = mod.Events.Read(eventsAfter, 200);
                    events = read.Where(ev => (about == null || about.Contains(ev.Npc)) &&
                                              (types == null || types.Contains(ev.Type)) &&
                                              (includeHunger || !IsHungerDamage(ev)) &&
                                              (healthBelow == null || BelowHealth(ev, healthBelow.Value))).ToList();
                }

                bool moreEvents = watchEvents && eventsAfter < mod.Events.Latest && events.Count == 0 && messages.Count == 0;
                var left = deadline - DateTime.UtcNow;
                if (moreEvents && left > TimeSpan.Zero) continue; // a full page didn't match; read on
                if (messages.Count > 0 || events.Count > 0 || left <= TimeSpan.Zero)
                {
                    return new
                    {
                        timedOut = messages.Count == 0 && events.Count == 0,
                        chat_after = chatAfter,
                        events_after = eventsAfter,
                        truncated,
                        messages = messages.Select(m => new
                        {
                            seq = m.Seq, time = m.TimeUtc.ToString("o"), from = m.Sender, fromNpc = m.FromNpc, text = m.Text
                        }),
                        events = events.Select(ev => new
                        {
                            seq = ev.Seq, time = ev.TimeUtc.ToString("o"), npc = ev.Npc, type = ev.Type, data = ev.Data
                        })
                    };
                }

                var wakes = new List<Task> { Task.Delay(left, run.Cancel) };
                if (watchChat) wakes.Add(chatWake);
                if (watchEvents) wakes.Add(eventWake);
                await Task.WhenAny(wakes);
                run.Cancel.ThrowIfCancellationRequested();
            }
        }
    }
}
