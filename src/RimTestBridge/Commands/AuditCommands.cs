using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml;
using RimWorld;
using SolarWeb.RimTestBridge.Core;
using UnityEngine;
using Verse;
using static SolarWeb.RimTestBridge.Core.BridgeParam;

namespace SolarWeb.RimTestBridge.Commands;

/// <summary><c>audit.load</c>: what went wrong while mods loaded, per mod. Used by <c>rimbridge check</c>.</summary>
internal static class AuditCommands
{
    private sealed record Problem(string Severity, string Category, string Message, string? Detail);

    public static void Register(BridgeCommandRegistry registry)
    {
        registry.Register("audit.load", "Per-mod load report: warnings and errors logged while the game loaded (XML patches, def parsing, exceptions), def ConfigErrors, missing textures, and Keyed translation keys missing from a mod's non-English languages. Official content is skipped unless includeOfficial.", ctx =>
        {
            var logBuffer = ctx.LogBuffer;
            var modFilter = ctx.GetStringList("mods");
            bool includeOfficial = ctx.GetBool("includeOfficial", false);
            bool includeWarnings = ctx.GetBool("includeWarnings", true);
            bool includePlayLog = ctx.GetBool("includePlayLog", false);
            int maxPerCategory = ctx.GetInt("maxPerCategory", 50)!.Value;
            var checks = ctx.GetStringList("checks");
            bool Check(string name) => checks.Count == 0 || checks.Contains(name, StringComparer.OrdinalIgnoreCase);

            var packs = ModAttribution.RunningMods
                .Where(p => includeOfficial || !p.IsOfficialMod)
                .Where(p => modFilter.Count == 0 || modFilter.Any(f => p.PackageIdPlayerFacing.Equals(f, StringComparison.OrdinalIgnoreCase) || p.Name.Equals(f, StringComparison.OrdinalIgnoreCase)))
                .ToList();
            var byMod = packs.ToDictionary(p => p.PackageIdPlayerFacing.ToLowerInvariant(), _ => new List<Problem>());
            var unattributed = new List<Problem>();

            void Add(string packageId, Problem problem)
            {
                if (problem.Severity == "warning" && !includeWarnings) return;
                if (byMod.TryGetValue(packageId.ToLowerInvariant(), out var list)) list.Add(problem);
            }

            if (Check("log"))
            {
                var entries = logBuffer.StartupProblems.AsEnumerable();
                if (includePlayLog) entries = entries.Concat(logBuffer.GetSince(0).Where(e => e.Phase == "play" && e.Level != "Message"));
                foreach (var e in entries)
                {
                    if (e.Message.StartsWith("[RimTestBridge]", StringComparison.Ordinal)) continue;
                    var mod = ModAttribution.OfLogEntry(e.Message, e.StackTrace);
                    var problem = new Problem(e.Level == "Error" ? "error" : "warning", e.Phase == "startup" ? "log.startup" : "log.play",
                        Trim(e.Message, 600), TopFrames(e.StackTrace));
                    if (byMod.ContainsKey(mod.PackageId.ToLowerInvariant())) Add(mod.PackageId, problem);
                    else if (problem.Severity == "error" && (includeOfficial || mod.PackageId == "?")) unattributed.Add(problem);
                }
            }

            if (Check("configErrors"))
            {
                foreach (Type defType in GenDefDatabase.AllDefTypesWithDatabases())
                {
                    if (GenGeneric.GetStaticPropertyOnGenericType(typeof(DefDatabase<>), defType, "AllDefs") is not IEnumerable defs) continue;
                    foreach (Def def in defs)
                    {
                        if (def.ignoreConfigErrors || def.modContentPack == null) continue;
                        string pid = def.modContentPack.PackageIdPlayerFacing;
                        if (!byMod.ContainsKey(pid.ToLowerInvariant())) continue;
                        List<string> errors;
                        try { errors = def.ConfigErrors().ToList(); }
                        catch (Exception ex) { errors = new List<string> { "ConfigErrors threw " + ex.GetType().Name + ": " + ex.Message }; }
                        foreach (string err in errors)
                            Add(pid, new Problem("error", "configErrors", $"{defType.Name} {def.defName}: {err}", null));
                    }
                }
            }

            if (Check("textures"))
            {
                foreach (ThingDef def in DefDatabase<ThingDef>.AllDefsListForReading)
                {
                    if (def.modContentPack == null || !byMod.ContainsKey(def.modContentPack.PackageIdPlayerFacing.ToLowerInvariant())) continue;
                    string pid = def.modContentPack.PackageIdPlayerFacing;
                    if (def.graphicData?.texPath is { Length: > 0 } tex && !TextureExists(tex))
                        Add(pid, new Problem("error", "textures", $"ThingDef {def.defName}: graphicData.texPath '{tex}' not found", def.graphicData.graphicClass?.Name));
                    if (def.uiIconPath is { Length: > 0 } icon && !TextureExists(icon))
                        Add(pid, new Problem("error", "textures", $"ThingDef {def.defName}: uiIconPath '{icon}' not found", null));
                }
                foreach (TerrainDef def in DefDatabase<TerrainDef>.AllDefsListForReading)
                {
                    if (def.modContentPack == null || !byMod.ContainsKey(def.modContentPack.PackageIdPlayerFacing.ToLowerInvariant())) continue;
                    if (def.texturePath is { Length: > 0 } tex && !TextureExists(tex))
                        Add(def.modContentPack.PackageIdPlayerFacing, new Problem("error", "textures", $"TerrainDef {def.defName}: texturePath '{tex}' not found", null));
                }
            }

            if (Check("translations"))
            {
                foreach (var pack in packs)
                    foreach (var problem in TranslationGaps(pack, maxPerCategory))
                        Add(pack.PackageIdPlayerFacing, problem);
            }

            var mods = packs.Select(p =>
            {
                var problems = byMod[p.PackageIdPlayerFacing.ToLowerInvariant()];
                return new
                {
                    packageId = p.PackageIdPlayerFacing,
                    name = p.Name,
                    errors = problems.Count(x => x.Severity == "error"),
                    warnings = problems.Count(x => x.Severity == "warning"),
                    byCategory = problems.GroupBy(x => x.Category).ToDictionary(g => g.Key, g => new
                    {
                        count = g.Count(),
                        items = g.Take(maxPerCategory).Select(x => new { severity = x.Severity, message = x.Message, detail = x.Detail }).ToList()
                    })
                };
            }).ToList();

            return new
            {
                startupComplete = logBuffer.StartupComplete,
                modCount = mods.Count,
                errors = mods.Sum(m => m.errors),
                warnings = mods.Sum(m => m.warnings),
                mods,
                unattributedErrors = unattributed.Take(maxPerCategory).Select(x => new { message = x.Message, detail = x.Detail }).ToList()
            };
        }, Arr("mods", "packageIds or names to audit (default: every non-official mod)."), Bool("includeOfficial", "Also audit Core and the DLCs."),
           Bool("includeWarnings", "Report warnings as well as errors (default true)."), Bool("includePlayLog", "Also include warnings/errors logged after loading finished."),
           Arr("checks", "Subset of: log, configErrors, textures, translations (default all)."), Int("maxPerCategory", "Items listed per category (default 50)."));
    }

    private static string Trim(string s, int max) => s.Length <= max ? s : s[..max] + "…";

    private static string? TopFrames(string? stack)
    {
        if (string.IsNullOrWhiteSpace(stack)) return null;
        var frames = stack.Split('\n').Select(f => f.Trim()).Where(f => f.Length > 0 && !f.StartsWith("at Verse.Log", StringComparison.Ordinal)).Take(3);
        return string.Join(" | ", frames);
    }

    /// <summary>Accepts single textures, multi-directional ones (_north/_south/_east) and folders (random/appearance graphics).</summary>
    private static bool TextureExists(string path)
    {
        if (ContentFinder<Texture2D>.Get(path, reportFailure: false) != null) return true;
        foreach (string suffix in new[] { "_north", "_south", "_east", "_west" })
            if (ContentFinder<Texture2D>.Get(path + suffix, reportFailure: false) != null) return true;
        return ContentFinder<Texture2D>.GetAllInFolder(path).Any();
    }

    private static (XmlDocument? doc, string? error) LoadXml(string file)
    {
        try
        {
            var doc = new XmlDocument();
            doc.Load(file);
            return (doc, null);
        }
        catch (Exception ex) { return (null, ex.Message); }
    }

    private static IEnumerable<Problem> TranslationGaps(ModContentPack pack, int maxListed)
    {
        // Keyed keys per language across the pack's load folders (root and versioned).
        var keysByLanguage = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (string folder in pack.foldersToLoadDescendingOrder ?? new List<string> { pack.RootDir })
        {
            string languages = Path.Combine(folder, "Languages");
            if (!Directory.Exists(languages)) continue;
            foreach (string langDir in Directory.GetDirectories(languages))
            {
                string keyed = Path.Combine(langDir, "Keyed");
                if (!Directory.Exists(keyed)) continue;
                string lang = Path.GetFileName(langDir);
                if (!keysByLanguage.TryGetValue(lang, out var set)) keysByLanguage[lang] = set = new HashSet<string>(StringComparer.Ordinal);
                foreach (string file in Directory.GetFiles(keyed, "*.xml", SearchOption.AllDirectories))
                {
                    var (doc, loadError) = LoadXml(file);
                    if (doc == null) { yield return new Problem("error", "translations", $"Unreadable Keyed file {file}: {loadError}", null); continue; }
                    foreach (XmlNode node in doc.DocumentElement?.ChildNodes ?? (IEnumerable)Array.Empty<XmlNode>())
                        if (node.NodeType == XmlNodeType.Element) set.Add(node.Name);
                }
            }
        }
        if (!keysByLanguage.TryGetValue("English", out var english)) yield break;
        foreach (var (lang, keys) in keysByLanguage)
        {
            if (lang.Equals("English", StringComparison.OrdinalIgnoreCase)) continue;
            var missing = english.Where(k => !keys.Contains(k)).OrderBy(k => k, StringComparer.Ordinal).ToList();
            if (missing.Count > 0)
                yield return new Problem("warning", "translations", $"{lang}: {missing.Count} Keyed key(s) missing", string.Join(", ", missing.Take(maxListed)));
            var extra = keys.Where(k => !english.Contains(k)).ToList();
            if (extra.Count > 0)
                yield return new Problem("warning", "translations", $"{lang}: {extra.Count} Keyed key(s) not in English (stale?)", string.Join(", ", extra.Take(maxListed)));
        }
    }
}
