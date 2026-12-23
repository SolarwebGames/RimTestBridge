using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using SolarWeb.RimTestBridge.Core;
using static SolarWeb.RimTestBridge.Core.BridgeParam;

namespace SolarWeb.RimTestBridge.Commands;

/// <summary><c>harmony.*</c>: who patches what, and where mods' patches overlap.</summary>
internal static class HarmonyCommands
{
    private const string BridgeOwnerPrefix = "com.solarweb.rimtestbridge";

    public static void Register(BridgeCommandRegistry registry)
    {
        registry.Register("harmony.patches", "Lists Harmony patches: on methods of a type (type, optional method name), or every method patched by an owner (owner = Harmony id substring). Each patch shows kind, owner, mod, priority, before/after and the patch method.", ctx =>
        {
            string? typeName = ctx.GetString("type");
            string? methodName = ctx.GetString("method");
            string? owner = ctx.GetString("owner");
            if (typeName == null && owner == null)
                throw new BridgeCommandException("MISSING_PARAM", "Pass type (and optionally method) or owner.");
            Type? type = null;
            if (typeName != null)
                type = AccessTools.TypeByName(typeName) ?? throw new BridgeCommandException("UNKNOWN_TYPE", $"Type '{typeName}' not found.");
            int limit = ctx.GetInt("limit", 200)!.Value;

            var methods = Harmony.GetAllPatchedMethods()
                .Where(m => type == null || m.DeclaringType == type)
                .Where(m => methodName == null || m.Name.Equals(methodName, StringComparison.OrdinalIgnoreCase))
                .Select(m => (method: m, info: Harmony.GetPatchInfo(m)))
                .Where(x => x.info != null && (owner == null || x.info.Owners.Any(o => o.IndexOf(owner, StringComparison.OrdinalIgnoreCase) >= 0)))
                .OrderBy(x => MethodTimer.Describe(x.method))
                .Take(limit)
                .Select(x => new
                {
                    method = Signature(x.method),
                    declaringMod = ModAttribution.OfMethod(x.method).Name,
                    patches = AllPatches(x.info!).Where(p => owner == null || p.patch.owner.IndexOf(owner, StringComparison.OrdinalIgnoreCase) >= 0)
                        .Select(p => Describe(p.kind, p.patch)).ToList()
                }).ToList();
            return new { count = methods.Count, methods };
        }, Str("type", "Full or short type name, e.g. Verse.Pawn or RimWorld.Building_Door."), Str("method", "Method name (all overloads)."),
           Str("owner", "Harmony id substring (lists every method that owner patches)."), Int("limit", "Max methods (default 200)."));

        registry.Register("harmony.conflicts", "Methods patched by more than one Harmony owner, with risk flags: bool prefixes that can skip the original (and so other mods' prefixes and the original), several transpilers on one method, and the owners' relative priorities. owner limits to methods that owner also patches.", ctx =>
        {
            string? owner = ctx.GetString("owner");
            bool includeBridge = ctx.GetBool("includeBridge", false);
            int limit = ctx.GetInt("limit", 200)!.Value;
            var rows = new List<(int rank, string method, object row)>();
            foreach (MethodBase m in Harmony.GetAllPatchedMethods())
            {
                var info = Harmony.GetPatchInfo(m);
                if (info == null) continue;
                var patches = AllPatches(info).Where(p => includeBridge || !p.patch.owner.StartsWith(BridgeOwnerPrefix, StringComparison.Ordinal)).ToList();
                var owners = patches.Select(p => p.patch.owner).Distinct().ToList();
                if (owners.Count < 2) continue;
                if (owner != null && !owners.Any(o => o.IndexOf(owner, StringComparison.OrdinalIgnoreCase) >= 0)) continue;

                var flags = new List<string>();
                var skipping = patches.Where(p => p.kind == "prefix" && p.patch.PatchMethod.ReturnType == typeof(bool)).Select(p => p.patch.owner).Distinct().ToList();
                if (skipping.Count > 0) flags.Add($"bool prefix can skip the original: {string.Join(", ", skipping)}");
                var transpilers = patches.Where(p => p.kind == "transpiler").Select(p => p.patch.owner).Distinct().ToList();
                if (transpilers.Count > 1) flags.Add($"{transpilers.Count} owners transpile this method: {string.Join(", ", transpilers)}");
                if (transpilers.Count > 0 && skipping.Count > 0) flags.Add("a skipping prefix also bypasses the transpiled body");

                string risk = flags.Count == 0 ? "low" : skipping.Count > 0 || transpilers.Count > 1 ? "high" : "medium";
                string sig = Signature(m);
                rows.Add((risk == "high" ? 0 : risk == "medium" ? 1 : 2, sig, new
                {
                    method = sig,
                    owners,
                    risk,
                    flags,
                    patches = patches.Select(p => Describe(p.kind, p.patch)).ToList()
                }));
            }
            var sorted = rows.OrderBy(r => r.rank).ThenBy(r => r.method, StringComparer.Ordinal).Take(limit).Select(r => r.row).ToList();
            return new { count = rows.Count, listed = sorted.Count, conflicts = sorted };
        }, Str("owner", "Only methods this owner (Harmony id substring) patches."), Bool("includeBridge", "Include RimTestBridge's own patches."),
           Int("limit", "Max methods (default 200)."));

        registry.Register("harmony.owners", "Every Harmony owner with how many methods it patches, by patch kind, and the mod it belongs to.", _ =>
        {
            var counts = new Dictionary<string, (int methods, Dictionary<string, int> kinds, string mod)>();
            foreach (MethodBase m in Harmony.GetAllPatchedMethods())
            {
                var info = Harmony.GetPatchInfo(m);
                if (info == null) continue;
                foreach (var group in AllPatches(info).GroupBy(p => p.patch.owner))
                {
                    if (!counts.TryGetValue(group.Key, out var c))
                        c = (0, new Dictionary<string, int>(), ModAttribution.OfMethod(group.First().patch.PatchMethod).Name);
                    c.methods++;
                    foreach (var p in group) c.kinds[p.kind] = c.kinds.GetValueOrDefault(p.kind) + 1;
                    counts[group.Key] = c;
                }
            }
            var owners = counts.OrderByDescending(kv => kv.Value.methods)
                .Select(kv => new { owner = kv.Key, mod = kv.Value.mod, methods = kv.Value.methods, byKind = kv.Value.kinds }).ToList();
            return new { count = owners.Count, owners };
        });
    }

    private static IEnumerable<(string kind, Patch patch)> AllPatches(HarmonyLib.Patches info) =>
        info.Prefixes.Select(p => ("prefix", p))
            .Concat(info.Postfixes.Select(p => ("postfix", p)))
            .Concat(info.Transpilers.Select(p => ("transpiler", p)))
            .Concat(info.Finalizers.Select(p => ("finalizer", p)));

    private static object Describe(string kind, Patch p) => new
    {
        kind,
        owner = p.owner,
        mod = ModAttribution.OfMethod(p.PatchMethod).Name,
        priority = p.priority,
        before = p.before is { Length: > 0 } ? p.before : null,
        after = p.after is { Length: > 0 } ? p.after : null,
        patchMethod = MethodTimer.Describe(p.PatchMethod),
        canSkipOriginal = kind == "prefix" && p.PatchMethod.ReturnType == typeof(bool)
    };

    private static string Signature(MethodBase m) =>
        $"{MethodTimer.Describe(m)}({string.Join(", ", m.GetParameters().Select(p => p.ParameterType.Name))})";
}
