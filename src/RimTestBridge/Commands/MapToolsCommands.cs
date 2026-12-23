using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using RimWorld;
using SolarWeb.RimTestBridge.Core;
using UnityEngine;
using Verse;
using static SolarWeb.RimTestBridge.Core.BridgeParam;

namespace SolarWeb.RimTestBridge.Commands;

/// <summary>
/// Plants, mining and vanilla gas on a map; def queries (trade, recipes, build costs, incident pool);
/// and texture tools for mod artists (<c>dev.texture.*</c>).
/// </summary>
internal static class MapToolsCommands
{
    public static void Register(BridgeCommandRegistry registry)
    {
        registry.Register("plant.sow", "Spawns a plant on a cell, or on every cell of a thing (thingId; a plant grower such as a hydroponics basin is also set to grow it), at the given growth.", ctx =>
        {
            Map map = ctx.RequireMap();
            string plantDefName = ctx.GetString("plantDefName", "Plant_Rice")!;
            float growth = ctx.GetFloat("growth", 0.5f)!.Value;
            ThingDef plantDef = DefDatabase<ThingDef>.GetNamedSilentFail(plantDefName)
                ?? throw new BridgeCommandException("UNKNOWN_PLANT", $"PlantDef '{plantDefName}' not found.");
            if (plantDef.plant == null)
                throw new BridgeCommandException("NOT_PLANT", $"{plantDefName} is not a plant.");

            var cells = new List<IntVec3>();
            if (ctx.Has("thingId"))
            {
                Thing t = ctx.RequireThing(map);
                if (t is Building_PlantGrower grower)
                    grower.SetPlantDefToGrow(plantDef);
                cells.AddRange(t.OccupiedRect().Cells);
            }
            else
            {
                cells.Add(ctx.RequireCellIn(map));
            }

            bool sown = ctx.GetBool("sown", false);
            int spawned = 0;
            foreach (IntVec3 c in cells)
            {
                c.GetPlant(map)?.Destroy(DestroyMode.Vanish);
                var plant = (Plant)ThingMaker.MakeThing(plantDef);
                plant.Growth = Mathf.Clamp(growth, 0.05f, 1.0f);
                plant.sown = sown;
                GenSpawn.Spawn(plant, c, map);
                spawned++;
            }
            return new { plantDefName, spawned, growth };
        }, Str("plantDefName", "Plant ThingDef (default Plant_Rice)."), Num("growth", "0.05-1 (default 0.5)."),
           Int("thingId", "Sow every cell of this thing instead of one cell."), Int("x", "Cell x (without thingId)."), Int("z", "Cell z (without thingId)."),
           Bool("sown", "Mark as sown by the colony."), MapIndex);

        registry.Register("thing.mine", "Mines a Mineable (thingId) as a colonist with full yield would; returns what dropped, by def.", ctx =>
        {
            Map map = ctx.RequireMap();
            Thing thing = ctx.RequireThing(map);
            if (thing is not Mineable rock) throw new BridgeCommandException("NOT_MINEABLE", $"{thing.def.defName} is not mineable.");
            IntVec3 pos = rock.Position;
            var before = new HashSet<Thing>(ThingsAround(map, pos, 3f));
            typeof(Mineable).GetField("yieldPct", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(rock, 1.0f);
            rock.DestroyMined(null);
            var dropped = ThingsAround(map, pos, 3f)
                .Where(t => !before.Contains(t) && t.def.category == ThingCategory.Item)
                .GroupBy(t => t.def.defName).ToDictionary(g => g.Key, g => g.Sum(t => t.stackCount));
            return new { dropped };
        }, Int("thingId", "The Mineable.", true), MapIndex);

        registry.Register("gas.inspect", "Vanilla GasGrid densities (0-255) at a cell; optionally adds gas first (addGasType: BlindSmoke, ToxGas, RotStink, DeadlifeDust).", ctx =>
        {
            Map map = ctx.RequireMap();
            IntVec3 cell = ctx.RequireCellIn(map);
            string? addGas = ctx.GetString("addGasType");
            if (!string.IsNullOrEmpty(addGas))
            {
                if (!Enum.TryParse<GasType>(addGas, ignoreCase: true, out var gasType))
                    throw new BridgeCommandException("INVALID_PARAM", $"Unknown GasType '{addGas}'.");
                GasUtility.AddGas(cell, map, gasType, ctx.GetInt("amount", 255)!.Value);
            }
            return new
            {
                x = cell.x,
                z = cell.z,
                blindSmoke = (int)map.gasGrid.DensityAt(cell, GasType.BlindSmoke),
                toxGas = (int)map.gasGrid.DensityAt(cell, GasType.ToxGas),
                rotStink = (int)map.gasGrid.DensityAt(cell, GasType.RotStink),
                deadlifeDust = (int)map.gasGrid.DensityAt(cell, GasType.DeadlifeDust)
            };
        }, Int("x", "Cell x.", true), Int("z", "Cell z.", true), Str("addGasType", "GasType to add first."),
           Int("amount", "Amount to add (default 255)."), MapIndex);

        registry.Register("build.estimate", "Prices a bill of buildings: items [{defName, stuff?, count}] -> per-item and total material cost (CostListAdjusted), WorkToBuild, and whether each is researched; plus the colonists' construction speeds.", ctx =>
        {
            Map map = ctx.RequireMap();
            if (!ctx.TryGetProperty("items", out var itemsEl) || itemsEl.ValueKind != JsonValueKind.Array)
                throw new BridgeCommandException("MISSING_PARAM", "items array required.");
            var totals = new Dictionary<string, int>();
            double totalWork = 0;
            var lines = new List<object>();
            foreach (var it in itemsEl.EnumerateArray())
            {
                string defName = it.GetProperty("defName").GetString()!;
                int count = it.TryGetProperty("count", out var c) ? c.GetInt32() : 1;
                BuildableDef? def = (BuildableDef?)DefDatabase<ThingDef>.GetNamedSilentFail(defName) ?? DefDatabase<TerrainDef>.GetNamedSilentFail(defName);
                if (def == null) { lines.Add(new { defName, error = "not found" }); continue; }
                ThingDef? stuff = it.TryGetProperty("stuff", out var s) && s.ValueKind == JsonValueKind.String
                    ? DefDatabase<ThingDef>.GetNamedSilentFail(s.GetString()!) : null;
                if (stuff == null && def is ThingDef td && td.MadeFromStuff) stuff = GenStuff.DefaultStuffFor(td);
                var costDict = new Dictionary<string, int>();
                foreach (var tc in def.CostListAdjusted(stuff))
                {
                    costDict[tc.thingDef.defName] = tc.count * count;
                    totals[tc.thingDef.defName] = totals.GetValueOrDefault(tc.thingDef.defName) + tc.count * count;
                }
                float work = def.GetStatValueAbstract(StatDefOf.WorkToBuild, stuff);
                totalWork += work * count;
                bool researched = def.researchPrerequisites.NullOrEmpty() || def.researchPrerequisites.All(r => r.IsFinished);
                lines.Add(new { defName, stuff = stuff?.defName, count, cost = costDict, workEach = work, researched });
            }
            var speeds = map.mapPawns.FreeColonistsSpawned.Select(p => new
            {
                name = p.LabelShort,
                canConstruct = !StatDefOf.ConstructionSpeed.Worker.IsDisabledFor(p),
                // Reading a disabled stat logs an error, so incapable colonists report null.
                constructionSpeed = StatDefOf.ConstructionSpeed.Worker.IsDisabledFor(p) ? (float?)null : p.GetStatValue(StatDefOf.ConstructionSpeed),
                constructionSkill = p.skills?.GetSkill(SkillDefOf.Construction)?.Level ?? 0
            }).ToList();
            return new { items = lines, totalCost = totals, totalWork, colonists = speeds };
        }, Arr("items", "[{defName, stuff?, count?}] (buildings or terrain).", true), MapIndex);

        registry.Register("trade.willTrade", "Whether a TraderKindDef trades a ThingDef (TraderKindDef.WillTrade) and whether one of its stock generators stocks it.", ctx =>
        {
            var kind = ctx.RequireDef<TraderKindDef>("traderKind");
            var def = ctx.RequireDef<ThingDef>("thingDef");
            return new { traderKind = kind.defName, thingDef = def.defName, willTrade = kind.WillTrade(def), stocks = kind.stockGenerators.Any(g => g.HandlesThingDef(def)) };
        }, Str("traderKind", "TraderKindDef.", true), Str("thingDef", "ThingDef.", true));

        registry.Register("recipe.allows", "Whether recipeDefName accepts thingDef as an ingredient, and which bill givers can run it.", ctx =>
        {
            RecipeDef recipe = ctx.RequireDef<RecipeDef>("recipeDefName");
            ThingDef def = ctx.RequireDef<ThingDef>("thingDef");
            bool allows = recipe.ingredients.Any(i => i.filter.Allows(def)) && recipe.fixedIngredientFilter.Allows(def);
            return new { recipeDefName = recipe.defName, thingDef = def.defName, allows, users = recipe.AllRecipeUsers.Select(u => u.defName).ToList() };
        }, Str("recipeDefName", "RecipeDef.", true), Str("thingDef", "Candidate ingredient ThingDef.", true));

        registry.Register("incident.audit", "Lists every map incident that can fire now on the map (storyteller default parms) and every randomly selectable quest that could be given there.", ctx =>
        {
            Map map = ctx.RequireMap();
            bool bypass = ctx.GetBool("bypass", false);
            var incidents = new List<object>();
            foreach (IncidentDef def in DefDatabase<IncidentDef>.AllDefsListForReading)
            {
                if (def.Worker == null || def.category == null || !def.TargetAllowed(map)) continue;
                bool canFire;
                string? error = null;
                try
                {
                    IncidentParms parms = StorytellerUtility.DefaultParmsNow(def.category, map);
                    parms.bypassStorytellerSettings = bypass;
                    canFire = def.Worker.CanFireNow(parms);
                }
                catch (Exception e) { canFire = false; error = e.GetType().Name; }
                if (!canFire && error == null) continue;
                incidents.Add(new
                {
                    defName = def.defName,
                    category = def.category.defName,
                    worker = def.workerClass?.Name,
                    quest = def.questScriptDef?.defName,
                    allLayers = def.canOccurOnAllPlanetLayers,
                    error
                });
            }

            var quests = new List<object>();
            float points = StorytellerUtility.DefaultThreatPointsNow(map);
            PlanetLayerDef layer = map.Tile.LayerDef;
            foreach (QuestScriptDef q in DefDatabase<QuestScriptDef>.AllDefsListForReading)
            {
                if (!q.IsRootRandomSelected) continue;
                bool canRun;
                try { canRun = q.CanRun(points, map); } catch { canRun = false; }
                if (!canRun) continue;
                bool layerOk = (q.layerWhitelist.NullOrEmpty() || q.layerWhitelist!.Contains(layer))
                            && (q.layerBlacklist.NullOrEmpty() || !q.layerBlacklist!.Contains(layer))
                            && (q.canOccurOnAllPlanetLayers || !layer.onlyAllowWhitelistedIncidents || (q.layerWhitelist?.Contains(layer) ?? false))
                            && !layer.onlyAllowWhitelistedQuests;
                quests.Add(new { defName = q.defName, allLayers = q.canOccurOnAllPlanetLayers, layerOk });
            }
            return new { layer = layer?.defName, incidentCount = incidents.Count, incidents, questCount = quests.Count, quests };
        }, Bool("bypass", "Ignore earliest-day and difficulty gates, to see the full pool on a new map."), MapIndex);

        registry.Register("dev.texture.export", "Writes the textures at a content path (one texture, or every texture in a folder, as Graphic_Random uses) to PNG files in outDir.", ctx =>
        {
            string path = ctx.RequireString("path");
            string outDir = ctx.RequireString("outDir");
            System.IO.Directory.CreateDirectory(outDir);
            var written = new List<object>();
            var textures = LoadTextures(path);
            foreach (var tex in textures)
            {
                string file = System.IO.Path.Combine(outDir, (tex.name ?? "texture") + ".png");
                try
                {
                    System.IO.File.WriteAllBytes(file, ImageConversion.EncodeToPNG(tex));
                    written.Add(new { file, tex.width, tex.height });
                }
                catch (Exception ex) { written.Add(new { file, error = ex.GetType().Name + ": " + ex.Message }); }
            }
            return new { path, count = textures.Count, written };
        }, Str("path", "Texture or folder path, as in a graphic's texPath.", true), Str("outDir", "Folder to write PNGs into.", true));

        registry.Register("dev.texture.recolor", "Writes recolored copies of the textures at a content path to outDir: hue rotated by hueShiftDeg, saturation and value scaled by satMul/valMul, alpha kept.", ctx =>
        {
            string path = ctx.RequireString("path");
            string outDir = ctx.RequireString("outDir");
            string prefix = ctx.GetString("prefix") ?? "";
            float hueShift = ctx.GetFloat("hueShiftDeg") ?? 0f;
            float satMul = ctx.GetFloat("satMul") ?? 1f;
            float valMul = ctx.GetFloat("valMul") ?? 1f;
            System.IO.Directory.CreateDirectory(outDir);
            var written = new List<object>();
            var textures = LoadTextures(path);
            foreach (var src in textures)
            {
                string file = System.IO.Path.Combine(outDir, prefix + (src.name ?? "texture") + ".png");
                try
                {
                    // Round-trip through PNG for a readable CPU copy, whatever the source's import flags.
                    var copy = new Texture2D(2, 2, TextureFormat.RGBA32, false);
                    ImageConversion.LoadImage(copy, ImageConversion.EncodeToPNG(src));
                    var px = copy.GetPixels32();
                    for (int i = 0; i < px.Length; i++)
                    {
                        var c = px[i];
                        if (c.a == 0) continue;
                        Color.RGBToHSV(new Color(c.r / 255f, c.g / 255f, c.b / 255f), out float h, out float sat, out float v);
                        h = (h + hueShift / 360f) % 1f; if (h < 0f) h += 1f;
                        var o = Color.HSVToRGB(h, Mathf.Clamp01(sat * satMul), Mathf.Clamp01(v * valMul));
                        px[i] = new Color32((byte)(o.r * 255f), (byte)(o.g * 255f), (byte)(o.b * 255f), c.a);
                    }
                    copy.SetPixels32(px);
                    copy.Apply();
                    System.IO.File.WriteAllBytes(file, ImageConversion.EncodeToPNG(copy));
                    written.Add(new { file, copy.width, copy.height });
                }
                catch (Exception ex) { written.Add(new { file, error = ex.GetType().Name + ": " + ex.Message }); }
            }
            return new { path, count = textures.Count, written };
        }, Str("path", "Texture or folder path.", true), Str("outDir", "Folder to write PNGs into.", true), Str("prefix", "File name prefix."),
           Num("hueShiftDeg", "Hue rotation in degrees."), Num("satMul", "Saturation multiplier (default 1)."), Num("valMul", "Value multiplier (default 1)."));
    }

    private static IEnumerable<Thing> ThingsAround(Map map, IntVec3 center, float radius) =>
        GenRadial.RadialCellsAround(center, radius, true).Where(c => c.InBounds(map)).SelectMany(c => c.GetThingList(map));

    private static List<Texture2D> LoadTextures(string path)
    {
        var textures = new List<Texture2D>();
        var single = ContentFinder<Texture2D>.Get(path, reportFailure: false);
        if (single != null) textures.Add(single);
        else textures.AddRange(ContentFinder<Texture2D>.GetAllInFolder(path));
        return textures;
    }
}
