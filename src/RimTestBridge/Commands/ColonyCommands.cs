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

/// <summary>Generic colony, thing, research, incident and environment commands.</summary>
internal static class ColonyCommands
{
    private static readonly BridgeParam ThingId = Int("thingId", "thingIDNumber of the thing.", required: true);

    public static void Register(BridgeCommandRegistry registry)
    {
        // ---- things ----------------------------------------------------------------------------

        registry.Register("thing.forbid", "Sets or clears forbidden status on a thing.", ctx =>
        {
            Map map = ctx.RequireMap();
            Thing thing = ctx.RequireThing(map);
            bool forbidden = ctx.GetBool("forbidden", true);
            ForbidUtility.SetForbidden(thing, forbidden, warnOnFail: false);
            return new { thingId = thing.thingIDNumber, defName = thing.def.defName, forbidden = thing.IsForbidden(Faction.OfPlayer) };
        }, ThingId, Bool("forbidden", "Default true."), MapIndex);

        registry.Register("map.unforbidAll", "Unforbids every spawned haulable item on the map (the player's 'unforbid all').", ctx =>
        {
            Map map = ctx.RequireMap();
            int count = 0;
            foreach (Thing t in map.listerThings.ThingsInGroup(ThingRequestGroup.HaulableEver).ToList())
            {
                if (!t.Spawned || !t.IsForbidden(Faction.OfPlayer)) continue;
                ForbidUtility.SetForbidden(t, false, warnOnFail: false);
                count++;
            }
            return new { unforbidden = count };
        }, MapIndex);

        registry.Register("thing.designate", "Adds a designation (Deconstruct, Uninstall, HarvestPlant, CutPlant, Hunt, Tame, Slaughter, Haul, Strip, Open) to a thing and reports the designator's verdict.", ctx =>
        {
            Map map = ctx.RequireMap();
            Thing thing = ctx.RequireThing(map);
            string which = ctx.GetString("designation", "Deconstruct")!;
            Designator designator = which.ToLowerInvariant() switch
            {
                "deconstruct" => new Designator_Deconstruct(),
                "uninstall" => new Designator_Uninstall(),
                "harvestplant" => new Designator_PlantsHarvest(),
                "cutplant" => new Designator_PlantsCut(),
                "hunt" => new Designator_Hunt(),
                "tame" => new Designator_Tame(),
                "slaughter" => new Designator_Slaughter(),
                "haul" => new Designator_Haul(),
                "strip" => new Designator_Strip(),
                "open" => new Designator_Open(),
                _ => throw new BridgeCommandException("UNKNOWN_DESIGNATION", $"Unsupported designation '{which}'. Use ui.designate for any Designator.")
            };
            AcceptanceReport report = designator.CanDesignateThing(thing);
            if (report.Accepted) designator.DesignateThing(thing);
            return new { thingId = thing.thingIDNumber, designation = which, accepted = report.Accepted, reason = report.Reason };
        }, ThingId, Str("designation", "Designation kind (default Deconstruct)."), MapIndex);

        registry.Register("thing.flick", "Sets CompFlickable SwitchIsOn on a building immediately.", ctx =>
        {
            Map map = ctx.RequireMap();
            Thing thing = ctx.RequireThing(map);
            var flick = thing.TryGetComp<CompFlickable>()
                ?? throw new BridgeCommandException("NO_FLICKABLE", $"Thing {thing.def.defName} (#{thing.thingIDNumber}) has no CompFlickable.");

            bool on = ctx.GetBool("on", true);
            typeof(CompFlickable).GetField("wantSwitchOn", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(flick, on);
            flick.SwitchIsOn = on;
            FlickUtility.UpdateFlickDesignation(thing);
            return new { thingId = thing.thingIDNumber, defName = thing.def.defName, switchIsOn = flick.SwitchIsOn };
        }, ThingId, Bool("on", "Default true."), MapIndex);

        registry.Register("thing.repair", "Restores a thing to full HitPoints (simulating repair).", ctx =>
        {
            Map map = ctx.RequireMap();
            Thing thing = ctx.RequireThing(map);
            int before = thing.HitPoints;
            if (thing.def.useHitPoints) thing.HitPoints = thing.MaxHitPoints;
            return new { thingId = thing.thingIDNumber, defName = thing.def.defName, hitPointsBefore = before, hitPointsAfter = thing.HitPoints, maxHitPoints = thing.MaxHitPoints };
        }, ThingId, MapIndex);

        registry.Register("thing.setHitPoints", "Sets HitPoints on a thing by thingId, or the edifice at cell (x, z), using hitPoints or fraction.", ctx =>
        {
            Map map = ctx.RequireMap();
            Thing thing;
            if (ctx.Has("thingId"))
            {
                thing = ctx.RequireThing(map);
            }
            else
            {
                IntVec3 cell = ctx.RequireCell();
                thing = (cell.InBounds(map) ? cell.GetEdifice(map) : null)
                        ?? throw new BridgeCommandException("THING_NOT_FOUND", $"No edifice building found at ({cell.x}, {cell.z}).");
            }

            if (!thing.def.useHitPoints)
                throw new BridgeCommandException("NO_HIT_POINTS", $"Thing {thing.def.defName} (#{thing.thingIDNumber}) does not use HitPoints.");

            int before = thing.HitPoints;
            int targetHp;
            if (ctx.GetInt("hitPoints") is int hp) targetHp = hp;
            else if (ctx.GetFloat("fraction") is float frac) targetHp = Mathf.RoundToInt(thing.MaxHitPoints * Mathf.Clamp01(frac));
            else throw new BridgeCommandException("MISSING_PARAM", "Specify either 'hitPoints' or 'fraction'.");

            thing.HitPoints = Mathf.Clamp(targetHp, 1, thing.MaxHitPoints);
            return new { thingId = thing.thingIDNumber, defName = thing.def.defName, hitPointsBefore = before, hitPointsAfter = thing.HitPoints, maxHitPoints = thing.MaxHitPoints };
        }, Int("thingId", "Thing id (or give x, z)."), Int("x", "Cell x of an edifice."), Int("z", "Cell z of an edifice."),
           Int("hitPoints", "Absolute HP."), Num("fraction", "Fraction of max HP (0-1)."), MapIndex);

        registry.Register("thing.destroy", "Destroys a thing (mode Vanish by default; KillFinalize, Deconstruct, ...).", ctx =>
        {
            Map map = ctx.RequireMap();
            Thing thing = ctx.RequireThing(map);
            string modeRaw = ctx.GetString("mode", "Vanish")!;
            if (!Enum.TryParse(modeRaw, true, out DestroyMode mode))
                throw new BridgeCommandException("INVALID_PARAM", $"Unknown DestroyMode '{modeRaw}'.");
            thing.Destroy(mode);
            return new { thingId = thing.thingIDNumber, destroyed = thing.Destroyed };
        }, ThingId, Str("mode", "DestroyMode (default Vanish)."), MapIndex);

        registry.Register("thing.use", "A colonist uses a usable item (CompUsable) at once, as if they had walked to it.", ctx =>
        {
            Map map = ctx.RequireMap();
            Thing item = ctx.RequireThing(map);
            var usable = item.TryGetComp<CompUsable>() ?? throw new BridgeCommandException("NOT_USABLE", "Thing has no CompUsable.");
            Pawn by = ctx.RequirePawnOrFirstColonist(map);
            float Total() => DefDatabase<ResearchProjectDef>.AllDefsListForReading.Sum(p => Find.ResearchManager.GetProgress(p));
            float before = Total();
            usable.UsedBy(by);
            return new { researchBefore = before, researchAfter = Total(), destroyed = item.Destroyed };
        }, ThingId, Int("pawnId", "User (default: first free colonist)."), MapIndex);

        registry.Register("items.count", "Counts a ThingDef's stack total on the map, including items colonists carry or hold in inventory.", ctx =>
        {
            Map map = ctx.RequireMap();
            ThingDef def = ctx.RequireDef<ThingDef>("defName");
            int spawned = map.listerThings.ThingsOfDef(def).Sum(t => t.stackCount);
            int carried = 0;
            foreach (Pawn p in map.mapPawns.AllPawnsSpawned)
            {
                if (p.carryTracker?.CarriedThing is Thing c && c.def == def) carried += c.stackCount;
                if (p.inventory?.innerContainer != null)
                    carried += p.inventory.innerContainer.Where(t => t.def == def).Sum(t => t.stackCount);
            }
            return new { defName = def.defName, spawned, carried, total = spawned + carried };
        }, Str("defName", "ThingDef defName.", true), MapIndex);

        registry.Register("bill.add", "Adds a 'do X times' bill for recipeDefName to any bill giver (workbench) thingId.", ctx =>
        {
            Map map = ctx.RequireMap();
            Thing thing = ctx.RequireThing(map);
            if (thing is not IBillGiver giver)
                throw new BridgeCommandException("NOT_BILL_GIVER", $"Thing {thing.def.defName} takes no bills.");
            RecipeDef recipe = ctx.RequireDef<RecipeDef>("recipeDefName");
            if (!thing.def.AllRecipes.Contains(recipe))
                throw new BridgeCommandException("RECIPE_NOT_AVAILABLE", $"{thing.def.defName} cannot do {recipe.defName}.");
            var bill = (Bill_Production)recipe.MakeNewBill();
            if (ctx.GetBool("forever", false))
            {
                bill.repeatMode = BillRepeatModeDefOf.Forever;
            }
            else
            {
                bill.repeatMode = BillRepeatModeDefOf.RepeatCount;
                bill.repeatCount = ctx.GetInt("count") ?? 1;
            }
            giver.BillStack.AddBill(bill);
            return new { thingId = thing.thingIDNumber, recipeDefName = recipe.defName, billCount = giver.BillStack.Count };
        }, ThingId, Str("recipeDefName", "RecipeDef defName.", true), Int("count", "Repeat count (default 1)."), Bool("forever", "Repeat forever."), MapIndex);

        registry.Register("place.check", "Whether defName can be placed (as a blueprint) at x,z with rot; returns the refusal reason if not.", ctx =>
        {
            Map map = ctx.RequireMap();
            IntVec3 cell = ctx.RequireCellIn(map);
            ThingDef def = ctx.RequireDef<ThingDef>("defName");
            Rot4 rot = ctx.GetRot();
            AcceptanceReport report = GenConstruct.CanPlaceBlueprintAt(def, cell, rot, map, godMode: true);
            return new { defName = def.defName, x = cell.x, z = cell.z, accepted = report.Accepted, reason = report.Reason, terrain = cell.GetTerrain(map)?.defName };
        }, Str("defName", "ThingDef defName.", true), Int("x", "Cell x.", true), Int("z", "Cell z.", true), Str("rot", "North/East/South/West."), MapIndex);

        // ---- power / fuel ----------------------------------------------------------------------

        registry.Register("power.summary", "Power generation, consumption and storage for a building's PowerNet (thingId) or the whole map.", ctx =>
        {
            Map map = ctx.RequireMap();
            if (ctx.Has("thingId"))
            {
                Thing t = ctx.RequireThing(map);
                var trader = t.TryGetComp<CompPowerTrader>();
                var net = trader?.PowerNet ?? t.TryGetComp<CompPower>()?.PowerNet;
                return new
                {
                    thingId = t.thingIDNumber,
                    defName = t.def.defName,
                    powerOn = trader?.PowerOn,
                    buildingPowerOutputW = trader?.PowerOutput,
                    netGainW = net != null ? net.CurrentEnergyGainRate() / CompPower.WattsToWattDaysPerTick : (double?)null,
                    netStoredWd = net?.CurrentStoredEnergy()
                };
            }

            double totalGenW = 0, totalDrawW = 0, totalStoredWd = 0;
            foreach (var net in map.powerNetManager.AllNetsListForReading)
            {
                totalStoredWd += net.CurrentStoredEnergy();
                foreach (var comp in net.powerComps)
                {
                    if (comp.PowerOutput > 0) totalGenW += comp.PowerOutput;
                    else totalDrawW += -comp.PowerOutput;
                }
            }
            return new
            {
                netCount = map.powerNetManager.AllNetsListForReading.Count,
                totalGenerationW = totalGenW,
                totalConsumptionW = totalDrawW,
                netWatts = totalGenW - totalDrawW,
                totalStoredWd
            };
        }, Int("thingId", "A building on the net (omit for the whole map)."), MapIndex);

        registry.Register("refuelable.inspect", "Reports a CompRefuelable's fuel, capacity, target level and whether it wants refueling.", ctx =>
        {
            Map map = ctx.RequireMap();
            Thing thing = ctx.RequireThing(map);
            var refuel = RequireRefuelable(thing);
            return new
            {
                thingId = thing.thingIDNumber,
                fuel = refuel.Fuel,
                capacity = refuel.Props.fuelCapacity,
                hasFuel = refuel.HasFuel,
                targetFuelLevel = refuel.TargetFuelLevel,
                shouldAutoRefuel = refuel.ShouldAutoRefuelNow,
                allowAutoRefuel = refuel.allowAutoRefuel
            };
        }, ThingId, MapIndex);

        registry.Register("refuelable.setFuel", "Sets fuel level on a CompRefuelable building (default: full).", ctx =>
        {
            Map map = ctx.RequireMap();
            Thing thing = ctx.RequireThing(map);
            var refuel = RequireRefuelable(thing);
            float amount = Mathf.Clamp(ctx.GetFloat("amount", refuel.Props.fuelCapacity)!.Value, 0f, refuel.Props.fuelCapacity);
            if (amount > refuel.Fuel)
                refuel.Refuel((amount - refuel.Fuel) / refuel.Props.FuelMultiplierCurrentDifficulty);
            else if (amount < refuel.Fuel)
                refuel.ConsumeFuel(refuel.Fuel - amount);
            return new { thingId = thing.thingIDNumber, fuel = refuel.Fuel, capacity = refuel.Props.fuelCapacity };
        }, ThingId, Num("amount", "Fuel amount (default capacity)."), MapIndex);

        // ---- plants / zones --------------------------------------------------------------------

        registry.Register("zone.grow", "Creates a player growing zone over a rect (cells the vanilla designator accepts) set to grow plantDefName, and reports sowability.", ctx =>
        {
            Map map = ctx.RequireMap();
            string plantDefName = ctx.GetString("plantDefName", "Plant_Potato")!;
            ThingDef plantDef = DefDatabase<ThingDef>.GetNamedSilentFail(plantDefName)
                ?? throw new BridgeCommandException("UNKNOWN_PLANT", $"PlantDef '{plantDefName}' not found.");
            var rect = CellRect.FromLimits(ctx.RequireInt("x1"), ctx.RequireInt("z1"), ctx.RequireInt("x2"), ctx.RequireInt("z2"));

            var designator = new Designator_ZoneAdd_Growing();
            var zone = new Zone_Growing(map.zoneManager);
            map.zoneManager.RegisterZone(zone);
            int sowable = 0;
            foreach (IntVec3 c in rect)
            {
                if (!c.InBounds(map) || map.zoneManager.ZoneAt(c) != null || !designator.CanDesignateCell(c).Accepted) continue;
                zone.AddCell(c);
                if (plantDef.CanEverPlantAt(c, map, canWipePlantsExceptTree: true)) sowable++;
            }
            if (zone.Cells.Count == 0)
            {
                zone.Delete();
                throw new BridgeCommandException("NO_CELLS", "No cell in the rect accepts a growing zone.");
            }

            bool allowedInZone = PlantUtility.CanSowOnGrower(plantDef, zone);
            if (allowedInZone) zone.SetPlantDefToGrow(plantDef);
            return new
            {
                zoneId = zone.ID,
                cells = zone.Cells.Count,
                plantDefName,
                allowedInZone,
                plantToGrow = zone.GetPlantDefToGrow()?.defName,
                sowableCells = sowable
            };
        }, Int("x1", "Rect corner.", true), Int("z1", "Rect corner.", true), Int("x2", "Rect corner.", true), Int("z2", "Rect corner.", true),
           Str("plantDefName", "Plant to grow (default Plant_Potato)."), MapIndex);

        registry.Register("plant.designateHarvest", "Reports whether a plant thingId is selectable by map click and harvest-designatable, and designates it for harvest when it is.", ctx =>
        {
            Map map = ctx.RequireMap();
            Thing t = ctx.RequireThing(map);
            if (t is not Plant plant) throw new BridgeCommandException("NOT_PLANT", $"Thing {t.thingIDNumber} is not a plant.");
            bool selectable = ThingSelectionUtility.SelectableByMapClick(plant);
            var report = new Designator_PlantsHarvest().CanDesignateThing(plant);
            if (report.Accepted && ctx.GetBool("designate", true))
                map.designationManager.AddDesignation(new Designation(plant, DesignationDefOf.HarvestPlant));
            return new
            {
                thingId = plant.thingIDNumber,
                selectable,
                harvestable = report.Accepted,
                reason = report.Reason,
                growth = plant.Growth,
                designated = map.designationManager.DesignationOn(plant, DesignationDefOf.HarvestPlant) != null
            };
        }, ThingId, Bool("designate", "Designate when allowed (default true)."), MapIndex);

        registry.Register("plant.setGrowth", "Sets a plant's growth (0-1).", ctx =>
        {
            Map map = ctx.RequireMap();
            Thing t = ctx.RequireThing(map);
            if (t is not Plant plant) throw new BridgeCommandException("NOT_PLANT", $"Thing {t.thingIDNumber} is not a plant.");
            plant.Growth = Mathf.Clamp01(ctx.GetFloat("growth") ?? 1f);
            plant.DirtyMapMesh(map);
            return new { thingId = plant.thingIDNumber, growth = plant.Growth, harvestable = plant.HarvestableNow };
        }, ThingId, Num("growth", "0-1 (default 1)."), MapIndex);

        // ---- research --------------------------------------------------------------------------

        registry.Register("research.unlock", "Finishes research: defName (one), defNames (array), prefix (every project whose defName starts with it), or all=true.", ctx =>
        {
            var targets = new List<ResearchProjectDef>();
            if (ctx.GetBool("all", false))
                targets.AddRange(DefDatabase<ResearchProjectDef>.AllDefs);
            if (ctx.GetString("prefix") is { Length: > 0 } prefix)
                targets.AddRange(DefDatabase<ResearchProjectDef>.AllDefs.Where(p => p.defName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)));
            var names = ctx.GetStringList("defNames");
            if (ctx.GetString("defName") is { Length: > 0 } single) names.Add(single);
            foreach (string n in names)
                targets.Add(DefDatabase<ResearchProjectDef>.GetNamedSilentFail(n)
                            ?? throw new BridgeCommandException("UNKNOWN_RESEARCH", $"ResearchProjectDef '{n}' not found."));
            if (targets.Count == 0)
                throw new BridgeCommandException("MISSING_PARAM", "Give defName, defNames, prefix or all=true.");

            var unlocked = new List<string>();
            foreach (var proj in targets.Distinct())
            {
                if (proj.IsFinished) continue;
                Find.ResearchManager.FinishProject(proj, doCompletionDialog: false);
                unlocked.Add(proj.defName);
            }
            return new { unlockedCount = unlocked.Count, unlocked };
        }, Str("defName", "One project."), Arr("defNames", "Several projects."), Str("prefix", "Every project whose defName starts with this."), Bool("all", "Every project."));

        registry.Register("research.status", "Reports IsFinished for requested ResearchProjectDefs (projects) and IsResearchFinished for buildable ThingDefs (buildings), plus the current project.", ctx =>
        {
            var projectResults = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            var buildingResults = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            foreach (string defName in ctx.GetStringList("projects"))
                projectResults[defName] = DefDatabase<ResearchProjectDef>.GetNamedSilentFail(defName)?.IsFinished == true;
            foreach (string defName in ctx.GetStringList("buildings"))
                buildingResults[defName] = DefDatabase<ThingDef>.GetNamedSilentFail(defName)?.IsResearchFinished == true;
            var cur = Find.ResearchManager.GetProject();
            return new
            {
                projects = projectResults,
                buildings = buildingResults,
                current = cur?.defName,
                currentProgress = cur != null ? Find.ResearchManager.GetProgress(cur) : (float?)null
            };
        }, Arr("projects", "ResearchProjectDef names."), Arr("buildings", "ThingDef names."));

        registry.Register("research.setCurrent", "Sets the active research project.", ctx =>
        {
            var proj = ctx.RequireDef<ResearchProjectDef>("defName");
            Find.ResearchManager.SetCurrentProject(proj);
            return new { current = Find.ResearchManager.GetProject()?.defName };
        }, Str("defName", "ResearchProjectDef.", true));

        // ---- incidents / conditions / weather --------------------------------------------------

        registry.Register("incident.fire", "Checks CanFireNow and optionally fires an IncidentDef on the map.", ctx =>
        {
            Map map = ctx.RequireMap();
            IncidentDef def = DefDatabase<IncidentDef>.GetNamedSilentFail(ctx.RequireString("defName"))
                ?? throw new BridgeCommandException("DEF_NOT_FOUND", $"IncidentDef '{ctx.GetString("defName")}' not found.");
            bool execute = ctx.GetBool("execute", true);

            IncidentParms parms = StorytellerUtility.DefaultParmsNow(def.category, map);
            parms.forced = ctx.GetBool("forced", false);
            if (ctx.GetFloat("points") is float points) parms.points = points;

            bool canFire = def.Worker.CanFireNow(parms);
            bool executed = false;
            using (GameIsolation.AllowIncidents())
            {
                if (execute && (canFire || parms.forced))
                    executed = def.Worker.TryExecute(parms);
            }

            return new
            {
                defName = def.defName,
                isSpaceMap = map.Tile.LayerDef?.isSpace == true,
                canFire,
                executed,
                faction = parms.faction?.def.defName
            };
        }, Str("defName", "IncidentDef defName.", true), Bool("execute", "Fire it (default true); false only checks."),
           Bool("forced", "Fire even if CanFireNow is false."), Num("points", "Threat points."), MapIndex);

        registry.Register("condition.start", "Starts a GameConditionDef on the map for durationTicks (default 60000).", ctx =>
        {
            Map map = ctx.RequireMap();
            string defName = ctx.RequireString("defName");
            GameConditionDef def = DefDatabase<GameConditionDef>.GetNamedSilentFail(defName)
                ?? throw new BridgeCommandException("DEF_NOT_FOUND", $"GameConditionDef '{defName}' not found.");
            int durationTicks = ctx.GetInt("durationTicks") ?? ctx.GetInt("ticks") ?? 60000;
            var cond = GameConditionMaker.MakeCondition(def, durationTicks);
            map.gameConditionManager.RegisterCondition(cond);
            return new
            {
                started = true,
                defName = def.defName,
                active = map.gameConditionManager.ConditionIsActive(def),
                activeCount = map.gameConditionManager.ActiveConditions.Count,
                sky = cond.SkyTarget(map)?.colors.sky.ToString()
            };
        }, Str("defName", "GameConditionDef.", true), Int("durationTicks", "Duration (default 60000)."), MapIndex);

        registry.Register("condition.end", "Ends all active GameConditions matching defName on the map.", ctx =>
        {
            Map map = ctx.RequireMap();
            string defName = ctx.RequireString("defName");
            int ended = 0;
            foreach (var c in map.gameConditionManager.ActiveConditions.ToList())
            {
                if (!string.Equals(c.def.defName, defName, StringComparison.OrdinalIgnoreCase)) continue;
                c.End();
                ended++;
            }
            return new { defName, ended };
        }, Str("defName", "GameConditionDef.", true), MapIndex);

        registry.Register("condition.list", "Lists active game conditions on the map and world.", ctx =>
        {
            Map map = ctx.RequireMap();
            return new
            {
                map = map.gameConditionManager.ActiveConditions.Select(c => new { def = c.def.defName, ticksLeft = c.TicksLeft, permanent = c.Permanent }).ToList(),
                world = Find.World.gameConditionManager.ActiveConditions.Select(c => new { def = c.def.defName, ticksLeft = c.TicksLeft, permanent = c.Permanent }).ToList()
            };
        }, MapIndex);

        registry.Register("weather.set", "Switches a map's weather at once (no transition).", ctx =>
        {
            Map map = ctx.RequireMap();
            WeatherDef w = DefDatabase<WeatherDef>.GetNamedSilentFail(ctx.RequireString("weather"))
                ?? throw new BridgeCommandException("UNKNOWN_WEATHER", $"WeatherDef '{ctx.GetString("weather")}' not found.");
            map.weatherManager.TransitionTo(w);
            map.weatherManager.lastWeather = w;
            map.weatherManager.curWeatherAge = (int)WeatherManager.TransitionTicks + 1;
            return new { weather = map.weatherManager.curWeather.defName };
        }, Str("weather", "WeatherDef defName.", true), MapIndex);

        registry.Register("weather.status", "Current weather, temperature, sky glow and wind on the map.", ctx =>
        {
            Map map = ctx.RequireMap();
            return new
            {
                weather = map.weatherManager.curWeather?.defName,
                lastWeather = map.weatherManager.lastWeather?.defName,
                outdoorTempC = map.mapTemperature.OutdoorTemp,
                skyGlow = map.skyManager.CurSkyGlow,
                wind = map.windManager.WindSpeed,
                rainRate = map.weatherManager.RainRate,
                snowRate = map.weatherManager.SnowRate
            };
        }, MapIndex);

        registry.Register("letters.recent", "Lists archived letters (incidents, deaths, events) with the game tick they arrived, newest last.", ctx =>
        {
            int sinceTick = ctx.GetInt("sinceTick", 0)!.Value;
            var letters = Find.Archive.ArchivablesListForReading
                .Where(a => a.CreatedTicksGame >= sinceTick)
                .OrderBy(a => a.CreatedTicksGame)
                .Select(a => new { tick = a.CreatedTicksGame, label = a.ArchivedLabel, text = a.ArchivedTooltip?.Length > 200 ? a.ArchivedTooltip.Substring(0, 200) : a.ArchivedTooltip })
                .ToList();
            return new { count = letters.Count, letters };
        }, Int("sinceTick", "Only letters at or after this tick."));

        registry.Register("letters.dismissAll", "Removes every letter from the letter stack (they stay in the archive).", _ =>
        {
            var stack = Find.LetterStack;
            var letters = stack.LettersListForReading.ToList();
            foreach (var l in letters) stack.RemoveLetter(l);
            return new { dismissed = letters.Count };
        });
    }

    private static CompRefuelable RequireRefuelable(Thing thing) =>
        thing.TryGetComp<CompRefuelable>()
        ?? throw new BridgeCommandException("NO_REFUELABLE", $"Thing {thing.def.defName} has no CompRefuelable.");
}
