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
        const int InlineMaxWaitSeconds = 50;   // stay under proxy / gateway request timeouts
        const int TaskMaxWaitSeconds = 3300;   // under the task TTL (McpHttpServer.TaskTtlMs)

        static HashSet<string> NameSet(JObject a, string key)
        {
            var list = ((string)a[key] ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            return list.Length == 0 ? null : new HashSet<string>(list, StringComparer.OrdinalIgnoreCase);
        }

        void RegisterWatchTools()
        {
            AddLong("watch_events",
                "Wait until something happens, then return it: chat lines and/or bot events (damaged, died, received...). " +
                "Returns as soon as there is at least one match, or when the wait times out. Pass the returned cursors " +
                "back as chat_after / events_after to keep watching without missing anything. " +
                $"As a plain call it waits up to {InlineMaxWaitSeconds}s; run as an MCP task it can wait up to an hour " +
                "and the task completes when something arrives.",
                Schema(P("players", "string", "Only chat from these players (comma-separated names). Default: anyone"),
                       P("chat", "boolean", "Watch chat (default true)"),
                       P("events", "boolean", "Watch bot events (default true)"),
                       P("npc", "string", "Only events for this NPC"),
                       P("event_types", "string", "Only these event types (comma-separated, e.g. damaged,died). Default: all"),
                       P("include_npc_messages", "boolean", "Include lines spoken by NPCs (default false)"),
                       P("chat_after", "integer", "Chat cursor to continue from. Default: now (only new messages)"),
                       P("events_after", "integer", "Event cursor to continue from. Default: now"),
                       P("timeout_seconds", "integer",
                         $"How long to wait (inline default and max {InlineMaxWaitSeconds}; as a task default 1800, max {TaskMaxWaitSeconds})")),
                WatchEvents);
        }

        async Task<object> WatchEvents(string session, JObject a, ToolRun run)
        {
            bool watchChat = (bool?)a["chat"] ?? true;
            bool watchEvents = (bool?)a["events"] ?? true;
            if (!watchChat && !watchEvents) throw new ToolException("Nothing to watch: chat and events are both false");

            var players = NameSet(a, "players");
            var types = NameSet(a, "event_types");
            string npc = (string)a["npc"];
            bool includeNpc = (bool?)a["include_npc_messages"] ?? false;

            int max = run.AsTask ? TaskMaxWaitSeconds : InlineMaxWaitSeconds;
            int timeout = Math.Clamp((int?)a["timeout_seconds"] ?? (run.AsTask ? 1800 : InlineMaxWaitSeconds), 0, max);
            var deadline = DateTime.UtcNow.AddSeconds(timeout);

            long chatAfter = (long?)a["chat_after"] ?? mod.Chat.Latest;
            long eventsAfter = (long?)a["events_after"] ?? mod.Events.Latest;

            var what = new List<string>();
            if (watchChat) what.Add(players == null ? "chat" : "chat from " + string.Join(", ", players));
            if (watchEvents) what.Add((npc ?? "bot") + " events");
            run.Status("Waiting for " + string.Join(" and ", what));

            Func2 chatFilter = e => (includeNpc || !e.FromNpc) && (players == null || players.Contains(e.Sender));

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
                    (read, eventsAfter) = mod.Events.Read(eventsAfter, 50, npc);
                    events = read.Where(ev => types == null || types.Contains(ev.Type)).ToList();
                }

                var left = deadline - DateTime.UtcNow;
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
