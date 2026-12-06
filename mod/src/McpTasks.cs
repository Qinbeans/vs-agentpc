using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace AgentPC
{
    /// Wakes every waiter when something new arrives. Take `Next` before checking for data,
    /// then await it, so an Add between the check and the await is never missed.
    public class Signal
    {
        TaskCompletionSource tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Next => Volatile.Read(ref tcs).Task;

        public void Fire() =>
            Interlocked.Exchange(ref tcs, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
    }

    /// What a long-running tool gets to know about how it runs.
    public class ToolRun
    {
        public static readonly ToolRun Inline = new();

        /// True when running as an MCP task (the client polls); false for a plain tools/call.
        public bool AsTask { get; init; }
        public CancellationToken Cancel { get; init; }
        /// Updates the task's statusMessage (no-op inline).
        public Action<string> Status { get; init; } = _ => { };
    }

    /// One task-augmented tools/call. Two dialects share it: MCP 2025-11-25 core tasks
    /// (params.task, tasks/get + tasks/result + tasks/list) and the io.modelcontextprotocol/tasks
    /// extension (per-request capability, flat CreateTaskResult, result inlined in tasks/get).
    public class McpTask
    {
        public const string RelatedTaskKey = "io.modelcontextprotocol/related-task";

        public string Id { get; init; }
        public string Session { get; init; }
        public bool Extension { get; init; }
        public DateTime Created { get; init; } = DateTime.UtcNow;
        public int TtlMs { get; init; }
        public int PollMs { get; init; }
        public CancellationTokenSource Cts { get; } = new();

        readonly object sync = new();
        readonly TaskCompletionSource done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        string status = "working", message;
        DateTime updated = DateTime.UtcNow;
        JObject result, error;

        public Task Done => done.Task;
        public bool Expired => DateTime.UtcNow - Created > TimeSpan.FromMilliseconds(TtlMs);
        public bool Terminal { get { lock (sync) return IsTerminal(status); } }

        static bool IsTerminal(string s) => s is "completed" or "failed" or "cancelled";

        public void SetMessage(string text)
        {
            lock (sync) { if (IsTerminal(status) || text == message) return; message = text; updated = DateTime.UtcNow; }
        }

        /// The tool finished. In the core dialect an isError tool result counts as "failed";
        /// the extension calls it "completed" (failed is only for JSON-RPC errors).
        public void Complete(JObject callToolResult)
        {
            lock (sync)
            {
                if (IsTerminal(status)) return;
                bool isError = (bool?)callToolResult["isError"] == true;
                status = isError && !Extension ? "failed" : "completed";
                result = callToolResult;
                updated = DateTime.UtcNow;
            }
            done.TrySetResult();
        }

        public void Fail(int code, string text)
        {
            lock (sync)
            {
                if (IsTerminal(status)) return;
                status = "failed"; message = text;
                error = new JObject { ["code"] = code, ["message"] = text };
                updated = DateTime.UtcNow;
            }
            done.TrySetResult();
        }

        /// False if the task had already finished.
        public bool CancelTask()
        {
            lock (sync)
            {
                if (IsTerminal(status)) return false;
                status = "cancelled"; message = "The task was cancelled by request.";
                updated = DateTime.UtcNow;
            }
            Cts.Cancel();
            done.TrySetResult();
            return true;
        }

        /// The Task object: core uses ttl/pollInterval, the extension ttlMs/pollIntervalMs.
        public JObject Describe(bool detailed = false)
        {
            lock (sync)
            {
                var o = new JObject { ["taskId"] = Id, ["status"] = status };
                if (message != null) o["statusMessage"] = message;
                o["createdAt"] = Created.ToString("o");
                o["lastUpdatedAt"] = updated.ToString("o");
                o[Extension ? "ttlMs" : "ttl"] = TtlMs;
                o[Extension ? "pollIntervalMs" : "pollInterval"] = PollMs;
                if (detailed && Extension)
                {
                    if (status == "completed" && result != null) o["result"] = result;
                    if (status == "failed" && error != null) o["error"] = error;
                }
                return o;
            }
        }

        /// For core tasks/result once terminal: the tool result (tagged with the task), or an error.
        public (JObject result, JObject error) Outcome()
        {
            lock (sync)
            {
                if (result != null)
                {
                    var r = (JObject)result.DeepClone();
                    var meta = r["_meta"] as JObject ?? new JObject();
                    meta[RelatedTaskKey] = new JObject { ["taskId"] = Id };
                    r["_meta"] = meta;
                    return (r, null);
                }
                return (null, error ?? new JObject { ["code"] = -32800, ["message"] = "Task was cancelled" });
            }
        }
    }

    public class TaskStore
    {
        readonly ConcurrentDictionary<string, McpTask> tasks = new();

        public McpTask Create(string session, bool extension, int ttlMs, int pollMs)
        {
            Sweep();
            // 128 random bits: task ids are bearer-like handles, so they must be unguessable.
            var t = new McpTask
            {
                Id = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant(),
                Session = session, Extension = extension, TtlMs = ttlMs, PollMs = pollMs
            };
            tasks[t.Id] = t;
            return t;
        }

        /// Only the session that created a task can see it.
        public McpTask Get(string session, string id) =>
            id != null && tasks.TryGetValue(id, out var t) && t.Session == session && !t.Expired ? t : null;

        public McpTask[] ForSession(string session) =>
            tasks.Values.Where(t => t.Session == session && !t.Expired).OrderBy(t => t.Created).ToArray();

        public int Running(string session) => tasks.Values.Count(t => t.Session == session && !t.Terminal);

        public void DropSession(string session)
        {
            foreach (var t in tasks.Values.Where(t => t.Session == session).ToList())
                if (tasks.TryRemove(t.Id, out _)) t.CancelTask();
        }

        void Sweep()
        {
            foreach (var t in tasks.Values.Where(t => t.Expired).ToList())
                if (tasks.TryRemove(t.Id, out _)) t.CancelTask();
        }
    }
}
