using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Verse;

namespace SolarWeb.RimTestBridge.Core;

/// <summary>Parameter helpers for commands that work on RimWorld objects. Public API for mod providers.</summary>
public static class RimWorldCommandContextExtensions
{
    public static IntVec3 RequireCell(this CommandContext ctx, string xName = "x", string zName = "z")
    {
        if (ctx.Has(xName) && ctx.Has(zName))
            return new IntVec3(ctx.RequireInt(xName), 0, ctx.RequireInt(zName));

        if (xName == "x" && zName == "z")
        {
            if (TryReadNestedCell(ctx, "pos", out var posCell)) return posCell;
            if (TryReadNestedCell(ctx, "cell", out var cellVal)) return cellVal;
        }

        int x = ctx.RequireInt(xName);
        int z = ctx.RequireInt(zName);
        return new IntVec3(x, 0, z);
    }

    private static bool TryReadNestedCell(CommandContext ctx, string propName, out IntVec3 cell)
    {
        if (ctx.TryGetProperty(propName, out var obj) && obj.ValueKind == JsonValueKind.Object)
        {
            int? x = null, z = null;
            foreach (var p in obj.EnumerateObject())
            {
                if (string.Equals(p.Name, "x", StringComparison.OrdinalIgnoreCase) && p.Value.TryGetInt32(out int xv)) x = xv;
                else if (string.Equals(p.Name, "z", StringComparison.OrdinalIgnoreCase) && p.Value.TryGetInt32(out int zv)) z = zv;
            }
            if (x.HasValue && z.HasValue)
            {
                cell = new IntVec3(x.Value, 0, z.Value);
                return true;
            }
        }
        cell = default;
        return false;
    }

    /// <summary>A cell that must lie inside <paramref name="map"/>.</summary>
    public static IntVec3 RequireCellIn(this CommandContext ctx, Map map, string xName = "x", string zName = "z")
    {
        IntVec3 c = ctx.RequireCell(xName, zName);
        if (!c.InBounds(map))
            throw new BridgeCommandException("OUT_OF_BOUNDS", $"Cell ({c.x}, {c.z}) is outside map bounds ({map.Size.x}x{map.Size.z}).");
        return c;
    }

    /// <summary>Rect from x1,z1,x2,z2 (inclusive, any corner order), clipped to the map.</summary>
    public static CellRect RequireRect(this CommandContext ctx, Map map)
    {
        var rect = CellRect.FromLimits(ctx.RequireInt("x1"), ctx.RequireInt("z1"), ctx.RequireInt("x2"), ctx.RequireInt("z2"));
        return rect.ClipInsideMap(map);
    }

    public static Map RequireMap(this CommandContext ctx, string paramName = "mapIndex")
    {
        if (Current.ProgramState != ProgramState.Playing || Find.Maps == null || Find.Maps.Count == 0)
            throw new BridgeCommandException("NO_MAP", "No map is currently loaded.");

        int? mapIndex = ctx.GetInt(paramName);
        if (mapIndex.HasValue)
        {
            if (mapIndex.Value < 0 || mapIndex.Value >= Find.Maps.Count)
                throw new BridgeCommandException("INVALID_MAP", $"mapIndex {mapIndex.Value} out of range (count={Find.Maps.Count}).");
            return Find.Maps[mapIndex.Value];
        }

        return Find.CurrentMap ?? Find.Maps[0];
    }

    public static T RequireDef<T>(this CommandContext ctx, string paramName) where T : Def
    {
        string defName = ctx.RequireString(paramName);
        return ResolveDef<T>(defName);
    }

    public static T? GetDef<T>(this CommandContext ctx, string paramName) where T : Def
    {
        string? defName = ctx.GetString(paramName);
        if (string.IsNullOrWhiteSpace(defName)) return null;
        return ResolveDef<T>(defName);
    }

    private static T ResolveDef<T>(string defName) where T : Def
    {
        T? def = DefDatabase<T>.GetNamedSilentFail(defName);
        if (def != null) return def;

        foreach (T candidate in DefDatabase<T>.AllDefsListForReading)
        {
            if (string.Equals(candidate.defName, defName, StringComparison.OrdinalIgnoreCase))
                return candidate;
        }

        var suggestions = CommandFormatting.ClosestMatches(defName, DefDatabase<T>.AllDefsListForReading.Select(d => d.defName), max: 5);
        string hint = suggestions.Count > 0 ? $" Did you mean: {string.Join(", ", suggestions)}?" : "";
        throw new BridgeCommandException("UNKNOWN_DEF", $"{typeof(T).Name} '{defName}' not found.{hint}");
    }

    /// <summary>
    /// Finds a thing by id on <paramref name="map"/>: spawned things, and things pawns carry, hold in
    /// inventory, or wear (none of those are in the map's lists).
    /// </summary>
    public static Thing RequireThing(this CommandContext ctx, Map map, string paramName = "thingId")
    {
        int id = ctx.Has(paramName) ? ctx.RequireInt(paramName)
            : paramName == "thingId" && ctx.Has("id") ? ctx.RequireInt("id")
            : paramName == "thingId" && ctx.Has("pawnId") ? ctx.RequireInt("pawnId")
            : ctx.RequireInt(paramName);
        return FindThingById(map, id) ?? throw new BridgeCommandException("THING_NOT_FOUND", $"Thing #{id} not found on map.");
    }

    public static Thing? FindThingById(Map map, int id)
    {
        foreach (Thing t in map.listerThings.AllThings)
            if (t.thingIDNumber == id) return t;
        foreach (Pawn p in map.mapPawns.AllPawnsSpawned)
        {
            Thing? carried = p.carryTracker?.CarriedThing;
            if (carried != null && carried.thingIDNumber == id) return carried;
            if (p.inventory?.innerContainer != null)
                foreach (Thing t in p.inventory.innerContainer)
                    if (t.thingIDNumber == id) return t;
            if (p.apparel?.WornApparel != null)
                foreach (RimWorld.Apparel a in p.apparel.WornApparel)
                    if (a.thingIDNumber == id) return a;
            if (p.equipment?.AllEquipmentListForReading != null)
                foreach (ThingWithComps e in p.equipment.AllEquipmentListForReading)
                    if (e.thingIDNumber == id) return e;
        }
        return null;
    }

    /// <summary>Finds any thing by id on any map.</summary>
    public static Thing? FindThingAnywhere(int id)
    {
        if (Find.Maps == null) return null;
        foreach (Map m in Find.Maps)
            if (FindThingById(m, id) is { } t) return t;
        return null;
    }

    public static Pawn RequirePawn(this CommandContext ctx, Map map, string paramName = "pawnId")
    {
        JsonElement raw = default;
        string? matchedParam = null;
        if (ctx.TryGetProperty(paramName, out raw) && raw.ValueKind != JsonValueKind.Null) matchedParam = paramName;
        else if (paramName == "pawnId")
        {
            foreach (string alias in new[] { "thingId", "id", "pawn" })
            {
                if (ctx.TryGetProperty(alias, out raw) && raw.ValueKind != JsonValueKind.Null) { matchedParam = alias; break; }
            }
        }

        if (matchedParam == null)
            throw new BridgeCommandException("MISSING_PARAM", $"Required parameter '{paramName}' (integer pawnId or pawn name) is missing.");

        if (raw.ValueKind == JsonValueKind.Number && raw.TryGetInt32(out int numId))
            return FindPawnById(map, numId);

        if (raw.ValueKind == JsonValueKind.String)
        {
            string s = raw.GetString() ?? "";
            if (int.TryParse(s, out int parsedId))
                return FindPawnById(map, parsedId);

            var byName = map.mapPawns.AllPawnsSpawned
                .Where(p => string.Equals(p.LabelShort, s, StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(p.Name?.ToStringShort, s, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (byName.Count == 1) return byName[0];
            if (byName.Count > 1)
            {
                string opts = string.Join(", ", byName.Select(p => $"{p.LabelShort} (#{p.thingIDNumber})"));
                throw new BridgeCommandException("AMBIGUOUS_PAWN", $"Multiple pawns named '{s}': {opts}. Pass pawnId instead.");
            }

            var available = map.mapPawns.FreeColonistsSpawned.Take(8).Select(p => $"{p.LabelShort} (#{p.thingIDNumber})");
            string hint = available.Any() ? $" Colonists: {string.Join(", ", available)}." : "";
            throw new BridgeCommandException("PAWN_NOT_FOUND", $"Pawn '{s}' not found on map.{hint}");
        }

        throw new BridgeCommandException("INVALID_PARAM", $"Parameter '{matchedParam}' must be an integer pawnId or pawn name.");
    }

    private static Pawn FindPawnById(Map map, int id)
    {
        foreach (Pawn p in map.mapPawns.AllPawnsSpawned)
            if (p.thingIDNumber == id) return p;
        throw new BridgeCommandException("PAWN_NOT_FOUND", $"Pawn #{id} not found on map.");
    }

    /// <summary>A pawn by pawnId, or the first free colonist when the parameter is absent.</summary>
    public static Pawn RequirePawnOrFirstColonist(this CommandContext ctx, Map map, string paramName = "pawnId")
    {
        if (ctx.Has(paramName) || (paramName == "pawnId" && ctx.Has("pawn")))
            return ctx.RequirePawn(map, paramName);
        return map.mapPawns.FreeColonistsSpawned.FirstOrDefault()
            ?? throw new BridgeCommandException("NO_COLONIST", "No free colonist on the map; pass pawnId.");
    }

    public static Rot4 GetRot(this CommandContext ctx, string paramName = "rot", string defaultValue = "North")
    {
        string raw = ctx.GetString(paramName, defaultValue)!;
        if (int.TryParse(raw, out int n)) return new Rot4(n);
        return Rot4.FromString(raw[..1].ToUpperInvariant() + raw[1..].ToLowerInvariant());
    }

    /// <summary>Makes one stack of food; <c>ingredients</c> (comma-separated ThingDefs) fills a meal's CompIngredients.</summary>
    public static Thing MakeFood(this CommandContext ctx, ThingDef foodDef)
    {
        Thing food = ThingMaker.MakeThing(foodDef);
        food.stackCount = Math.Max(1, ctx.GetInt("count") ?? 1);
        if (food.TryGetComp<RimWorld.CompIngredients>() is { } ing && ctx.GetString("ingredients") is { Length: > 0 } list)
        {
            ing.ingredients.Clear();
            foreach (string n in list.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                ing.ingredients.Add(DefDatabase<ThingDef>.GetNamedSilentFail(n) ?? throw new BridgeCommandException("UNKNOWN_DEF", $"Ingredient '{n}' not found."));
        }
        return food;
    }

    public static object Cell(IntVec3 c) => new { x = c.x, z = c.z };
}
