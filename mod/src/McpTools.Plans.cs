using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Server;

namespace AgentPC
{
    /// One plan running (or finished) on the server for one bot.
    class PlanRun
    {
        public long Version;
        public string Npc;               // the bot's registered name
        public string Session;           // the MCP session that started it; steps run with its rights
        public JObject Plan;
        public JObject StopWhen;
        public double MaxSeconds;
        public int MaxSteps;

        public readonly object Sync = new();
        public JObject Vars = new();
        public long? TargetId;
        public readonly Dictionary<string, JToken> Results = new();
        public JToken Last;
        public readonly LinkedList<object> Trace = new();
        public int Steps;
        public bool Paced;               // a tool call or wait ran in this loop iteration
        public string Current = "";
        public long ChatCursor;

        public readonly DateTime Started = DateTime.UtcNow;
        public DateTime? Ended;
        public string Reason, Detail;
        public string CancelReason;
        public readonly CancellationTokenSource Cts = new();
        public Task Task = Task.CompletedTask;

        public double Seconds => ((Ended ?? DateTime.UtcNow) - Started).TotalSeconds;
    }

    /// Ends a plan: Reason is the machine-readable cause, Message the detail.
    class PlanStop : Exception
    {
        public string Reason { get; }
        public PlanStop(string reason, string detail) : base(detail) { Reason = reason; }
    }

    /// plan_validate / plan_execute / plan_status / plan_update / plan_cancel: a bot runs a list of
    /// tool calls with loops, checks and stop conditions on the server, at game speed, without a
    /// round trip to the agent per step.
    public partial class McpTools
    {
        /// Tools a plan may not call: other plan tools, waits that belong to the agent, and
        /// anything that creates, removes or hands over bots.
        static readonly HashSet<string> NotInPlans = new(StringComparer.OrdinalIgnoreCase)
        {
            "plan_validate", "plan_execute", "plan_status", "plan_update", "plan_cancel", "watch_events",
            "spawn_npc", "despawn_npc", "connect_npc", "disconnect_npc", "login_npc", "logout_npc"
        };

        static readonly string[] StepKinds = { "tool", "wait", "wait_until", "repeat", "if", "set", "stop", "mark" };
        static readonly string[] Comparators = { "lt", "le", "gt", "ge", "eq", "ne" };
        const int PlanMaxNodes = 500, PlanMaxDepth = 8, PlanTraceKeep = 40;
        const int DefaultPlanSeconds = 300, DefaultPlanSteps = 5000;

        const string PlanHelp =
            "A plan is a JSON object: {steps:[...], target?, vars?, stop_when?, max_seconds?, max_steps?}.\n" +
            "Steps (exactly one kind each; 'note' is allowed anywhere as a comment):\n" +
            "- {tool:'attack', args:{target_id:'$target'}, id?, on_error?:'stop'|'continue'|'retry', retries?, report?} " +
            "calls any bot tool; 'name' is filled in. The result is stored as $last and, with id, as $<id>.\n" +
            "- {wait:seconds}  - {wait_until:<cond>, timeout?:seconds(default 30)} sets $last.met\n" +
            "- {repeat:[steps], times?, until?:<cond>, while?:<cond>} (needs at least one of the three)\n" +
            "- {if:<cond>, then:[steps], else?:[steps]}  - {set:{var:value}}  - {stop:'why'}  - {mark:'label'} (emits a plan_step event)\n" +
            "Values: '$target' (target entity id), '$last', '$<id>' or '$<var>', with a path like '$hit.targetHealth' or '$scan.nearby[0].id'.\n" +
            "Conditions: {all:[..]}, {any:[..]}, {not:c}, {target_alive:true}, {health_below:0.4} (the bot's own fraction), " +
            "{target_health_below:5}, {distance:'target'|'<player or bot name>'|'$ref', lt|le|gt|ge:n}, " +
            "{value:'$ref', eq|ne|lt|le|gt|ge:v} or {value:'$ref', exists:true}.\n" +
            "target: an entity id or a player/bot/creature name, resolved when the plan starts.\n" +
            "stop_when: {chat_from:'names', chat_contains:'words', health_below:f, target_dead:true, target_farther_than:n, condition:<cond>}; " +
            "it is checked before every step and during waits. Limits: max_seconds (default 300), max_steps (default 5000).";

        readonly object planSync = new();
        readonly Dictionary<string, PlanRun> runningPlans = new(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, PlanRun> finishedPlans = new(StringComparer.OrdinalIgnoreCase);
        long planVersions;

        void RegisterPlanTools((string name, JObject schema, bool required) nameArg)
        {
            var planArg = P("plan", "object", PlanHelp, true);

            Add("plan_validate",
                "Check a plan without running it: format, tool names and arguments, references, and that every loop can end. " +
                "Returns errors and warnings.",
                Schema(planArg),
                (s, a) => Task.FromResult<object>(DescribeCheck(ValidatePlan(a["plan"]))));

            Add("plan_execute",
                "Run a plan for a bot on the server and return at once with its version. Progress arrives as events " +
                "(plan_started, plan_step, plan_stopped with reason and a step trace) in watch_events/read_events. " +
                "One plan per bot: to replace a running plan, pass its version as replace_version. The plan stops when " +
                "your session ends or another agent takes the bot over.\n\n" + PlanHelp,
                Schema(nameArg, planArg,
                       P("replace_version", "integer", "Version of the running plan to replace (required when one is running)")),
                PlanExecute);

            Add("plan_status", "The bot's running plan (or its last one): version, steps, current step, vars, target and recent trace.",
                Schema(nameArg), (s, a) => mod.OnMain<object>(() =>
                {
                    var n = Npcs.Find(Str(a, "name"));
                    PlanRun r;
                    lock (planSync)
                        if (!runningPlans.TryGetValue(n.Name, out r)) finishedPlans.TryGetValue(n.Name, out r);
                    return r == null ? new { running = false, note = "No plan has run for this bot" } : DescribePlan(r, 15);
                }));

            Add("plan_update",
                "Change a running plan without restarting it: merge vars and/or set a new target. version must be the running one.",
                Schema(nameArg, P("version", "integer", "Version of the running plan", true),
                       P("vars", "object", "Variables to set (merged)"),
                       P("target", "string", "New target: entity id or player/bot/creature name")),
                PlanUpdate);

            Add("plan_cancel", "Stop the bot's running plan. Give version to cancel only that one.",
                Schema(nameArg, P("version", "integer", "Only cancel this version")),
                PlanCancel);
        }

        // ================= validation =================

        class PlanCheck
        {
            public readonly List<string> Errors = new(), Warnings = new();
            public readonly HashSet<string> Names = new(StringComparer.Ordinal) { "target", "last" };
            public readonly HashSet<string> Tools = new(StringComparer.OrdinalIgnoreCase);
            public int Nodes, Loops;
        }

        static object DescribeCheck(PlanCheck c) => new
        {
            ok = c.Errors.Count == 0, errors = c.Errors, warnings = c.Warnings,
            steps = c.Nodes, loops = c.Loops, tools = c.Tools.OrderBy(t => t)
        };

        PlanCheck ValidatePlan(JToken token)
        {
            var c = new PlanCheck();
            if (token is not JObject plan) { c.Errors.Add("plan must be a JSON object"); return c; }
            foreach (var p in plan.Properties())
                if (p.Name is not ("steps" or "target" or "vars" or "stop_when" or "max_seconds" or "max_steps" or "note"))
                    c.Errors.Add($"plan.{p.Name}: unknown field");

            if (plan["vars"] is JToken vars)
            {
                if (vars is JObject vo) foreach (var p in vo.Properties()) c.Names.Add(p.Name);
                else c.Errors.Add("plan.vars must be an object");
            }
            if (plan["target"] is JToken t && t.Type is not (JTokenType.Integer or JTokenType.String))
                c.Errors.Add("plan.target must be an entity id or a name");
            CheckNumber(plan, "max_seconds", "plan", 1, mod.Config.PlanMaxSeconds, c);
            CheckNumber(plan, "max_steps", "plan", 1, mod.Config.PlanMaxSteps, c);

            if (plan["steps"] is not JArray steps || steps.Count == 0) { c.Errors.Add("plan.steps must be a non-empty array"); return c; }
            CollectNames(steps, c);
            CheckBlock(steps, "steps", 1, c);
            if (plan["stop_when"] is JToken sw) CheckStopWhen(sw, c);
            if (c.Nodes > PlanMaxNodes) c.Errors.Add($"The plan has {c.Nodes} steps; at most {PlanMaxNodes} are allowed");
            return c;
        }

        /// Step ids and set variables, so references to them can be checked wherever they appear.
        static void CollectNames(JArray steps, PlanCheck c)
        {
            foreach (var st in steps.OfType<JObject>())
            {
                if (st["id"]?.Type == JTokenType.String) c.Names.Add((string)st["id"]);
                if (st["set"] is JObject set) foreach (var p in set.Properties()) c.Names.Add(p.Name);
                foreach (var key in new[] { "repeat", "then", "else" })
                    if (st[key] is JArray inner) CollectNames(inner, c);
            }
        }

        void CheckBlock(JArray steps, string path, int depth, PlanCheck c)
        {
            if (depth > PlanMaxDepth) { c.Errors.Add($"{path}: nested more than {PlanMaxDepth} deep"); return; }
            for (int i = 0; i < steps.Count; i++) CheckStep(steps[i], $"{path}[{i}]", depth, c);
        }

        void CheckStep(JToken token, string path, int depth, PlanCheck c)
        {
            c.Nodes++;
            if (token is not JObject st) { c.Errors.Add($"{path}: a step must be an object"); return; }
            var kinds = StepKinds.Where(k => st[k] != null).ToList();
            if (kinds.Count != 1)
            {
                c.Errors.Add($"{path}: needs exactly one of {string.Join(", ", StepKinds)} (found {(kinds.Count == 0 ? "none" : string.Join(", ", kinds))})");
                return;
            }
            string kind = kinds[0];
            string[] extra = kind switch
            {
                "tool" => new[] { "args", "id", "on_error", "retries", "report" },
                "wait_until" => new[] { "timeout", "id" },
                "repeat" => new[] { "times", "until", "while" },
                "if" => new[] { "then", "else" },
                _ => Array.Empty<string>()
            };
            foreach (var p in st.Properties())
                if (p.Name != kind && p.Name != "note" && !extra.Contains(p.Name))
                    c.Errors.Add($"{path}.{p.Name}: not allowed on a '{kind}' step");
            if (st["id"] != null && st["id"].Type != JTokenType.String) c.Errors.Add($"{path}.id must be a string");

            switch (kind)
            {
                case "tool": CheckToolStep(st, path, c); break;
                case "wait": CheckNumber(st, "wait", path, 0, 600, c); break;
                case "wait_until":
                    CheckCond(st["wait_until"], path + ".wait_until", c);
                    CheckNumber(st, "timeout", path, 0.1, 600, c);
                    break;
                case "repeat":
                    c.Loops++;
                    if (st["repeat"] is not JArray body || body.Count == 0) { c.Errors.Add($"{path}.repeat must be a non-empty array of steps"); break; }
                    if (st["times"] == null && st["until"] == null && st["while"] == null)
                        c.Errors.Add($"{path}: this loop can't end; give times, until or while");
                    CheckNumber(st, "times", path, 1, 1_000_000, c, integer: true);
                    if (st["until"] != null) CheckCond(st["until"], path + ".until", c);
                    if (st["while"] != null) CheckCond(st["while"], path + ".while", c);
                    if (!TakesTime(body))
                        c.Warnings.Add($"{path}: the loop has no tool call or wait, so it only re-checks its condition (20 times a second)");
                    CheckBlock(body, path + ".repeat", depth + 1, c);
                    break;
                case "if":
                    CheckCond(st["if"], path + ".if", c);
                    if (st["then"] is not JArray then) c.Errors.Add($"{path}.then must be an array of steps");
                    else CheckBlock(then, path + ".then", depth + 1, c);
                    if (st["else"] != null)
                    {
                        if (st["else"] is JArray els) CheckBlock(els, path + ".else", depth + 1, c);
                        else c.Errors.Add($"{path}.else must be an array of steps");
                    }
                    break;
                case "set":
                    if (st["set"] is not JObject set || !set.HasValues) c.Errors.Add($"{path}.set must be an object of variables");
                    else CheckRefs(set, path + ".set", c);
                    break;
                case "stop":
                case "mark":
                    if (st[kind].Type != JTokenType.String) c.Errors.Add($"{path}.{kind} must be a string");
                    break;
            }
        }

        static bool TakesTime(JArray steps) => steps.OfType<JObject>().Any(s =>
            s["tool"] != null || s["wait"] != null || s["wait_until"] != null ||
            (s["repeat"] is JArray r && TakesTime(r)) ||
            (s["then"] is JArray t && TakesTime(t)) || (s["else"] is JArray e && TakesTime(e)));

        void CheckToolStep(JObject st, string path, PlanCheck c)
        {
            string tool = st["tool"].Type == JTokenType.String ? (string)st["tool"] : null;
            var def = Definitions.OfType<JObject>().FirstOrDefault(d => string.Equals((string)d["name"], tool, StringComparison.OrdinalIgnoreCase));
            if (def == null) { c.Errors.Add($"{path}.tool: no tool called '{st["tool"]}'"); return; }
            if (NotInPlans.Contains(tool)) { c.Errors.Add($"{path}.tool: '{tool}' can't be used inside a plan"); return; }
            c.Tools.Add(tool);

            string onError = (string)st["on_error"] ?? "stop";
            if (onError is not ("stop" or "continue" or "retry")) c.Errors.Add($"{path}.on_error must be stop, continue or retry");
            CheckNumber(st, "retries", path, 1, 20, c, integer: true);
            if (st["report"] != null && st["report"].Type != JTokenType.Boolean) c.Errors.Add($"{path}.report must be true or false");

            var props = def["inputSchema"]?["properties"] as JObject ?? new JObject();
            var required = (def["inputSchema"]?["required"] as JArray)?.Select(r => (string)r).ToHashSet() ?? new HashSet<string>();
            var args = st["args"] ?? new JObject();
            if (args is not JObject ao) { c.Errors.Add($"{path}.args must be an object"); return; }
            foreach (var p in ao.Properties())
            {
                if (p.Name == "name") { c.Errors.Add($"{path}.args.name: leave it out; the plan's bot is filled in"); continue; }
                if (props[p.Name] is not JObject spec) { c.Errors.Add($"{path}.args.{p.Name}: '{tool}' has no argument called that"); continue; }
                if (IsRef(p.Value)) continue;
                string want = (string)spec["type"];
                bool fits = want switch
                {
                    "integer" => p.Value.Type == JTokenType.Integer,
                    "number" => p.Value.Type is JTokenType.Integer or JTokenType.Float,
                    "boolean" => p.Value.Type == JTokenType.Boolean,
                    "string" => p.Value.Type == JTokenType.String,
                    "object" => p.Value.Type == JTokenType.Object,
                    _ => true
                };
                if (!fits) c.Errors.Add($"{path}.args.{p.Name}: should be {want}, got {p.Value.Type.ToString().ToLowerInvariant()}");
            }
            foreach (var r in required)
                if (r != "name" && ao[r] == null) c.Errors.Add($"{path}.args.{r}: required by '{tool}'");
            CheckRefs(ao, path + ".args", c);
        }

        void CheckStopWhen(JToken token, PlanCheck c)
        {
            if (token is not JObject sw) { c.Errors.Add("plan.stop_when must be an object"); return; }
            foreach (var p in sw.Properties())
            {
                switch (p.Name)
                {
                    case "chat_from":
                    case "chat_contains":
                        if (p.Value.Type != JTokenType.String) c.Errors.Add($"stop_when.{p.Name} must be a comma-separated string");
                        break;
                    case "health_below": CheckNumber(sw, p.Name, "stop_when", 0, 1, c); break;
                    case "target_farther_than": CheckNumber(sw, p.Name, "stop_when", 0, 256, c); break;
                    case "target_dead":
                        if (p.Value.Type != JTokenType.Boolean) c.Errors.Add("stop_when.target_dead must be true or false");
                        break;
                    case "condition": CheckCond(p.Value, "stop_when.condition", c); break;
                    default: c.Errors.Add($"stop_when.{p.Name}: unknown stop condition"); break;
                }
            }
        }

        void CheckCond(JToken token, string path, PlanCheck c)
        {
            if (token is not JObject cond) { c.Errors.Add($"{path}: a condition must be an object"); return; }
            string[] kinds = { "all", "any", "not", "target_alive", "health_below", "target_health_below", "distance", "value" };
            var found = kinds.Where(k => cond[k] != null).ToList();
            if (found.Count != 1) { c.Errors.Add($"{path}: needs exactly one of {string.Join(", ", kinds)}"); return; }
            string kind = found[0];
            var allowed = kind is "distance" or "value" ? Comparators.Append("exists").Append(kind).ToHashSet() : new HashSet<string> { kind };
            foreach (var p in cond.Properties())
                if (!allowed.Contains(p.Name) && p.Name != "note") c.Errors.Add($"{path}.{p.Name}: not allowed in a '{kind}' condition");

            switch (kind)
            {
                case "all":
                case "any":
                    if (cond[kind] is not JArray list || list.Count == 0) c.Errors.Add($"{path}.{kind} must be a non-empty array of conditions");
                    else for (int i = 0; i < list.Count; i++) CheckCond(list[i], $"{path}.{kind}[{i}]", c);
                    break;
                case "not": CheckCond(cond["not"], path + ".not", c); break;
                case "target_alive":
                    if (cond[kind].Type != JTokenType.Boolean) c.Errors.Add($"{path}.target_alive must be true or false");
                    break;
                case "health_below": CheckNumber(cond, kind, path, 0, 1, c); break;
                case "target_health_below": CheckNumber(cond, kind, path, 0, 10000, c); break;
                case "distance":
                    if (cond[kind].Type is not (JTokenType.String or JTokenType.Integer)) c.Errors.Add($"{path}.distance must be 'target', a name, an id or a $reference");
                    CheckRefs(cond[kind], path + ".distance", c);
                    if (!Comparators.Any(k => cond[k] != null)) c.Errors.Add($"{path}: give lt, le, gt, ge, eq or ne");
                    foreach (var k in Comparators) if (cond[k] != null) CheckNumber(cond, k, path, double.MinValue, double.MaxValue, c);
                    if (cond["exists"] != null) c.Errors.Add($"{path}.exists: not used with distance");
                    break;
                case "value":
                    if (!IsRef(cond[kind])) c.Errors.Add($"{path}.value must be a $reference like '$hit.targetHealth'");
                    CheckRefs(cond[kind], path + ".value", c);
                    if (!Comparators.Any(k => cond[k] != null) && cond["exists"] == null) c.Errors.Add($"{path}: give eq, ne, lt, le, gt, ge or exists");
                    foreach (var k in new[] { "lt", "le", "gt", "ge" }) if (cond[k] != null) CheckNumber(cond, k, path, double.MinValue, double.MaxValue, c);
                    if (cond["exists"] != null && cond["exists"].Type != JTokenType.Boolean) c.Errors.Add($"{path}.exists must be true or false");
                    break;
            }
        }

        static bool IsRef(JToken t) => t?.Type == JTokenType.String && ((string)t).StartsWith('$') && !((string)t).StartsWith("$$");

        static string RefHead(string s)
        {
            var body = s.Substring(1);
            int cut = body.IndexOfAny(new[] { '.', '[' });
            return cut < 0 ? body : body[..cut];
        }

        static void CheckRefs(JToken token, string path, PlanCheck c)
        {
            if (IsRef(token))
            {
                var head = RefHead((string)token);
                if (!c.Names.Contains(head)) c.Errors.Add($"{path}: '{token}' names no step id or variable (known: {string.Join(", ", c.Names.OrderBy(n => n))})");
            }
            else if (token is JObject o)
                foreach (var p in o.Properties()) CheckRefs(p.Value, $"{path}.{p.Name}", c);
            else if (token is JArray arr)
                for (int i = 0; i < arr.Count; i++) CheckRefs(arr[i], $"{path}[{i}]", c);
        }

        static void CheckNumber(JObject o, string key, string path, double min, double max, PlanCheck c, bool integer = false)
        {
            var v = o[key];
            if (v == null) return;
            if (integer ? v.Type != JTokenType.Integer : v.Type is not (JTokenType.Integer or JTokenType.Float))
            { c.Errors.Add($"{path}.{key} must be {(integer ? "a whole number" : "a number")}"); return; }
            double d = (double)v;
            if (d < min || d > max) c.Errors.Add($"{path}.{key} must be between {min} and {max}");
        }

        // ================= tools =================

        async Task<object> PlanExecute(string s, JObject a)
        {
            if (!mod.Config.AllowPlans) throw new ToolException("Plans are switched off on this server (AllowPlans)");
            var check = ValidatePlan(a["plan"]);
            if (check.Errors.Count > 0)
                throw new ToolException("The plan is invalid (plan_validate shows the same):\n- " + string.Join("\n- ", check.Errors.Take(25)));
            var plan = (JObject)a["plan"].DeepClone();
            long? replace = (long?)a["replace_version"];

            var (npc, targetId, chatCursor) = await mod.OnMain(() =>
            {
                var n = Authorize(s, a);
                var self = Loaded(n);
                long? tid = plan["target"] is JToken t ? ResolvePlanTarget(self, t).EntityId : null;
                return (n.Name, tid, mod.Chat.Latest);
            });

            var run = new PlanRun
            {
                Npc = npc, Session = s, Plan = plan, TargetId = targetId, ChatCursor = chatCursor,
                StopWhen = plan["stop_when"] as JObject ?? new JObject(),
                Vars = plan["vars"] as JObject ?? new JObject(),
                MaxSeconds = (double?)plan["max_seconds"] ?? DefaultPlanSeconds,
                MaxSteps = (int?)plan["max_steps"] ?? DefaultPlanSteps
            };

            PlanRun old;
            lock (planSync)
            {
                runningPlans.TryGetValue(npc, out old);
                if (old != null && replace != old.Version)
                    throw new ToolException($"Plan v{old.Version} is running for {npc}. Pass replace_version={old.Version} to replace it, or plan_cancel it first.");
                if (old == null && replace != null)
                {
                    finishedPlans.TryGetValue(npc, out var done);
                    throw new ToolException(done == null
                        ? $"No plan is running for {npc}; leave out replace_version"
                        : $"Plan v{done.Version} already ended ({done.Reason}); nothing to replace. Leave out replace_version.");
                }
                run.Version = ++planVersions;
                runningPlans[npc] = run;
            }
            if (old != null)
            {
                old.CancelReason = $"replaced by v{run.Version}";
                old.Cts.Cancel();
                await Task.WhenAny(old.Task, Task.Delay(3000));   // let its last step finish first
            }
            run.Task = Task.Run(() => RunPlan(run));
            return new
            {
                started = true, version = run.Version, npc, target = targetId,
                maxSeconds = run.MaxSeconds, maxSteps = run.MaxSteps, warnings = check.Warnings,
                watch = $"watch_events(about='{npc}', event_types='plan_started,plan_step,plan_stopped')"
            };
        }

        async Task<object> PlanUpdate(string s, JObject a)
        {
            long version = (long?)a["version"] ?? throw new ToolException("Missing argument 'version'");
            if (a["vars"] != null && a["vars"] is not JObject) throw new ToolException("vars must be an object");
            return await mod.OnMain<object>(() =>
            {
                var n = Authorize(s, a);
                PlanRun r;
                lock (planSync) runningPlans.TryGetValue(n.Name, out r);
                if (r == null) throw new ToolException($"No plan is running for {n.Name}");
                if (r.Version != version) throw new ToolException($"The running plan is v{r.Version}, not v{version}");
                long? tid = a["target"] != null ? ResolvePlanTarget(Loaded(n), a["target"]).EntityId : null;
                lock (r.Sync)
                {
                    if (a["vars"] is JObject vars) foreach (var p in vars.Properties()) r.Vars[p.Name] = p.Value.DeepClone();
                    if (tid != null) r.TargetId = tid;
                    return new { version = r.Version, target = r.TargetId, vars = r.Vars.DeepClone() };
                }
            });
        }

        async Task<object> PlanCancel(string s, JObject a)
        {
            long? version = (long?)a["version"];
            var r = await mod.OnMain(() =>
            {
                var n = Authorize(s, a);
                lock (planSync)
                {
                    if (!runningPlans.TryGetValue(n.Name, out var run))
                    {
                        finishedPlans.TryGetValue(n.Name, out var done);
                        throw new ToolException(done == null ? $"No plan is running for {n.Name}"
                                                              : $"No plan is running; v{done.Version} ended ({done.Reason})");
                    }
                    if (version != null && run.Version != version)
                        throw new ToolException($"The running plan is v{run.Version}, not v{version}; nothing cancelled");
                    run.CancelReason = "cancelled";
                    run.Cts.Cancel();
                    return run;
                }
            });
            await Task.WhenAny(r.Task, Task.Delay(3000));
            return DescribePlan(r, 10);
        }

        /// Called at server shutdown.
        public void StopAllPlans(string reason)
        {
            lock (planSync)
                foreach (var r in runningPlans.Values) { r.CancelReason = reason; r.Cts.Cancel(); }
        }

        object DescribePlan(PlanRun r, int traceCount)
        {
            lock (r.Sync)
                return new
                {
                    running = r.Ended == null, version = r.Version, npc = r.Npc,
                    reason = r.Reason, detail = r.Detail,
                    steps = r.Steps, seconds = Math.Round(r.Seconds, 1),
                    current = r.Ended == null ? r.Current : null,
                    target = r.TargetId, vars = r.Vars.DeepClone(),
                    trace = r.Trace.Skip(Math.Max(0, r.Trace.Count - traceCount)).ToList()
                };
        }

        Entity ResolvePlanTarget(Entity self, JToken t)
        {
            if (t.Type == JTokenType.Integer) return ResolveTarget(self, new JObject { ["target_id"] = t });
            string name = (string)t;
            if (long.TryParse(name, out long id)) return ResolveTarget(self, new JObject { ["target_id"] = id });
            return NamedEntity(name) ?? ResolveTarget(self, new JObject { ["target"] = name });
        }

        /// A player or bot by exact name, anywhere loaded.
        Entity NamedEntity(string name)
        {
            var player = Api.World.AllOnlinePlayers.FirstOrDefault(p => string.Equals(p.PlayerName, name, StringComparison.OrdinalIgnoreCase));
            if (player?.Entity != null) return player.Entity;
            var npc = Npcs.All.FirstOrDefault(n => string.Equals(n.Name, name, StringComparison.OrdinalIgnoreCase));
            return npc == null ? null : Npcs.EntityOf(npc);
        }

        // ================= running =================

        async Task RunPlan(PlanRun r)
        {
            mod.Events.Add(r.Npc, "plan_started", new
            {
                version = r.Version, target = r.TargetId, maxSeconds = r.MaxSeconds, maxSteps = r.MaxSteps,
                steps = ((JArray)r.Plan["steps"]).Count
            });
            string reason = "completed", detail = null;
            try { await RunBlock(r, (JArray)r.Plan["steps"], ""); }
            catch (PlanStop stop) { reason = stop.Reason; detail = stop.Message; }
            catch (OperationCanceledException) { reason = r.CancelReason ?? "cancelled"; }
            catch (Exception e)
            {
                reason = "error"; detail = e.Message;
                mod.Api.Logger.Warning($"[AgentPC] plan v{r.Version} for {r.Npc} failed: {e}");
            }
            if (r.Cts.IsCancellationRequested && r.CancelReason != null) { reason = r.CancelReason; detail = null; }

            object trace;
            lock (r.Sync)
            {
                r.Ended = DateTime.UtcNow;
                r.Reason = reason; r.Detail = detail;
                trace = r.Trace.ToList();
            }
            lock (planSync)
            {
                if (runningPlans.TryGetValue(r.Npc, out var cur) && cur == r) runningPlans.Remove(r.Npc);
                finishedPlans[r.Npc] = r;
            }
            mod.Events.Add(r.Npc, "plan_stopped", new
            {
                version = r.Version, reason, detail, ok = reason is "completed" or "stopped",
                steps = r.Steps, seconds = Math.Round(r.Seconds, 1), trace
            });
        }

        async Task RunBlock(PlanRun r, JArray steps, string prefix)
        {
            for (int i = 0; i < steps.Count; i++)
                await RunStep(r, (JObject)steps[i], prefix + (i + 1));
        }

        async Task RunStep(PlanRun r, JObject st, string path)
        {
            r.Cts.Token.ThrowIfCancellationRequested();
            if (++r.Steps > r.MaxSteps) throw new PlanStop("step_limit", $"reached max_steps ({r.MaxSteps})");
            if (r.Seconds > r.MaxSeconds) throw new PlanStop("time_limit", $"reached max_seconds ({r.MaxSeconds})");
            await CheckStops(r);

            string kind = StepKinds.First(k => st[k] != null);
            lock (r.Sync) r.Current = $"{path} {(kind == "tool" ? (string)st["tool"] : kind)}";

            switch (kind)
            {
                case "tool": await RunTool(r, st, path); break;
                case "wait":
                    r.Paced = true;
                    await PlanWait(r, (double)st["wait"], null);
                    break;
                case "wait_until":
                {
                    r.Paced = true;
                    var cond = st["wait_until"];
                    bool met = await Eval(r, cond) || await PlanWait(r, (double?)st["timeout"] ?? 30, () => Eval(r, cond));
                    Store(r, st, new JObject { ["met"] = met });
                    Trace(r, path, "wait_until", true, met ? "met" : "timed out");
                    break;
                }
                case "repeat":
                {
                    var body = (JArray)st["repeat"];
                    long? times = (long?)st["times"];
                    for (long k = 0; times == null || k < times; k++)
                    {
                        if (st["while"] != null && !await Eval(r, st["while"])) break;
                        r.Paced = false;
                        await RunBlock(r, body, path + ".");
                        if (st["until"] != null && await Eval(r, st["until"])) break;
                        if (!r.Paced) await Task.Delay(50, r.Cts.Token);
                        if (r.Seconds > r.MaxSeconds) throw new PlanStop("time_limit", $"reached max_seconds ({r.MaxSeconds})");
                    }
                    break;
                }
                case "if":
                    if (await Eval(r, st["if"])) await RunBlock(r, (JArray)st["then"], path + ".then.");
                    else if (st["else"] is JArray els) await RunBlock(r, els, path + ".else.");
                    break;
                case "set":
                {
                    var values = ((JObject)st["set"]).Properties().Select(p => (p.Name, Resolve(r, p.Value))).ToList();
                    lock (r.Sync) foreach (var (k, v) in values) r.Vars[k] = v;
                    break;
                }
                case "stop": throw new PlanStop("stopped", (string)st["stop"]);
                case "mark":
                    lock (r.Sync)
                        mod.Events.Add(r.Npc, "plan_step", new { version = r.Version, step = path, label = (string)st["mark"], vars = r.Vars.DeepClone(), last = r.Last?.DeepClone() });
                    break;
            }
        }

        async Task RunTool(PlanRun r, JObject st, string path)
        {
            r.Paced = true;
            string tool = (string)st["tool"];
            var handler = handlers.First(h => string.Equals(h.Key, tool, StringComparison.OrdinalIgnoreCase));
            var args = (JObject)Resolve(r, st["args"] ?? new JObject());
            var def = Definitions.OfType<JObject>().First(d => (string)d["name"] == handler.Key);
            if (def["inputSchema"]?["properties"]?["name"] != null) args["name"] = r.Npc;

            string onError = (string)st["on_error"] ?? "stop";
            int attempts = onError == "retry" ? 1 + ((int?)st["retries"] ?? 3) : 1;
            JToken result = null;
            string error = null;
            for (int attempt = 0; attempt < attempts; attempt++)
            {
                r.Cts.Token.ThrowIfCancellationRequested();
                try
                {
                    var res = await handler.Value(r.Session, args);
                    result = res == null ? JValue.CreateNull() : JToken.FromObject(res);
                    error = null;
                    break;
                }
                catch (ToolException e) { error = e.Message; }
                catch (Exception e) when (e is not OperationCanceledException) { error = "Tool failed: " + e.Message; }
                if (attempt + 1 < attempts) await PlanWait(r, 0.3, null);
            }

            if (error != null)
            {
                Trace(r, path, tool, false, error);
                if (onError != "continue") throw new PlanStop("step_failed", $"step {path} ({tool}): {error}");
                result = new JObject { ["error"] = error };
            }
            else Trace(r, path, tool, true, Short(result));
            Store(r, st, result);
            if (st["report"]?.Type == JTokenType.Boolean && (bool)st["report"])
                mod.Events.Add(r.Npc, "plan_step", new { version = r.Version, step = path, tool, ok = error == null, result = result.DeepClone() });
        }

        static void Store(PlanRun r, JObject st, JToken result)
        {
            lock (r.Sync)
            {
                r.Last = result;
                if (st["id"]?.Type == JTokenType.String) r.Results[(string)st["id"]] = result;
            }
        }

        static void Trace(PlanRun r, string path, string what, bool ok, string info)
        {
            lock (r.Sync)
            {
                r.Trace.AddLast(new { step = path, what, ok, info, t = Math.Round(r.Seconds, 1) });
                while (r.Trace.Count > PlanTraceKeep) r.Trace.RemoveFirst();
            }
        }

        static string Short(JToken t)
        {
            var s = t?.ToString(Newtonsoft.Json.Formatting.None) ?? "null";
            return s.Length <= 160 ? s : s[..157] + "...";
        }

        /// Waits up to `seconds`, checking stop conditions; with `until`, returns true as soon as it holds.
        async Task<bool> PlanWait(PlanRun r, double seconds, Func<Task<bool>> until)
        {
            var deadline = DateTime.UtcNow.AddSeconds(seconds);
            while (true)
            {
                var left = deadline - DateTime.UtcNow;
                if (left <= TimeSpan.Zero) return false;
                await Task.Delay(left < TimeSpan.FromMilliseconds(250) ? left : TimeSpan.FromMilliseconds(250), r.Cts.Token);
                if (r.Seconds > r.MaxSeconds) throw new PlanStop("time_limit", $"reached max_seconds ({r.MaxSeconds})");
                await CheckStops(r);
                if (until != null && await until()) return true;
            }
        }

        /// The plan's stop_when, plus the things that always end a plan (bot dead or gone, control lost).
        async Task CheckStops(PlanRun r)
        {
            var sw = r.StopWhen;
            if (sw["chat_from"] != null || sw["chat_contains"] != null)
            {
                var from = NameSet(sw, "chat_from");
                var words = ((string)sw["chat_contains"] ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                var (items, cursor, _) = mod.Chat.Read(r.ChatCursor, 50, e =>
                    (from == null || from.Contains(e.Sender)) &&
                    (words.Length == 0 || words.Any(w => e.Text.Contains(w, StringComparison.OrdinalIgnoreCase))) &&
                    !string.Equals(e.Sender, r.Npc, StringComparison.OrdinalIgnoreCase));
                r.ChatCursor = cursor;
                if (items.Count > 0) throw new PlanStop("chat", $"{items[0].Sender}: {items[0].Text}");
            }

            var stop = await mod.OnMain<(string, string)?>(() =>
            {
                ControlledNpc n;
                try { n = Npcs.Find(r.Npc); }
                catch (ToolException) { return ("bot_gone", "the bot was despawned or logged out"); }
                if (n.Dead) return ("bot_dead", "the bot died");
                var self = Npcs.EntityOf(n);
                if (self == null) return ("bot_unloaded", "the bot is in an unloaded chunk");
                if (!self.Alive) return ("bot_dead", "the bot died");
                if (n.OwnerSession != r.Session) return ("lost_control", "the session ended or another agent took the bot over");

                if (sw["health_below"] != null && HealthFraction(self) is double f && f < (double)sw["health_below"])
                    return ("health", $"health fell to {f:0.00}");
                var target = TargetEntity(r);
                if (sw["target_dead"]?.Type == JTokenType.Boolean && (bool)sw["target_dead"] && (target == null || !target.Alive))
                    return ("target_dead", target == null ? "the target is gone" : "the target died");
                if (sw["target_farther_than"] != null && (target == null || target.Pos.DistanceTo(self.Pos) > (double)sw["target_farther_than"]))
                    return ("target_lost", target == null ? "the target is gone" : $"the target is {target.Pos.DistanceTo(self.Pos):0.0} blocks away");
                if (sw["condition"] != null && EvalOnMain(r, sw["condition"])) return ("condition", "stop_when.condition held");
                return null;
            });
            if (stop is (string reason, string detail)) throw new PlanStop(reason, detail);
        }

        Task<bool> Eval(PlanRun r, JToken cond) => mod.OnMain(() => EvalOnMain(r, cond));

        bool EvalOnMain(PlanRun r, JToken token)
        {
            var c = (JObject)token;
            if (c["all"] is JArray all) return all.All(x => EvalOnMain(r, x));
            if (c["any"] is JArray any) return any.Any(x => EvalOnMain(r, x));
            if (c["not"] != null) return !EvalOnMain(r, c["not"]);
            if (c["target_alive"] != null) return (TargetEntity(r)?.Alive ?? false) == (bool)c["target_alive"];
            if (c["health_below"] != null) return HealthFraction(Self(r)) is double f && f < (double)c["health_below"];
            if (c["target_health_below"] != null)
            {
                var hp = TargetEntity(r)?.WatchedAttributes.GetTreeAttribute("health");
                return hp != null && hp.GetFloat("currenthealth") < (double)c["target_health_below"];
            }
            if (c["distance"] != null)
            {
                var self = Self(r);
                var other = EntityFor(r, c["distance"]);
                double d = self == null || other == null ? double.PositiveInfinity : self.Pos.DistanceTo(other.Pos);
                return CompareAll(new JValue(d), c);
            }
            // value
            JToken v;
            try { v = Resolve(r, c["value"]); }
            catch (PlanStop) when (c["exists"] != null) { return !(bool)c["exists"]; }
            if (c["exists"] != null && (v != null && v.Type != JTokenType.Null) != (bool)c["exists"]) return false;
            return CompareAll(v, c);
        }

        static bool CompareAll(JToken v, JObject c)
        {
            foreach (var k in Comparators)
            {
                var want = c[k];
                if (want == null) continue;
                bool numeric = v?.Type is JTokenType.Integer or JTokenType.Float && want.Type is JTokenType.Integer or JTokenType.Float;
                bool ok = k switch
                {
                    "eq" => numeric ? (double)v == (double)want : JToken.DeepEquals(v, want),
                    "ne" => numeric ? (double)v != (double)want : !JToken.DeepEquals(v, want),
                    _ when !numeric => false,
                    "lt" => (double)v < (double)want,
                    "le" => (double)v <= (double)want,
                    "gt" => (double)v > (double)want,
                    _ => (double)v >= (double)want
                };
                if (!ok) return false;
            }
            return true;
        }

        Entity Self(PlanRun r)
        {
            try { return Npcs.EntityOf(Npcs.Find(r.Npc)); }
            catch (ToolException) { return null; }
        }

        Entity TargetEntity(PlanRun r)
        {
            long? id;
            lock (r.Sync) id = r.TargetId;
            return id == null ? null : Api.World.GetEntityById(id.Value);
        }

        Entity EntityFor(PlanRun r, JToken who)
        {
            if (who.Type == JTokenType.String && (string)who == "target") return TargetEntity(r);
            var v = IsRef(who) ? Resolve(r, who) : who;
            if (v?.Type == JTokenType.Integer) return Api.World.GetEntityById((long)v);
            return v?.Type == JTokenType.String ? NamedEntity((string)v) : null;
        }

        static double? HealthFraction(Entity e)
        {
            var hp = e?.WatchedAttributes.GetTreeAttribute("health");
            if (hp == null) return null;
            float max = hp.GetFloat("maxhealth");
            return max > 0 ? hp.GetFloat("currenthealth") / max : null;
        }

        /// Copies a value with every '$reference' string replaced by what it names ('$$' escapes a '$').
        JToken Resolve(PlanRun r, JToken t)
        {
            switch (t)
            {
                case JObject o: return new JObject(o.Properties().Select(p => new JProperty(p.Name, Resolve(r, p.Value))));
                case JArray arr: return new JArray(arr.Select(x => Resolve(r, x)));
                case JValue { Type: JTokenType.String } sv when ((string)sv).StartsWith("$$"): return new JValue(((string)sv)[1..]);
                case JValue { Type: JTokenType.String } sv when ((string)sv).StartsWith('$'): return Lookup(r, (string)sv);
                default: return t.DeepClone();
            }
        }

        static JToken Lookup(PlanRun r, string s)
        {
            string head = RefHead(s);
            string path = s.Length > head.Length + 1 ? s[(head.Length + 1)..].TrimStart('.') : null;
            JToken root;
            lock (r.Sync)
            {
                if (head == "target") root = r.TargetId == null ? JValue.CreateNull() : new JValue(r.TargetId.Value);
                else if (head == "last") root = r.Last;
                else if (r.Results.TryGetValue(head, out var res)) root = res;
                else if (r.Vars.TryGetValue(head, out var v)) root = v;
                else throw new PlanStop("step_failed", $"'{s}': nothing called '{head}' has been stored yet");
                if (root == null) throw new PlanStop("step_failed", $"'{s}': no step result yet");
                if (string.IsNullOrEmpty(path)) return root.DeepClone();
                var found = path.StartsWith('[') ? root.SelectToken("$" + path) : root.SelectToken(path);
                return found?.DeepClone() ?? throw new PlanStop("step_failed", $"'{s}': '{head}' has no '{path}'");
            }
        }
    }
}
