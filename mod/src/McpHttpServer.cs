using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace AgentPC
{
    /// Minimal MCP server over the "Streamable HTTP" transport: JSON-RPC 2.0 via POST /mcp,
    /// answered with plain application/json (no SSE stream; agents poll read_chat instead).
    public class McpHttpServer
    {
        static readonly string[] SupportedVersions = { "2025-11-25", "2025-06-18", "2025-03-26" };

        readonly AgentPCModSystem mod;
        readonly McpTools tools;
        readonly ConcurrentDictionary<string, DateTime> sessions = new();
        HttpListener listener;
        volatile bool running;

        public McpHttpServer(AgentPCModSystem mod, McpTools tools) { this.mod = mod; this.tools = tools; }

        public void Start()
        {
            var cfg = mod.Config;
            listener = new HttpListener();
            // HttpListener rejects 0.0.0.0 / :: ("The request is not supported"); its
            // spelling for "all interfaces" is the wildcard host "*".
            string host = cfg.BindAddress?.Trim() switch
            {
                null or "" or "0.0.0.0" or "::" or "[::]" or "+" => "*",
                var h => h
            };
            listener.Prefixes.Add($"http://{host}:{cfg.Port}/");
            listener.Start();
            running = true;
            _ = Task.Run(AcceptLoop);
            mod.Api.Logger.Notification($"[AgentPC] MCP endpoint listening on http://{host}:{cfg.Port}/mcp");
            if (host != "127.0.0.1" && host != "localhost" && host != "[::1]")
                mod.Api.Logger.Warning("[AgentPC] MCP endpoint is reachable from other machines over plain HTTP; " +
                                       "the auth token is sent unencrypted. Prefer 127.0.0.1 behind a TLS reverse proxy.");
        }

        public void Stop()
        {
            if (!running) return;
            running = false;
            try { listener?.Stop(); listener?.Close(); } catch { }
        }

        async Task AcceptLoop()
        {
            while (running)
            {
                HttpListenerContext ctx;
                try { ctx = await listener.GetContextAsync(); }
                catch { if (!running) return; continue; }
                _ = Task.Run(() => Handle(ctx));
            }
        }

        async Task Handle(HttpListenerContext ctx)
        {
            var req = ctx.Request;
            var res = ctx.Response;
            try
            {
                if (req.Url.AbsolutePath.TrimEnd('/') != "/mcp") { await Send(res, 404, null); return; }

                // Protect against DNS-rebinding from a browser on the same machine.
                string origin = req.Headers["Origin"];
                if (origin != null && !IsLocalOrigin(origin)) { await Send(res, 403, null); return; }

                if (req.Headers["Authorization"] != "Bearer " + mod.Config.AuthToken)
                {
                    res.AddHeader("WWW-Authenticate", "Bearer");
                    await Send(res, 401, null);
                    return;
                }

                await ExpireIdleSessions();
                string sessionId = req.Headers["Mcp-Session-Id"];

                switch (req.HttpMethod)
                {
                    case "DELETE":
                        if (sessionId != null && sessions.TryRemove(sessionId, out _))
                            await mod.OnMain(() => { mod.Npcs.ReleaseSession(sessionId); return 0; });
                        await Send(res, 200, null);
                        return;
                    case "GET":
                        await Send(res, 405, null); // no server-initiated SSE stream
                        return;
                    case "POST":
                        break;
                    default:
                        await Send(res, 405, null);
                        return;
                }

                string body;
                using (var r = new StreamReader(req.InputStream, Encoding.UTF8)) body = await r.ReadToEndAsync();

                JObject msg;
                try { msg = JObject.Parse(body); }
                catch { await Send(res, 400, Error(null, -32700, "Parse error")); return; }

                string method = (string)msg["method"];
                JToken id = msg["id"];

                // Notifications and client responses get 202 with no body.
                if (id == null || method == null) { await Send(res, 202, null); return; }

                if (method != "initialize")
                {
                    if (sessionId == null || !sessions.ContainsKey(sessionId))
                    { await Send(res, 404, Error(id, -32001, "Unknown or expired session; re-initialize")); return; }
                    sessions[sessionId] = DateTime.UtcNow;
                }

                JObject reply;
                switch (method)
                {
                    case "initialize":
                        sessionId = Guid.NewGuid().ToString("N");
                        sessions[sessionId] = DateTime.UtcNow;
                        res.AddHeader("Mcp-Session-Id", sessionId);
                        string asked = (string)msg["params"]?["protocolVersion"];
                        reply = Result(id, new JObject
                        {
                            ["protocolVersion"] = SupportedVersions.Contains(asked) ? asked : SupportedVersions[0],
                            ["capabilities"] = new JObject { ["tools"] = new JObject() },
                            ["serverInfo"] = new JObject { ["name"] = "agentpc", ["version"] = AgentPCModSystem.Version },
                            ["instructions"] =
                                "Controls NPCs in a Vintage Story world. Coordinates are absolute world " +
                                "coordinates (the in-game HUD shows them relative to spawn; list_players gives both). " +
                                "Spawn or connect_npc before controlling an NPC. move_to returns immediately; " +
                                "poll get_npc_state for status (it climbs ladders on its own when a goal is on another level). " +
                                "Poll read_chat and read_events with their cursors: read_events says who damaged the bot. " +
                                "To see: get_npc_state (nearby entities with bearing and threat), look, scan_blocks, get_block. " +
                                "To act: equip a tool or block into the right hand, then break_block / place_block / attack " +
                                "(all need the target within reach, ~4.5 blocks). Items: get_inventory, pick_up_items, " +
                                "give_item, drop_item, eat, container_*. Errors explain what to do instead; read them."
                        });
                        break;
                    case "ping":
                        reply = Result(id, new JObject());
                        break;
                    case "tools/list":
                        reply = Result(id, new JObject { ["tools"] = tools.Definitions });
                        break;
                    case "tools/call":
                        var p = (JObject)msg["params"] ?? new JObject();
                        reply = Result(id, await tools.Call(sessionId, (string)p["name"], (JObject)p["arguments"] ?? new JObject()));
                        break;
                    default:
                        reply = Error(id, -32601, "Method not found: " + method);
                        break;
                }
                await Send(res, 200, reply);
            }
            catch (Exception e)
            {
                mod.Api.Logger.Error("[AgentPC] " + e);
                try { await Send(res, 500, Error(null, -32603, "Internal error")); } catch { }
            }
        }

        DateTime lastSweep = DateTime.MinValue;

        /// Drops sessions idle longer than SessionIdleMinutes and releases their NPCs,
        /// so an agent that vanished without DELETE doesn't hold an NPC forever.
        async Task ExpireIdleSessions()
        {
            var now = DateTime.UtcNow;
            if (now - lastSweep < TimeSpan.FromMinutes(1)) return;
            lastSweep = now;
            var cutoff = now - TimeSpan.FromMinutes(Math.Max(1, mod.Config.SessionIdleMinutes));
            foreach (var kv in sessions.Where(kv => kv.Value < cutoff).ToList())
                if (sessions.TryRemove(kv.Key, out _))
                    await mod.OnMain(() => { mod.Npcs.ReleaseSession(kv.Key); return 0; });
        }

        static bool IsLocalOrigin(string origin) =>
            Uri.TryCreate(origin, UriKind.Absolute, out var u) &&
            (u.Host == "localhost" || u.Host == "127.0.0.1" || u.Host == "[::1]");

        static JObject Result(JToken id, JToken result) =>
            new() { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result };

        static JObject Error(JToken id, int code, string message) =>
            new() { ["jsonrpc"] = "2.0", ["id"] = id, ["error"] = new JObject { ["code"] = code, ["message"] = message } };

        static async Task Send(HttpListenerResponse res, int status, JObject json)
        {
            res.StatusCode = status;
            if (json != null)
            {
                byte[] bytes = Encoding.UTF8.GetBytes(json.ToString(Formatting.None));
                res.ContentType = "application/json";
                res.ContentLength64 = bytes.Length;
                await res.OutputStream.WriteAsync(bytes);
            }
            res.Close();
        }
    }
}
