using System;
using System.Collections.Generic;
using System.Linq;

namespace AgentPC
{
    public record BotEvent(long Seq, DateTime TimeUtc, string Npc, string Type, object Data);

    /// Thread-safe ring buffer of things that happened to bots (damage, death, gifts, pickups),
    /// polled with a cursor exactly like read_chat.
    public class EventLog
    {
        readonly object sync = new();
        readonly LinkedList<BotEvent> entries = new();
        readonly int capacity;
        long seq;

        /// Fires after every Add (watch_events waits on it).
        public Signal Changed { get; } = new();
        public long Latest { get { lock (sync) return seq; } }

        public EventLog(int capacity) { this.capacity = Math.Max(50, capacity); }

        public void Add(string npc, string type, object data)
        {
            lock (sync)
            {
                entries.AddLast(new BotEvent(++seq, DateTime.UtcNow, npc, type, data));
                while (entries.Count > capacity) entries.RemoveFirst();
            }
            Changed.Fire();
        }

        public (List<BotEvent> items, long cursor) Read(long afterSeq, int limit, string npc = null)
        {
            lock (sync)
            {
                var items = entries.Where(e => e.Seq > afterSeq &&
                                               (npc == null || string.Equals(e.Npc, npc, StringComparison.OrdinalIgnoreCase)))
                                   .Take(Math.Clamp(limit, 1, 200)).ToList();
                long cursor = items.Count > 0 ? items[^1].Seq : Math.Max(afterSeq, seq);
                return (items, cursor);
            }
        }

        public BotEvent LastOfType(string npc, string type)
        {
            lock (sync)
                return entries.LastOrDefault(e => e.Type == type && string.Equals(e.Npc, npc, StringComparison.OrdinalIgnoreCase));
        }
    }
}
