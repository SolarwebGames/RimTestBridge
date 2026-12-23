using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using LudeonTK;
using RimWorld;
using RimWorld.Planet;
using SolarWeb.RimTestBridge.Core;
using Verse;
using static SolarWeb.RimTestBridge.Core.BridgeParam;

namespace SolarWeb.RimTestBridge.Commands;

internal static class DebugCommands
{
    public static void Register(BridgeCommandRegistry registry)
    {
        registry.Register("debug.listActions", "Lists DebugActions and DebugOutputs. Supports search, category, pathPrefix, and expandDepth.", ctx =>
        {
            string? search = ctx.GetString("search");
            string? category = ctx.GetString("category");
            string? pathPrefix = ctx.GetString("pathPrefix");
            int expandDepth = ctx.GetInt("expandDepth", 1)!.Value;
            int limit = ctx.GetInt("limit", 200)!.Value;
            bool includeOutputs = ctx.GetBool("includeOutputs", true);

            DebugActionNode root = BuildDebugRoot(includeOutputs);
            var results = new List<object>();

            void Traverse(DebugActionNode node, int depth)
            {
                if (results.Count >= limit) return;

                if (depth > 0)
                {
                    bool hasChildren = node.childGetter != null || node.children.Count > 0;
                    string path = node.Path;

                    bool matchesPrefix = string.IsNullOrEmpty(pathPrefix) ||
                        path.StartsWith(pathPrefix, StringComparison.OrdinalIgnoreCase);
                    bool matchesCat = string.IsNullOrEmpty(category) ||
                        string.Equals(node.category, category, StringComparison.OrdinalIgnoreCase);
                    bool matchesSearch = string.IsNullOrEmpty(search) ||
                        path.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                        (node.label?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false);

                    if (matchesPrefix && matchesCat && matchesSearch)
                    {
                        results.Add(new
                        {
                            path,
                            label = node.label,
                            category = node.category,
                            actionType = node.actionType.ToString(),
                            hasChildren,
                            visibleNow = SafeBool(() => node.VisibleNow),
                            activeNow = SafeBool(() => node.ActiveNow)
                        });
                    }
                }

                bool shouldExpand = depth < expandDepth ||
                    (!string.IsNullOrEmpty(pathPrefix) && pathPrefix.StartsWith(node.Path, StringComparison.OrdinalIgnoreCase));
                if (shouldExpand)
                {
                    try { node.TrySetupChildren(); } catch { return; }
                    foreach (var child in node.children)
                    {
                        Traverse(child, depth + 1);
                        if (results.Count >= limit) return;
                    }
                }
            }

            foreach (var tabRoot in root.children)
            {
                Traverse(tabRoot, 0);
            }
            return new { count = results.Count, actions = results };
        }, Str("search", "Substring filter on path or label."), Str("category", "DebugAction category."),
           Str("pathPrefix", "Only actions starting with this path prefix."), Int("expandDepth", "Tree expansion depth (default 1)."),
           Int("limit", "Max actions to return (default 200)."), Bool("includeOutputs", "Include DebugOutputs (default true)."));

        registry.Register("debug.invokeAction", "Invokes any RimWorld DebugAction or DebugOutput by path, including ToolMap, ToolMapForPawns, and ToolWorld.", ctx =>
        {
            string path = ctx.RequireString("path");
            DebugActionNode root = BuildDebugRoot(includeOutputs: true);
            DebugActionNode node = ResolveActionNode(root, path);

            if (node.action == null && node.pawnAction == null)
            {
                node.TrySetupChildren();
                if (node.children.Count > 0)
                {
                    return new
                    {
                        invoked = false,
                        isGroup = true,
                        path = node.Path,
                        children = node.children.Select(c => c.Path).ToList()
                    };
                }
                throw new BridgeCommandException("NOT_EXECUTABLE", $"DebugActionNode '{node.Path}' has no action delegate.");
            }

            switch (node.actionType)
            {
                case DebugActionType.Action:
                    node.action!();
                    return new { invoked = true, path = node.Path, actionType = "Action" };

                case DebugActionType.ToolMap:
                {
                    Map map = ctx.RequireMap();
                    if (Find.CurrentMap != map)
                        Current.Game.CurrentMap = map;

                    var cells = ReadTargetCells(ctx, map);
                    foreach (IntVec3 cell in cells)
                    {
                        using (ScopedMouseOverride.WithMapCell(cell))
                        {
                            node.action!();
                        }
                    }
                    return new { invoked = true, path = node.Path, actionType = "ToolMap", cellsInvoked = cells.Count };
                }

                case DebugActionType.ToolMapForPawns:
                {
                    Map map = ctx.RequireMap();
                    var pawns = ResolveTargetPawns(ctx, map);
                    if (pawns.Count == 0)
                        throw new BridgeCommandException("NO_PAWNS", "No pawns found at the specified pawnId or cell.");

                    foreach (Pawn pawn in pawns)
                        node.pawnAction!(pawn);

                    return new
                    {
                        invoked = true,
                        path = node.Path,
                        actionType = "ToolMapForPawns",
                        pawnsInvoked = pawns.Select(p => p.thingIDNumber).ToList()
                    };
                }

                case DebugActionType.ToolWorld:
                {
                    int tileId = ctx.RequireInt("tileId");
                    int layerId = ctx.GetInt("layerId", 0)!.Value;
                    var tile = new PlanetTile(tileId, layerId);
                    using (ScopedMouseOverride.WithWorldTile(tile))
                    {
                        node.action!();
                    }
                    return new { invoked = true, path = node.Path, actionType = "ToolWorld", tileId, layerId };
                }

                default:
                    throw new BridgeCommandException("UNSUPPORTED_ACTION_TYPE", $"Unsupported DebugActionType: {node.actionType}");
            }
        }, Str("path", "DebugAction path (e.g. 'Spawning/Try place near thing').", true),
           Int("x", "Target cell x (ToolMap/ToolMapForPawns)."), Int("z", "Target cell z."),
           Arr("cells", "Array of {x,z} cells (ToolMap)."), Int("pawnId", "Target pawn id (ToolMapForPawns)."),
           Int("tileId", "World tile id (ToolWorld)."), Int("layerId", "World layer id (default 0)."), MapIndex);

        registry.Register("debug.listSettings", "Lists DebugSettings, DebugViewSettings, DebugGenerationSettings, and Prefs.DevMode.", _ =>
        {
            return new
            {
                devMode = Prefs.DevMode,
                general = ReadBoolFields(typeof(DebugSettings)),
                view = ReadBoolFields(typeof(DebugViewSettings)),
                generation = ReadBoolFields(typeof(DebugGenerationSettings))
            };
        });

        registry.Register("debug.setSetting", "Sets a boolean field on DebugSettings, DebugViewSettings, DebugGenerationSettings, or Prefs.DevMode.", ctx =>
        {
            string name = ctx.RequireString("name");
            bool value = ctx.GetBool("value", true);

            if (string.Equals(name, "DevMode", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, "Prefs.DevMode", StringComparison.OrdinalIgnoreCase))
            {
                Prefs.DevMode = value;
                return new { name = "Prefs.DevMode", value = Prefs.DevMode };
            }

            string? scope = ctx.GetString("scope");
            Type[] candidateTypes = scope?.ToLowerInvariant() switch
            {
                "general" or "debugsettings" => [typeof(DebugSettings)],
                "view" or "debugviewsettings" => [typeof(DebugViewSettings)],
                "generation" or "debuggenerationsettings" => [typeof(DebugGenerationSettings)],
                _ => [typeof(DebugSettings), typeof(DebugViewSettings), typeof(DebugGenerationSettings)]
            };

            foreach (Type type in candidateTypes)
            {
                FieldInfo? field = type.GetField(name, BindingFlags.Static | BindingFlags.Public | BindingFlags.IgnoreCase);
                if (field == null || field.IsLiteral || field.FieldType != typeof(bool)) continue;

                bool previous = (bool)field.GetValue(null)!;
                field.SetValue(null, value);

                if (previous != value)
                {
                    MethodInfo? toggled = type.GetMethod(field.Name + "Toggled", BindingFlags.Static | BindingFlags.Public);
                    toggled?.Invoke(null, null);
                }

                return new { scope = type.Name, name = field.Name, previous, value };
            }

            throw new BridgeCommandException("SETTING_NOT_FOUND", $"Debug setting '{name}' not found.");
        }, Str("name", "Setting field name or 'DevMode'.", true), Bool("value", "Boolean value (default true)."),
           Str("scope", "Optional scope: general, view, or generation."));

        registry.Register("debug.listTweakValues", "Lists [TweakValue] fields matching an optional search filter.", ctx =>
        {
            string? search = ctx.GetString("search");
            int limit = ctx.GetInt("limit", 100)!.Value;
            var results = new List<object>();

            foreach (var (field, attr) in EnumerateTweakValues())
            {
                string fullName = $"{field.DeclaringType?.Name}.{field.Name}";
                if (!string.IsNullOrEmpty(search) &&
                    !fullName.Contains(search, StringComparison.OrdinalIgnoreCase) &&
                    !(attr.category?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false))
                    continue;

                results.Add(new
                {
                    name = fullName,
                    type = field.FieldType.Name,
                    category = attr.category,
                    value = field.GetValue(null)
                });
                if (results.Count >= limit) break;
            }

            return new { count = results.Count, tweakValues = results };
        }, Str("search", "Substring filter on TypeName.FieldName or category."), Int("limit", "Max results (default 100)."));

        registry.Register("debug.setTweakValue", "Sets a [TweakValue] static field by 'TypeName.FieldName' or 'FieldName'.", ctx =>
        {
            string name = ctx.RequireString("name");
            if (!ctx.TryGetProperty("value", out var rawVal))
                throw new BridgeCommandException("MISSING_PARAM", "Required parameter 'value' is missing.");

            foreach (var (field, _) in EnumerateTweakValues())
            {
                string fullName = $"{field.DeclaringType?.Name}.{field.Name}";
                if (!string.Equals(fullName, name, StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(field.Name, name, StringComparison.OrdinalIgnoreCase))
                    continue;

                object converted = ConvertJsonValue(rawVal, field.FieldType);
                object? previous = field.GetValue(null);
                field.SetValue(null, converted);
                return new { name = fullName, previous, value = field.GetValue(null) };
            }

            throw new BridgeCommandException("TWEAKVALUE_NOT_FOUND", $"TweakValue '{name}' not found.");
        }, Str("name", "'TypeName.FieldName' or 'FieldName'.", true), Any("value", "New value.", true));
    }

    private static DebugActionNode BuildDebugRoot(bool includeOutputs)
    {
        var absRoot = new DebugActionNode("Root");
        var actionsMenu = new DebugTabMenu_Actions(null, null, absRoot);
        actionsMenu.InitActions(absRoot);

        if (includeOutputs)
        {
            var outputMenu = new DebugTabMenu_Output(null, null, absRoot);
            outputMenu.InitActions(absRoot);
        }

        return absRoot;
    }

    private static DebugActionNode ResolveActionNode(DebugActionNode root, string rawPath)
    {
        string normalized = rawPath.Replace('/', '\\').Trim('\\');
        string[] segments = normalized.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
            throw new BridgeCommandException("INVALID_PARAM", "Debug action path cannot be empty.");

        // Allow callers to omit the leading "Actions\" or "Outputs\" tab prefix.
        DebugActionNode? match = WalkPath(root, segments);
        if (match != null) return match;

        foreach (var tabRoot in root.children)
        {
            match = WalkPath(tabRoot, segments);
            if (match != null) return match;
        }

        throw new BridgeCommandException("DEBUG_ACTION_NOT_FOUND", $"DebugActionNode not found for path '{rawPath}'.");
    }

    private static DebugActionNode? WalkPath(DebugActionNode start, string[] segments)
    {
        DebugActionNode current = start;
        foreach (string segment in segments)
        {
            current.TrySetupChildren();
            DebugActionNode? next = current.children.FirstOrDefault(c =>
                string.Equals(c.label, segment, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(c.LabelNow, segment, StringComparison.OrdinalIgnoreCase));

            if (next == null) return null;
            current = next;
        }
        return current;
    }

    private static List<IntVec3> ReadTargetCells(CommandContext ctx, Map map)
    {
        var cells = new List<IntVec3>();
        if (ctx.TryGetProperty("cells", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arr.EnumerateArray())
            {
                int x = item.GetProperty("x").GetInt32();
                int z = item.GetProperty("z").GetInt32();
                var c = new IntVec3(x, 0, z);
                SpawnAndMapCommands.EnsureInBounds(c, map);
                cells.Add(c);
            }
            if (cells.Count > 0) return cells;
        }

        IntVec3 single = ctx.RequireCell();
        SpawnAndMapCommands.EnsureInBounds(single, map);
        cells.Add(single);
        return cells;
    }

    private static List<Pawn> ResolveTargetPawns(CommandContext ctx, Map map)
    {
        int? pawnId = ctx.GetInt("pawnId");
        if (pawnId.HasValue)
        {
            Pawn? p = map.mapPawns.AllPawnsSpawned.FirstOrDefault(x => x.thingIDNumber == pawnId.Value);
            return p != null ? [p] : [];
        }

        IntVec3 cell = ctx.RequireCell();
        SpawnAndMapCommands.EnsureInBounds(cell, map);
        return cell.GetThingList(map).OfType<Pawn>().ToList();
    }

    private static Dictionary<string, bool> ReadBoolFields(Type type)
    {
        var dict = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (FieldInfo fi in type.GetFields(BindingFlags.Static | BindingFlags.Public))
        {
            if (fi.IsLiteral || fi.FieldType != typeof(bool)) continue;
            dict[fi.Name] = (bool)fi.GetValue(null)!;
        }
        return dict;
    }

    private static IEnumerable<(FieldInfo field, TweakValue attr)> EnumerateTweakValues()
    {
        foreach (Type type in GenTypes.AllTypes)
        {
            foreach (FieldInfo field in type.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
            {
                if (field.TryGetAttribute<TweakValue>(out var attr))
                    yield return (field, attr);
            }
        }
    }

    private static object ConvertJsonValue(JsonElement el, Type targetType)
    {
        if (targetType == typeof(bool)) return el.ValueKind == JsonValueKind.True || (el.ValueKind == JsonValueKind.String && bool.Parse(el.GetString()!));
        if (targetType == typeof(int)) return el.GetInt32();
        if (targetType == typeof(float)) return el.GetSingle();
        if (targetType == typeof(double)) return el.GetDouble();
        if (targetType == typeof(string)) return el.GetString() ?? "";
        throw new BridgeCommandException("UNSUPPORTED_TYPE", $"Cannot convert JSON value to {targetType.Name}.");
    }

    private static bool SafeBool(Func<bool> getter)
    {
        try { return getter(); } catch { return false; }
    }
}
