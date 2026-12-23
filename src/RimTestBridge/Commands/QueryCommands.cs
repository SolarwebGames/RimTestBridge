using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using RimWorld;
using SolarWeb.RimTestBridge.Core;
using Verse;
using static SolarWeb.RimTestBridge.Core.BridgeParam;

namespace SolarWeb.RimTestBridge.Commands;

internal static class QueryCommands
{
    public static void Register(BridgeCommandRegistry registry)
    {
        registry.Register("query.maps", "Lists all loaded maps.", _ =>
        {
            if (Current.ProgramState != ProgramState.Playing || Find.Maps == null)
                return new { count = 0, maps = Array.Empty<object>() };

            var maps = Find.Maps.Select((m, idx) => new
            {
                index = idx,
                uniqueId = m.uniqueID,
                isCurrentMap = m == Find.CurrentMap,
                isPlayerHome = m.IsPlayerHome,
                size = new { x = m.Size.x, z = m.Size.z },
                biome = m.Biome?.defName,
                tile = m.Tile.tileId,
                pawnCount = m.mapPawns.AllPawnsSpawnedCount
            }).ToList();

            return new { count = maps.Count, maps };
        });

        registry.Register("query.cell", "Inspects terrain, roof, temperature, room, and things at (x, z).", ctx =>
        {
            Map map = ctx.RequireMap();
            IntVec3 cell = ctx.RequireCell();
            SpawnAndMapCommands.EnsureInBounds(cell, map);
            bool includeLoadId = ctx.GetBool("includeLoadId", false);

            Room? room = cell.GetRoom(map);
            var things = cell.GetThingList(map).Select(t => new
            {
                thingId = t.thingIDNumber,
                loadId = includeLoadId ? t.GetUniqueLoadID() : null,
                defName = t.def.defName,
                category = t.def.category.ToString(),
                stuff = t.Stuff?.defName,
                stackCount = t.stackCount > 1 ? t.stackCount : (int?)null,
                hitPoints = t.def.useHitPoints ? t.HitPoints : (int?)null
            }).ToList();

            return new
            {
                pos = new { x = cell.x, z = cell.z },
                terrain = cell.GetTerrain(map)?.defName,
                roof = cell.GetRoof(map)?.defName,
                temperature = Math.Round(cell.GetTemperature(map), 2),
                fogged = cell.Fogged(map) ? true : (bool?)null,
                standable = cell.Standable(map),
                room = room == null ? null : new
                {
                    id = room.ID,
                    cellCount = room.CellCount,
                    psychologicallyOutdoors = room.PsychologicallyOutdoors,
                    outdoorsForWork = room.OutdoorsForWork,
                    temperature = Math.Round(room.Temperature, 2)
                },
                things
            };
        }, Int("x", "Cell x.", true), Int("z", "Cell z.", true), Bool("includeLoadId", "Include RimWorld loadId."), MapIndex);

        registry.Register("query.things", "Queries spawned things on a map with optional defName, category, rect, and limit filters.", ctx =>
        {
            Map map = ctx.RequireMap();
            string? defName = ctx.GetString("defName");
            string? categoryStr = ctx.GetString("category");
            int limit = Math.Max(1, ctx.GetInt("limit", 50)!.Value);
            bool includeLoadId = ctx.GetBool("includeLoadId", false);
            bool hasRect = ctx.TryGetProperty("x1", out _);
            CellRect rect = hasRect ? SpawnAndMapCommands.ReadCellOrRect(ctx, map) : default;

            ThingCategory? catFilter = null;
            if (!string.IsNullOrWhiteSpace(categoryStr) && Enum.TryParse<ThingCategory>(categoryStr, true, out var parsedCat))
                catFilter = parsedCat;

            IEnumerable<Thing> source = map.listerThings.AllThings;
            if (!string.IsNullOrWhiteSpace(defName))
                source = source.Where(t => string.Equals(t.def.defName, defName, StringComparison.OrdinalIgnoreCase));
            if (catFilter.HasValue)
                source = source.Where(t => t.def.category == catFilter.Value);
            if (hasRect)
                source = source.Where(t => rect.Contains(t.Position));

            var matched = source.ToList();
            var results = matched.Take(limit).Select(t => new
            {
                thingId = t.thingIDNumber,
                loadId = includeLoadId ? t.GetUniqueLoadID() : null,
                defName = t.def.defName,
                stuff = t.Stuff?.defName,
                pos = new { x = t.Position.x, z = t.Position.z },
                stackCount = t.stackCount > 1 ? t.stackCount : (int?)null,
                hitPoints = t.def.useHitPoints ? t.HitPoints : (int?)null,
                faction = t.Faction?.Name
            }).ToList();

            return new
            {
                count = results.Count,
                totalCount = matched.Count,
                truncated = matched.Count > results.Count ? true : (bool?)null,
                things = results
            };
        }, Str("defName", "Filter by ThingDef defName."), Str("category", "ThingCategory (Building, Item, Pawn, Plant, etc.)."),
           Int("x1", "Rect corner x1."), Int("z1", "Rect corner z1."), Int("x2", "Rect corner x2."), Int("z2", "Rect corner z2."),
           Int("limit", "Max items to return (default 50)."), Bool("includeLoadId", "Include RimWorld loadId."), MapIndex);

        registry.Register("query.thing", "Inspects a single thing by thingId or loadId, including comps and optional reflected members.", ctx =>
        {
            Map map = ctx.RequireMap();
            Thing t = SpawnAndMapCommands.FindThingById(ctx, map);

            var comps = new List<object>();
            if (t is ThingWithComps twc && twc.AllComps != null)
            {
                foreach (var comp in twc.AllComps)
                {
                    comps.Add(new
                    {
                        type = comp.GetType().Name,
                        inspectString = SafeString(() => comp.CompInspectStringExtra())
                    });
                }
            }

            Dictionary<string, object?>? members = null;
            if (ctx.TryGetProperty("inspectMembers", out var memEl) && memEl.ValueKind == JsonValueKind.Array)
            {
                members = new Dictionary<string, object?>();
                foreach (var m in memEl.EnumerateArray())
                {
                    string? memberName = m.GetString();
                    if (string.IsNullOrWhiteSpace(memberName)) continue;
                    members[memberName] = ReadMemberValue(t, memberName);
                }
            }

            return new
            {
                thingId = t.thingIDNumber,
                loadId = t.GetUniqueLoadID(),
                defName = t.def.defName,
                label = t.Label,
                stuff = t.Stuff?.defName,
                pos = new { x = t.Position.x, z = t.Position.z },
                rot = t.Rotation.ToStringWord(),
                stackCount = t.stackCount,
                hitPoints = t.def.useHitPoints ? t.HitPoints : (int?)null,
                maxHitPoints = t.def.useHitPoints ? t.MaxHitPoints : (int?)null,
                faction = t.Faction?.Name,
                inspectString = SafeString(() => t.GetInspectString()),
                comps = comps.Count > 0 ? comps : null,
                members
            };
        }, Int("thingId", "Thing id."), Str("loadId", "Unique loadId (alternative to thingId)."),
           Arr("inspectMembers", "Optional list of field/property names to read."), MapIndex);

        registry.Register("query.pawns", "Lists spawned pawns on a map (compact by default; pass includeHediffs=true for hediffs).", ctx =>
        {
            Map map = ctx.RequireMap();
            string? factionFilter = ctx.GetString("faction");
            int limit = Math.Max(1, ctx.GetInt("limit", 50)!.Value);
            bool includeHediffs = ctx.GetBool("includeHediffs", false);
            bool includeLoadId = ctx.GetBool("includeLoadId", false);

            IEnumerable<Pawn> pawns = map.mapPawns.AllPawnsSpawned;
            if (!string.IsNullOrWhiteSpace(factionFilter))
            {
                if (string.Equals(factionFilter, "player", StringComparison.OrdinalIgnoreCase))
                    pawns = pawns.Where(p => p.Faction == Faction.OfPlayer);
                else
                    pawns = pawns.Where(p => string.Equals(p.Faction?.Name, factionFilter, StringComparison.OrdinalIgnoreCase));
            }

            var matched = pawns.ToList();
            var list = matched.Take(limit).Select(p => new
            {
                thingId = p.thingIDNumber,
                loadId = includeLoadId ? p.GetUniqueLoadID() : null,
                name = p.LabelShort,
                kindDef = p.kindDef.defName,
                faction = p.Faction?.Name,
                pos = new { x = p.Position.x, z = p.Position.z },
                dead = p.Dead ? true : (bool?)null,
                downed = p.Downed ? true : (bool?)null,
                drafted = p.Drafted ? true : (bool?)null,
                curJob = p.CurJobDef?.defName,
                hediffs = includeHediffs ? p.health?.hediffSet?.hediffs.Select(h => new
                {
                    defName = h.def.defName,
                    severity = h.Severity,
                    part = h.Part?.Label
                }).ToList() : null
            }).ToList();

            return new
            {
                count = list.Count,
                totalCount = matched.Count,
                truncated = matched.Count > list.Count ? true : (bool?)null,
                pawns = list
            };
        }, Str("faction", "Filter by 'player' or faction name."), Int("limit", "Max pawns to return (default 50)."),
           Bool("includeHediffs", "Include full hediffs array per pawn (default false)."),
           Bool("includeLoadId", "Include RimWorld loadId."), MapIndex);

        registry.Register("query.defs", "Searches DefDatabase<T> (ThingDef, PawnKindDef, TerrainDef, RoofDef, BiomeDef, HediffDef, ScenarioDef, FactionDef).", ctx =>
        {
            string defType = ctx.RequireString("defType");
            string? search = ctx.GetString("search");
            int limit = Math.Max(1, ctx.GetInt("limit", 50)!.Value);

            IEnumerable<Def> defs = defType.ToLowerInvariant() switch
            {
                "thingdef" or "thing" => DefDatabase<ThingDef>.AllDefs,
                "pawnkinddef" or "pawnkind" => DefDatabase<PawnKindDef>.AllDefs,
                "terraindef" or "terrain" => DefDatabase<TerrainDef>.AllDefs,
                "roofdef" or "roof" => DefDatabase<RoofDef>.AllDefs,
                "biomedef" or "biome" => DefDatabase<BiomeDef>.AllDefs,
                "hediffdef" or "hediff" => DefDatabase<HediffDef>.AllDefs,
                "scenariodef" or "scenario" => DefDatabase<ScenarioDef>.AllDefs,
                "factiondef" or "faction" => DefDatabase<FactionDef>.AllDefs,
                _ => throw new BridgeCommandException("UNSUPPORTED_DEF_TYPE", $"Unsupported defType '{defType}'. Supported: ThingDef, PawnKindDef, TerrainDef, RoofDef, BiomeDef, HediffDef, ScenarioDef, FactionDef.")
            };

            if (!string.IsNullOrWhiteSpace(search))
            {
                defs = defs.Where(d =>
                    d.defName.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                    (d.label?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false));
            }

            var matched = defs.ToList();
            var items = matched.Take(limit).Select(d => new
            {
                defName = d.defName,
                label = d.label,
                mod = d.modContentPack?.PackageId
            }).ToList();

            return new
            {
                defType,
                count = items.Count,
                totalCount = matched.Count,
                truncated = matched.Count > items.Count ? true : (bool?)null,
                defs = items
            };
        }, Str("defType", "Def type: ThingDef, PawnKindDef, TerrainDef, RoofDef, BiomeDef, HediffDef, ScenarioDef, FactionDef.", true),
           Str("search", "Substring filter on defName or label."), Int("limit", "Max defs to return (default 50)."));
    }

    private static object? ReadMemberValue(object target, string memberName)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        Type type = target.GetType();
        PropertyInfo? prop = type.GetProperty(memberName, flags);
        if (prop != null && prop.GetIndexParameters().Length == 0)
            return FormatPrimitiveOrString(prop.GetValue(target));

        FieldInfo? field = type.GetField(memberName, flags);
        if (field != null)
            return FormatPrimitiveOrString(field.GetValue(target));

        return null;
    }

    private static object? FormatPrimitiveOrString(object? val)
    {
        if (val == null) return null;
        if (val is string or bool or int or long or float or double or decimal) return val;
        return val.ToString();
    }

    private static string? SafeString(Func<string?> getter)
    {
        try { return getter(); } catch { return null; }
    }
}
