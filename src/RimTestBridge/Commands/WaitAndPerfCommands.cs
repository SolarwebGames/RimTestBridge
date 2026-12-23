using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using HarmonyLib;
using SolarWeb.RimTestBridge.Core;
using Verse;
using static SolarWeb.RimTestBridge.Core.BridgeParam;

namespace SolarWeb.RimTestBridge.Commands;

/// <summary><c>time.stepUntil</c>, <c>perf.measure</c> and <c>perf.patches</c>.</summary>
internal static class WaitAndPerfCommands
{
    public static void Register(BridgeCommandRegistry registry)
    {
        registry.RegisterAsync("time.stepUntil", "Steps ticks deterministically, running a sync query command every checkEvery ticks, until the JSON-path condition holds (or maxTicks). One request, no overshoot beyond checkEvery. Also stops on configured watch events.", ctx =>
        {
            var tm = RequireTickManager();
            string command = ctx.RequireString("command");
            JsonElement? queryParams = ctx.TryGetProperty("params", out var p) ? p : null;
            string path = ctx.GetString("path", "$")!;
            string op = ctx.GetString("op", "truthy")!;
            JsonElement? value = ctx.TryGetProperty("value", out var v) ? v : null;
            int maxTicks = ctx.RequireInt("maxTicks");
            int checkEvery = Math.Max(1, ctx.GetInt("checkEvery", 1)!.Value);
            int maxPerFrame = Math.Max(1, ctx.GetInt("maxTicksPerFrame", 250)!.Value);
            bool stopOnError = ctx.GetBool("stopOnError", false);
            bool failOnTimeout = ctx.GetBool("failOnTimeout", false);
            if (!ctx.Registry.TryGet(command, out var d) || d.IsAsync)
                throw new BridgeCommandException("INVALID_PARAM", $"'{command}' must be an existing synchronous command.");
            return new StepUntilContinuation(ctx, tm, command, queryParams, path, op, value, maxTicks, checkEvery, maxPerFrame, stopOnError, failOnTimeout);
        }, Str("command", "Sync query command run after every checkEvery ticks.", true), Obj("params", "Params for the query command."),
           Str("path", "JSON path into the query result (default $)."), Str("op", "==, !=, <, <=, >, >=, contains, exists, notExists, truthy (default), falsy."),
           Any("value", "Value to compare with."), Int("maxTicks", "Give up after this many ticks.", true), Int("checkEvery", "Ticks between checks (default 1)."),
           Int("maxTicksPerFrame", "Simulation ticks per rendered frame (default 250)."), Bool("stopOnError", "Stop when an error is logged."),
           Bool("failOnTimeout", "Return an error (CONDITION_TIMEOUT) instead of satisfied=false."));

        registry.RegisterAsync("perf.measure", "Steps N ticks and reports per-tick wall time: mean, p50, p95, p99, max (ms), plus TickManager.MeanTickTime.", ctx =>
        {
            var tm = RequireTickManager();
            int ticks = Math.Max(1, ctx.RequireInt("ticks"));
            int maxPerFrame = Math.Max(1, ctx.GetInt("maxTicksPerFrame", 60)!.Value);
            return new PerfContinuation(tm, ticks, maxPerFrame, null, null, null);
        }, Int("ticks", "Ticks to measure.", true), Int("maxTicksPerFrame", "Ticks per frame (default 60)."));

        registry.RegisterAsync("perf.patches", "Times every Harmony patch method (prefix/postfix/finalizer) while stepping N ticks and reports total and per-tick ms grouped by patch owner. owner filters by Harmony id substring.", ctx =>
        {
            var tm = RequireTickManager();
            int ticks = Math.Max(1, ctx.RequireInt("ticks"));
            int maxPerFrame = Math.Max(1, ctx.GetInt("maxTicksPerFrame", 60)!.Value);
            string? ownerFilter = ctx.GetString("owner");
            int top = Math.Max(1, ctx.GetInt("top", 40)!.Value);

            var owners = new Dictionary<MethodBase, string>();
            foreach (MethodBase original in Harmony.GetAllPatchedMethods().ToList())
            {
                var info = Harmony.GetPatchInfo(original);
                if (info == null) continue;
                foreach (var patch in info.Prefixes.Concat(info.Postfixes).Concat(info.Finalizers))
                {
                    if (patch.owner.StartsWith("com.solarweb.rimtestbridge", StringComparison.Ordinal)) continue;
                    if (ownerFilter != null && patch.owner.IndexOf(ownerFilter, StringComparison.OrdinalIgnoreCase) < 0) continue;
                    owners[patch.PatchMethod] = patch.owner;
                }
            }
            var timer = new MethodTimer("perf");
            timer.Attach(owners.Keys);

            object Report(int measured)
            {
                var rows = timer.Stats.Where(kv => kv.Value.Calls > 0).Select(kv => new
                {
                    method = MethodTimer.Describe(kv.Key),
                    owner = owners.TryGetValue(kv.Key, out var o) ? o : "?",
                    calls = kv.Value.Calls,
                    totalMs = kv.Value.InclusiveMs,
                    allocBytes = kv.Value.InclusiveBytes
                }).ToList();
                return new
                {
                    wrappedMethods = timer.WrappedCount,
                    failedToWrap = timer.FailedCount,
                    byOwner = rows.GroupBy(r => r.owner)
                        .Select(g => new { owner = g.Key, totalMs = Math.Round(g.Sum(r => r.totalMs), 3), perTickMs = Math.Round(g.Sum(r => r.totalMs) / measured, 4), allocBytesPerTick = Math.Round((double)g.Sum(r => r.allocBytes) / measured, 1), calls = g.Sum(r => r.calls) })
                        .OrderByDescending(g => g.totalMs).ToList(),
                    topMethods = rows.OrderByDescending(r => r.totalMs).Take(top)
                        .Select(r => new { r.method, r.owner, r.calls, totalMs = Math.Round(r.totalMs, 3), perTickMs = Math.Round(r.totalMs / measured, 4), allocBytesPerTick = Math.Round((double)r.allocBytes / measured, 1) }).ToList(),
                    topAllocators = rows.Where(r => r.allocBytes > 0).OrderByDescending(r => r.allocBytes).Take(top)
                        .Select(r => new { r.method, r.owner, r.calls, perTickMs = Math.Round(r.totalMs / measured, 4), allocBytesPerTick = Math.Round((double)r.allocBytes / measured, 1) }).ToList()
                };
            }
            return new PerfContinuation(tm, ticks, maxPerFrame, timer, "patches", Report);
        }, Int("ticks", "Ticks to measure.", true), Str("owner", "Only patches whose Harmony owner id contains this."),
           Int("top", "How many patch methods to list (default 40)."), Int("maxTicksPerFrame", "Ticks per frame (default 60)."));

        registry.RegisterAsync("perf.tickBreakdown", "Times every override of MapComponentTick, GameComponentTick, WorldComponentTick, ThingComp.CompTick*/Thing.Tick* while stepping N ticks. Reports self and inclusive ms per tick by type and by mod.", ctx =>
        {
            var tm = RequireTickManager();
            int ticks = Math.Max(1, ctx.RequireInt("ticks"));
            int maxPerFrame = Math.Max(1, ctx.GetInt("maxTicksPerFrame", 60)!.Value);
            int top = Math.Max(1, ctx.GetInt("top", 40)!.Value);
            string? modFilter = ctx.GetString("mod");
            var kinds = new Dictionary<MethodBase, string>();
            foreach (var (method, kind) in TickTargets())
            {
                if (method.DeclaringType?.Assembly == typeof(WaitAndPerfCommands).Assembly) continue;
                if (modFilter != null)
                {
                    var mod = ModAttribution.OfMethod(method);
                    if (mod.PackageId.IndexOf(modFilter, StringComparison.OrdinalIgnoreCase) < 0 && mod.Name.IndexOf(modFilter, StringComparison.OrdinalIgnoreCase) < 0) continue;
                }
                kinds[method] = kind;
            }
            var timer = new MethodTimer("perf");
            timer.Attach(kinds.Keys);

            object Report(int measured)
            {
                var rows = timer.Stats.Where(kv => kv.Value.Calls > 0).Select(kv =>
                {
                    var mod = ModAttribution.OfMethod(kv.Key);
                    return new
                    {
                        type = kv.Key.DeclaringType?.FullName ?? "?",
                        method = kv.Key.Name,
                        kind = kinds[kv.Key],
                        mod = mod.Name,
                        packageId = mod.PackageId,
                        calls = kv.Value.Calls,
                        selfMs = kv.Value.SelfMs,
                        inclusiveMs = kv.Value.InclusiveMs,
                        selfBytes = kv.Value.SelfBytes,
                        inclusiveBytes = kv.Value.InclusiveBytes,
                        maxMs = kv.Value.MaxInclusiveMs
                    };
                }).ToList();
                double R(double v) => Math.Round(v / measured, 4);
                double Rb(long v) => Math.Round((double)v / measured, 1);
                return new
                {
                    wrappedMethods = timer.WrappedCount,
                    failedToWrap = timer.FailedCount,
                    failures = timer.Failures,
                    note = "selfMs/selfBytes exclude time/allocations in other timed tick methods it calls (e.g. a Thing's comps); inclusiveMs/inclusiveBytes do not.",
                    byMod = rows.GroupBy(r => r.mod).Select(g => new { mod = g.Key, selfMsPerTick = R(g.Sum(r => r.selfMs)), selfBytesPerTick = Rb(g.Sum(r => r.selfBytes)), calls = g.Sum(r => r.calls) })
                        .OrderByDescending(g => g.selfMsPerTick).ToList(),
                    byKind = rows.GroupBy(r => r.kind).Select(g => new { kind = g.Key, selfMsPerTick = R(g.Sum(r => r.selfMs)), selfBytesPerTick = Rb(g.Sum(r => r.selfBytes)), calls = g.Sum(r => r.calls) })
                        .OrderByDescending(g => g.selfMsPerTick).ToList(),
                    topByMaxCall = rows.OrderByDescending(r => r.maxMs).Take(Math.Min(top, 15)).Select(r => new
                    {
                        r.type, r.method, r.kind, r.mod, r.calls, maxMsPerCall = Math.Round(r.maxMs, 4)
                    }).ToList(),
                    top = rows.OrderByDescending(r => r.selfMs).Take(top).Select(r => new
                    {
                        r.type, r.method, r.kind, r.mod, r.calls, maxMsPerCall = Math.Round(r.maxMs, 4),
                        selfMsPerTick = R(r.selfMs), inclusiveMsPerTick = R(r.inclusiveMs),
                        selfMsPerCall = r.calls > 0 ? Math.Round(r.selfMs / r.calls, 5) : 0,
                        selfBytesPerTick = Rb(r.selfBytes), inclusiveBytesPerTick = Rb(r.inclusiveBytes)
                    }).ToList(),
                    topAllocators = rows.Where(r => r.selfBytes > 0).OrderByDescending(r => r.selfBytes).Take(top).Select(r => new
                    {
                        r.type, r.method, r.kind, r.mod, r.calls,
                        selfBytesPerTick = Rb(r.selfBytes), inclusiveBytesPerTick = Rb(r.inclusiveBytes),
                        selfMsPerTick = R(r.selfMs)
                    }).ToList()
                };
            }
            return new PerfContinuation(tm, ticks, maxPerFrame, timer, "breakdown", Report);
        }, Int("ticks", "Ticks to measure.", true), Int("top", "Rows in the top list (default 40)."),
           Str("mod", "Only time methods from mods whose name or packageId contains this."), Int("maxTicksPerFrame", "Ticks per frame (default 60)."));

        registry.RegisterAsync("perf.methods", "Times declared methods on matching types while stepping N ticks, reporting self/inclusive ms and allocated bytes per tick.", ctx =>
        {
            var tm = RequireTickManager();
            int ticks = Math.Max(1, ctx.RequireInt("ticks"));
            int maxPerFrame = Math.Max(1, ctx.GetInt("maxTicksPerFrame", 60)!.Value);
            int top = Math.Max(1, ctx.GetInt("top", 50)!.Value);
            string? nsPrefix = ctx.GetString("namespacePrefix");
            bool includeProps = ctx.GetBool("includeProperties", false);

            var typeFilters = ReadStringList(ctx, "types");
            var methodFilters = ReadStringList(ctx, "methods");
            if (typeFilters.Count == 0 && string.IsNullOrEmpty(nsPrefix))
                throw new BridgeCommandException("INVALID_PARAM", "Provide at least one of 'types' or 'namespacePrefix'.");

            var targets = new List<MethodBase>();
            const BindingFlags Flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
            foreach (Type type in GenTypes.AllTypes)
            {
                if (type.Assembly == typeof(WaitAndPerfCommands).Assembly) continue;
                if (type.IsGenericTypeDefinition || type.IsInterface) continue;
                string fullName = type.FullName ?? type.Name;
                if (!string.IsNullOrEmpty(nsPrefix) && !fullName.StartsWith(nsPrefix, StringComparison.OrdinalIgnoreCase)) continue;
                if (typeFilters.Count > 0 && !typeFilters.Any(f => type.Name.Equals(f, StringComparison.OrdinalIgnoreCase) || fullName.IndexOf(f, StringComparison.OrdinalIgnoreCase) >= 0)) continue;

                MethodInfo[] declared;
                try { declared = type.GetMethods(Flags); } catch { continue; }
                foreach (var m in declared)
                {
                    if (m.IsAbstract || m.ContainsGenericParameters || m.IsGenericMethodDefinition) continue;
                    if (m.IsSpecialName && !includeProps) continue;
                    if (m.Name.StartsWith("<", StringComparison.Ordinal)) continue;
                    if (methodFilters.Count > 0 && !methodFilters.Any(f => m.Name.IndexOf(f, StringComparison.OrdinalIgnoreCase) >= 0)) continue;
                    targets.Add(m);
                }
            }

            var timer = new MethodTimer("perf");
            timer.Attach(targets);

            object Report(int measured)
            {
                var rows = timer.Stats.Where(kv => kv.Value.Calls > 0).Select(kv => new
                {
                    type = kv.Key.DeclaringType?.FullName ?? "?",
                    method = kv.Key.Name,
                    calls = kv.Value.Calls,
                    selfMs = kv.Value.SelfMs,
                    inclusiveMs = kv.Value.InclusiveMs,
                    selfBytes = kv.Value.SelfBytes,
                    inclusiveBytes = kv.Value.InclusiveBytes,
                    maxMs = kv.Value.MaxInclusiveMs
                }).ToList();
                double R(double v) => Math.Round(v / measured, 4);
                double Rb(long v) => Math.Round((double)v / measured, 1);
                return new
                {
                    wrappedMethods = timer.WrappedCount,
                    failedToWrap = timer.FailedCount,
                    failures = timer.Failures,
                    topByMaxCall = rows.OrderByDescending(r => r.maxMs).Take(top).Select(r => new
                    {
                        r.type, r.method, r.calls, maxMsPerCall = Math.Round(r.maxMs, 4),
                        meanMsPerCall = r.calls > 0 ? Math.Round(r.inclusiveMs / r.calls, 5) : 0
                    }).ToList(),
                    topByTime = rows.OrderByDescending(r => r.selfMs).Take(top).Select(r => new
                    {
                        r.type, r.method, r.calls,
                        selfMsPerTick = R(r.selfMs), inclusiveMsPerTick = R(r.inclusiveMs),
                        selfMsPerCall = r.calls > 0 ? Math.Round(r.selfMs / r.calls, 5) : 0,
                        selfBytesPerTick = Rb(r.selfBytes), inclusiveBytesPerTick = Rb(r.inclusiveBytes)
                    }).ToList(),
                    topByAlloc = rows.Where(r => r.selfBytes > 0).OrderByDescending(r => r.selfBytes).Take(top).Select(r => new
                    {
                        r.type, r.method, r.calls,
                        selfBytesPerTick = Rb(r.selfBytes), inclusiveBytesPerTick = Rb(r.inclusiveBytes),
                        selfBytesPerCall = r.calls > 0 ? Math.Round((double)r.selfBytes / r.calls, 1) : 0,
                        selfMsPerTick = R(r.selfMs)
                    }).ToList()
                };
            }
            return new PerfContinuation(tm, ticks, maxPerFrame, timer, "methods", Report);
        }, Int("ticks", "Ticks to measure.", true), Arr("types", "Type names or full-name substrings to match."),
           Str("namespacePrefix", "Namespace prefix filter."), Arr("methods", "Optional method name substrings to match."),
           Bool("includeProperties", "Include property getters/setters (default false)."),
           Int("top", "Rows per top list (default 50)."), Int("maxTicksPerFrame", "Ticks per frame (default 60)."));
    }

    private static List<string> ReadStringList(CommandContext ctx, string name)
    {
        var list = new List<string>();
        if (!ctx.TryGetProperty(name, out var el) || el.ValueKind != JsonValueKind.Array) return list;
        foreach (var item in el.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                var s = item.GetString();
                if (!string.IsNullOrWhiteSpace(s)) list.Add(s!);
            }
        }
        return list;
    }

    private static readonly (Type baseType, string[] methods, string kind)[] TickMethodSets =
    {
        (typeof(MapComponent), new[] { "MapComponentTick" }, "MapComponent"),
        (typeof(GameComponent), new[] { "GameComponentTick" }, "GameComponent"),
        (typeof(RimWorld.Planet.WorldComponent), new[] { "WorldComponentTick" }, "WorldComponent"),
        (typeof(ThingComp), new[] { "CompTick", "CompTickInterval", "CompTickRare", "CompTickLong" }, "ThingComp"),
        (typeof(Thing), new[] { "Tick", "TickInterval", "TickRare", "TickLong" }, "Thing"),
    };

    /// <summary>Every concrete override (declared on the type itself) of the vanilla tick methods.</summary>
    internal static IEnumerable<(MethodBase method, string kind)> TickTargets()
    {
        foreach (Type type in GenTypes.AllTypes)
        {
            foreach (var (baseType, methods, kind) in TickMethodSets)
            {
                if (!baseType.IsAssignableFrom(type)) continue;
                foreach (string name in methods)
                {
                    MethodInfo? m;
                    try { m = AccessTools.DeclaredMethod(type, name); } catch { continue; }
                    if (m == null || m.IsAbstract) continue;
                    yield return (m, kind);
                }
            }
        }
    }

    internal static TickManager RequireTickManager()
    {
        if (Current.ProgramState != ProgramState.Playing || Find.TickManager == null)
            throw new BridgeCommandException("NOT_PLAYING", "Game is not currently in Playing state.");
        return Find.TickManager;
    }

    private sealed class StepUntilContinuation : IFrameContinuation
    {
        private readonly CommandContext ctx;
        private readonly TickManager tm;
        private readonly string command;
        private readonly JsonElement? queryParams;
        private readonly string path;
        private readonly string op;
        private readonly JsonElement? value;
        private readonly int maxTicks;
        private readonly int checkEvery;
        private readonly int maxPerFrame;
        private readonly bool stopOnError;
        private readonly bool failOnTimeout;
        private readonly int startTick;
        private readonly long startLogSeq;
        private readonly long startWatchSeq;
        private int executed;
        private int checks;
        private bool checkedInitial;
        private JsonElement? lastObserved;

        public StepUntilContinuation(CommandContext ctx, TickManager tm, string command, JsonElement? queryParams, string path, string op,
            JsonElement? value, int maxTicks, int checkEvery, int maxPerFrame, bool stopOnError, bool failOnTimeout)
        {
            this.ctx = ctx; this.tm = tm; this.command = command; this.queryParams = queryParams; this.path = path; this.op = op;
            this.value = value; this.maxTicks = maxTicks; this.checkEvery = checkEvery; this.maxPerFrame = maxPerFrame;
            this.stopOnError = stopOnError; this.failOnTimeout = failOnTimeout;
            startTick = tm.TicksGame;
            startLogSeq = ctx.LogBuffer.LatestSeq;
            startWatchSeq = BridgeWatch.LatestSeq;
            tm.CurTimeSpeed = TimeSpeed.Paused;
        }

        private bool Check()
        {
            checks++;
            JsonElement result = ctx.InvokeCommand(command, queryParams);
            lastObserved = JsonPathPredicate.Select(result, path)?.Clone();
            return JsonPathPredicate.Evaluate(lastObserved, op, value);
        }

        public bool Step(out object? result)
        {
            if (!checkedInitial)
            {
                checkedInitial = true;
                if (Check()) { result = Finish(true, null, false); return true; }
            }

            for (int i = 0; i < maxPerFrame && executed < maxTicks; i++)
            {
                long seqBefore = ctx.LogBuffer.LatestSeq;
                tm.DoSingleTick();
                executed++;

                if (stopOnError && ctx.LogBuffer.GetCounts(seqBefore).errors > 0) { result = Finish(false, null, true); return true; }
                var watch = BridgeWatch.FirstStopEventSince(startWatchSeq);
                if (watch != null) { result = Finish(false, watch, false); return true; }
                if (executed % checkEvery == 0 && Check()) { result = Finish(true, null, false); return true; }
            }

            if (executed >= maxTicks)
            {
                bool ok = executed % checkEvery != 0 && Check();
                if (!ok && failOnTimeout)
                    throw new BridgeCommandException("CONDITION_TIMEOUT",
                        $"{command} {path} {op} {value?.GetRawText()} not met within {maxTicks} ticks (last value {lastObserved?.GetRawText() ?? "missing"}).");
                result = Finish(ok, null, false);
                return true;
            }

            result = null;
            return false;
        }

        private object Finish(bool satisfied, BridgeWatch.WatchEvent? watch, bool abortedOnError)
        {
            var counts = ctx.LogBuffer.GetCounts(startLogSeq);
            return new
            {
                satisfied,
                startTick,
                endTick = tm.TicksGame,
                ticksExecuted = executed,
                checks,
                observed = lastObserved,
                abortedOnError,
                abortedOnWatch = watch != null,
                watchEvent = watch == null ? null : new { seq = watch.Seq, tick = watch.Tick, kind = watch.Kind, detail = watch.Detail, message = watch.Message },
                errorCount = counts.errors,
                warningCount = counts.warnings
            };
        }
    }

    private sealed class PerfContinuation : ICancellableContinuation
    {
        private readonly TickManager tm;
        private readonly int ticks;
        private readonly int maxPerFrame;
        private readonly MethodTimer? timer;
        private readonly string? reportName;
        private readonly Func<int, object>? report;
        private readonly List<double> samples = new();
        private readonly List<int> sampleTicks = new();
        private readonly int startTick;
        private readonly int gen0Start;
        private readonly int gen1Start;
        private readonly int gen2Start;
        private long totalAllocBytes;

        public PerfContinuation(TickManager tm, int ticks, int maxPerFrame, MethodTimer? timer, string? reportName, Func<int, object>? report)
        {
            this.tm = tm; this.ticks = ticks; this.maxPerFrame = maxPerFrame;
            this.timer = timer; this.reportName = reportName; this.report = report;
            startTick = tm.TicksGame;
            gen0Start = GC.CollectionCount(0);
            gen1Start = GC.CollectionCount(1);
            gen2Start = GC.CollectionCount(2);
            tm.CurTimeSpeed = TimeSpeed.Paused;
        }

        public bool Step(out object? result)
        {
            try
            {
                for (int i = 0; i < maxPerFrame && samples.Count < ticks; i++)
                {
                    long b0 = GC.GetAllocatedBytesForCurrentThread();
                    int tickNo = tm.TicksGame;
                    long t0 = Stopwatch.GetTimestamp();
                    tm.DoSingleTick();
                    samples.Add((Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency);
                    sampleTicks.Add(tickNo);
                    long db = GC.GetAllocatedBytesForCurrentThread() - b0;
                    if (db > 0) totalAllocBytes += db;
                }
            }
            catch
            {
                timer?.Detach();
                throw;
            }
            if (samples.Count < ticks) { result = null; return false; }

            timer?.Detach();
            var sorted = samples.OrderBy(s => s).ToList();
            double Pct(double q) => sorted[Math.Min(sorted.Count - 1, (int)Math.Floor(q * (sorted.Count - 1)))];
            double meanMs = samples.Average();
            var summary = new Dictionary<string, object?>
            {
                ["startTick"] = startTick,
                ["endTick"] = tm.TicksGame,
                ["ticks"] = samples.Count,
                ["meanMs"] = Math.Round(meanMs, 4),
                ["effectiveTps"] = meanMs > 0 ? Math.Round(1000.0 / meanMs, 1) : 0,
                ["p50Ms"] = Math.Round(Pct(0.5), 4),
                ["p95Ms"] = Math.Round(Pct(0.95), 4),
                ["p99Ms"] = Math.Round(Pct(0.99), 4),
                ["maxMs"] = Math.Round(sorted[^1], 4),
                ["totalMs"] = Math.Round(samples.Sum(), 2),
                ["tickManagerMeanTickTimeMs"] = tm.MeanTickTime,
                ["allocatedBytesPerTick"] = Math.Round((double)totalAllocBytes / samples.Count, 1),
                ["totalAllocatedMB"] = Math.Round(totalAllocBytes / (1024.0 * 1024.0), 3),
                ["gen0Collections"] = GC.CollectionCount(0) - gen0Start,
                ["gen1Collections"] = GC.CollectionCount(1) - gen1Start,
                ["gen2Collections"] = GC.CollectionCount(2) - gen2Start,
                ["slowestTicks"] = Enumerable.Range(0, samples.Count).OrderByDescending(i => samples[i]).Take(10)
                    .Select(i => new { tick = sampleTicks[i], ms = Math.Round(samples[i], 3), mod60 = sampleTicks[i] % 60, mod250 = sampleTicks[i] % 250, mod2000 = sampleTicks[i] % 2000 }).ToList(),
            };
            if (report != null) summary[reportName!] = report(samples.Count);
            result = summary;
            return true;
        }

        public void OnCancelled() => timer?.Detach();
    }
}
