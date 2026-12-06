using System;
using System.Collections.Generic;
using System.Linq;
using Func2 = System.Func<AgentPC.ChatEntry, bool>;
using System.Text.RegularExpressions;
using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;
using Vintagestory.API.Server;

namespace AgentPC
{
    public record ChatEntry(long Seq, DateTime TimeUtc, string Sender, string SenderUid,
                            int Channel, string Text, bool FromNpc, double X, double Y, double Z);

    /// Thread-safe ring buffer of chat lines with monotonically increasing sequence
    /// numbers, so agents can poll with "give me everything after seq N".
    public class ChatLog
    {
        static readonly Regex Tags = new("<[^>]+>", RegexOptions.Compiled);

        readonly object sync = new();
        readonly LinkedList<ChatEntry> entries = new();
        readonly int capacity;
        long seq;

        /// Fires after every Add (watch_events waits on it).
        public Signal Changed { get; } = new();
        public long Latest { get { lock (sync) return seq; } }

        public ChatLog(int capacity) { this.capacity = Math.Max(50, capacity); }

        public void OnPlayerChat(IServerPlayer byPlayer, int channelId, ref string message,
                                 ref string data, BoolRef consumed)
        {
            // By the time this fires the line is usually formatted as "<strong>Name:</strong> text".
            string text = Tags.Replace(message ?? "", "").Trim();
            string prefix = byPlayer.PlayerName + ":";
            if (text.StartsWith(prefix)) text = text.Substring(prefix.Length).Trim();

            var p = byPlayer.Entity?.Pos;
            Add(byPlayer.PlayerName, byPlayer.PlayerUID, channelId, text, false,
                p?.X ?? 0, p?.Y ?? 0, p?.Z ?? 0);
        }

        public void Add(string sender, string uid, int channel, string text, bool fromNpc,
                        double x, double y, double z)
        {
            lock (sync)
            {
                entries.AddLast(new ChatEntry(++seq, DateTime.UtcNow, sender, uid, channel, text, fromNpc, x, y, z));
                while (entries.Count > capacity) entries.RemoveFirst();
            }
            Changed.Fire();
        }

        public (List<ChatEntry> items, long cursor, bool truncated) Read(long afterSeq, int limit,
            Func2 filter = null)
        {
            lock (sync)
            {
                bool truncated = entries.First != null && entries.First.Value.Seq > afterSeq + 1 && afterSeq > 0;
                var items = entries.Where(e => e.Seq > afterSeq && (filter == null || filter(e)))
                                   .Take(Math.Clamp(limit, 1, 200)).ToList();
                long cursor = items.Count > 0 ? items[^1].Seq : Math.Max(afterSeq, seq);
                return (items, cursor, truncated);
            }
        }
    }
}
