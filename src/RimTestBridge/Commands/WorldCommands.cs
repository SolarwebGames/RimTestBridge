using System;
using System.Collections.Generic;
using System.Linq;
using RimWorld;
using RimWorld.Planet;
using RimWorld.QuestGen;
using SolarWeb.RimTestBridge.Core;
using Verse;
using static SolarWeb.RimTestBridge.Core.BridgeParam;

namespace SolarWeb.RimTestBridge.Commands;

/// <summary>World, faction and quest commands.</summary>
internal static class WorldCommands
{
    public static void Register(BridgeCommandRegistry registry)
    {
        registry.Register("world.factions", "Lists all factions with settlement counts, relation to the player, diplomacy/trade flags, and leader status.", _ =>
        {
            var factions = new List<object>();
            foreach (Faction f in Find.FactionManager.AllFactionsListForReading)
            {
                factions.Add(new
                {
                    defName = f.def.defName,
                    name = f.Name,
                    loadId = f.loadID,
                    isPlayer = f.IsPlayer,
                    hidden = f.Hidden,
                    humanlike = f.def.humanlikeFaction,
                    permanentEnemy = f.def.permanentEnemy,
                    hostile = !f.IsPlayer && f.HostileTo(Faction.OfPlayer),
                    goodwill = f.IsPlayer ? (int?)null : f.PlayerGoodwill,
                    hasLeader = f.leader != null,
                    baseTraderKinds = f.def.baseTraderKinds?.Count ?? 0,
                    caravanTraderKinds = f.def.caravanTraderKinds?.Count ?? 0,
                    settlementCount = Find.WorldObjects.Settlements.Count(s => s.Faction == f)
                });
            }
            return new { count = factions.Count, factions };
        });

        registry.Register("faction.setGoodwill", "Sets the player's goodwill with a faction (by defName or loadId).", ctx =>
        {
            Faction f = RequireFaction(ctx);
            int target = ctx.RequireInt("goodwill");
            f.ChangeGoodwill_Debug(Faction.OfPlayer, target - f.PlayerGoodwill);
            return new { faction = f.def.defName, goodwill = f.PlayerGoodwill, hostile = f.HostileTo(Faction.OfPlayer) };
        }, Str("faction", "FactionDef defName or loadId.", true), Int("goodwill", "-100..100.", true));

        registry.Register("map.list", "Lists maps with index, tile, size, biome, parent and whether it is the current map.", _ => new
        {
            current = Find.CurrentMap != null ? Find.Maps.IndexOf(Find.CurrentMap) : -1,
            maps = Find.Maps.Select((m, i) => new
            {
                mapIndex = i,
                tile = m.Tile.tileId,
                layer = m.Tile.LayerDef?.defName,
                size = new { x = m.Size.x, z = m.Size.z },
                biome = m.Biome?.defName,
                parent = m.Parent?.def?.defName,
                isPlayerHome = m.IsPlayerHome,
                colonists = m.mapPawns.FreeColonistsSpawnedCount
            }).ToList()
        });

        registry.Register("map.setCurrent", "Switches the view to a map by index.", ctx =>
        {
            Map map = ctx.RequireMap();
            Current.Game.CurrentMap = map;
            return new { current = Find.Maps.IndexOf(map) };
        }, Int("mapIndex", "Map to show.", true));

        registry.Register("quest.list", "Lists quests (optionally only active ones) with id, script, state and expiry.", ctx =>
        {
            bool activeOnly = ctx.GetBool("activeOnly", false);
            var quests = Find.QuestManager.QuestsListForReading
                .Where(q => !activeOnly || q.State == QuestState.Ongoing || q.State == QuestState.NotYetAccepted)
                .Select(q => new
                {
                    questId = q.id,
                    name = q.name,
                    script = q.root?.defName,
                    state = q.State.ToString(),
                    hidden = q.hidden,
                    ticksUntilExpiry = q.TicksUntilExpiry
                }).ToList();
            return new { count = quests.Count, quests };
        }, Bool("activeOnly", "Only not-yet-accepted and ongoing quests."));

        registry.Register("quest.generate", "Generates a Quest from a QuestScriptDef on the map and optionally accepts it (choosing the first reward).", ctx =>
        {
            Map map = ctx.RequireMap();
            QuestScriptDef scriptDef = DefDatabase<QuestScriptDef>.GetNamedSilentFail(ctx.RequireString("questScriptDefName"))
                ?? throw new BridgeCommandException("UNKNOWN_QUEST_SCRIPT", $"QuestScriptDef '{ctx.GetString("questScriptDefName")}' not found.");

            float points = ctx.GetFloat("points", StorytellerUtility.DefaultThreatPointsNow(map))!.Value;
            var slate = new Slate();
            slate.Set("points", points);
            slate.Set("map", map);

            if (ctx.GetBool("checkCanRun", false) && !scriptDef.CanRun(slate, map))
                throw new BridgeCommandException("CANNOT_RUN", $"{scriptDef.defName} cannot run on this map now.");

            Quest quest = QuestGen.Generate(scriptDef, slate);
            Find.QuestManager.Add(quest);

            if (ctx.GetBool("accept", true) && quest.State == QuestState.NotYetAccepted)
                Accept(quest, map);

            return new { questId = quest.id, name = quest.name, state = quest.State.ToString(), description = quest.description.ToString() };
        }, Str("questScriptDefName", "QuestScriptDef.", true), Num("points", "Threat points (default: current)."),
           Bool("accept", "Accept it (default true)."), Bool("checkCanRun", "Fail when CanRun is false."), MapIndex);

        registry.Register("quest.accept", "Accepts a not-yet-accepted quest (choosing the first reward option).", ctx =>
        {
            Quest quest = RequireQuest(ctx);
            Map? map = Find.CurrentMap;
            if (quest.State == QuestState.NotYetAccepted) Accept(quest, map);
            return new { questId = quest.id, state = quest.State.ToString() };
        }, Int("questId", "Quest id.", true));

        registry.Register("quest.end", "Ends a quest with an outcome (Success, Fail, Unknown, InvalidPreAcceptance).", ctx =>
        {
            Quest quest = RequireQuest(ctx);
            string outcome = ctx.GetString("outcome", "Success")!;
            if (!System.Enum.TryParse(outcome, true, out QuestEndOutcome o))
                throw new BridgeCommandException("INVALID_PARAM", $"Unknown QuestEndOutcome '{outcome}'.");
            quest.End(o, sendLetter: false);
            return new { questId = quest.id, state = quest.State.ToString() };
        }, Int("questId", "Quest id.", true), Str("outcome", "QuestEndOutcome (default Success)."));

        registry.Register("quest.canRun", "Whether a QuestScriptDef can run on the map now, at the given (or current) threat points.", ctx =>
        {
            Map map = ctx.RequireMap();
            QuestScriptDef scriptDef = ctx.RequireDef<QuestScriptDef>("questScriptDefName");
            float points = ctx.GetFloat("points", StorytellerUtility.DefaultThreatPointsNow(map))!.Value;
            var slate = new Slate();
            slate.Set("points", points);
            slate.Set("map", map);
            return new { questScriptDefName = scriptDef.defName, canRun = scriptDef.CanRun(slate, map), points };
        }, Str("questScriptDefName", "QuestScriptDef.", true), Num("points", "Threat points (default: current)."), MapIndex);

        registry.Register("quest.status", "A quest's state and timers, and each of its parts (type, state, ticks left on delays). Mods add their own quest parts' state through registry.Extend.", ctx =>
        {
            Quest quest = RequireQuest(ctx);
            return new
            {
                questId = quest.id,
                name = quest.name,
                script = quest.root?.defName,
                state = quest.State.ToString(),
                ticksGame = Find.TickManager.TicksGame,
                ticksUntilExpiry = quest.TicksUntilExpiry,
                parts = quest.PartsListForReading.Select((p, i) => new
                {
                    index = i,
                    type = p.GetType().Name,
                    state = (p as QuestPartActivable)?.State.ToString(),
                    ticksLeft = p is QuestPart_Delay d && d.State == QuestPartState.Enabled ? d.TicksLeft : (int?)null
                }).ToList()
            };
        }, Int("questId", "Quest id.", true));

        registry.Register("quest.advanceTimers", "Brings a quest's timers forward so they fire ticksAhead ticks from now. which: 'delay' (enabled QuestPart_Delay parts), 'acceptance' (the offer's expiry), or 'all'. Mods handle their own values of 'which' through registry.Extend.", ctx =>
        {
            Quest quest = RequireQuest(ctx);
            int ticksAhead = ctx.GetInt("ticksAhead", 30)!.Value;
            int now = Find.TickManager.TicksGame;
            int targetTick = now + ticksAhead;
            string which = ctx.GetString("which", "next")!.ToLowerInvariant();
            int updated = 0;
            if (which is "delay" or "all")
            {
                foreach (var delay in quest.PartsListForReading.OfType<QuestPart_Delay>())
                {
                    if (delay.State != QuestPartState.Enabled || delay.TicksLeft <= ticksAhead) continue;
                    delay.delayTicks = Math.Max(0, delay.delayTicks - (delay.TicksLeft - ticksAhead));
                    updated++;
                }
            }
            if ((which is "acceptance" or "all") && quest.State == QuestState.NotYetAccepted && quest.acceptanceExpireTick > targetTick)
            {
                quest.acceptanceExpireTick = targetTick;
                updated++;
            }
            return new { questId = quest.id, targetTick, updated };
        }, Int("questId", "Quest id.", true), Int("ticksAhead", "Ticks from now (default 30)."), Str("which", "delay, acceptance, all, or a mod-defined value."));

        registry.Register("world.questSites", "Lists quest Site world objects: id, parts, tile, layer, travel distance (and straight-line distance) from the current map and timeout.", _ =>
        {
            PlanetTile origin = Find.CurrentMap?.Tile ?? PlanetTile.Invalid;
            var sites = Find.WorldObjects.Sites.Select(site => new
            {
                id = site.ID,
                label = site.Label,
                tileId = site.Tile.tileId,
                layer = site.Tile.LayerDef?.defName,
                distance = origin.Valid ? Find.WorldGrid.TraversalDistanceBetween(origin, site.Tile, passImpassable: false, maxDist: 500) : -1,
                // As the crow flies: what vanilla's site finder ranges over. The walk can be much longer.
                straightDistance = origin.Valid && origin.Layer == site.Tile.Layer ? Find.WorldGrid.ApproxDistanceInTiles(origin, site.Tile) : -1f,
                originMap = Find.CurrentMap?.Parent?.Label,
                hasMap = site.HasMap,
                timeoutTicks = site.HasWorldObjectTimeout ? site.WorldObjectTimeoutTicksLeft : -1,
                parts = site.parts.Select(p => new { def = p.def.defName, threatPoints = p.parms?.threatPoints ?? 0f, things = p.things?.Count ?? 0 }).ToList(),
            }).ToList();
            return new { sites };
        });

        registry.Register("world.enterSite", "Generates (or returns) the map of quest Site siteId, as if a caravan had arrived, and returns its mapIndex. A site's map is removed when no colonist is on it, so by default a drafted colonist (rescuerId) is spawned at the map edge.", ctx =>
        {
            int id = ctx.RequireInt("siteId");
            Site site = Find.WorldObjects.Sites.FirstOrDefault(s => s.ID == id)
                ?? throw new BridgeCommandException("NO_SITE", $"No site with id {id}.");
            Map map = GetOrGenerateMapUtility.GetOrGenerateMap(site.Tile, site.def);
            int rescuerId = -1;
            if (ctx.GetBool("withRescuer", true) && !map.mapPawns.FreeColonistsSpawned.Any())
            {
                Pawn rescuer = PawnGenerator.GeneratePawn(PawnKindDefOf.Colonist, Faction.OfPlayer);
                if (!CellFinder.TryFindRandomEdgeCellWith(c => c.Standable(map) && !c.Fogged(map), map, CellFinder.EdgeRoadChance_Neutral, out IntVec3 edge))
                    edge = CellFinder.RandomClosewalkCellNear(map.Center, map, map.Size.x / 2);
                GenSpawn.Spawn(rescuer, edge, map);
                if (rescuer.drafter != null) rescuer.drafter.Drafted = true;
                rescuerId = rescuer.thingIDNumber;
            }
            if (ctx.GetBool("current", false)) Current.Game.CurrentMap = map;
            return new { mapIndex = Find.Maps.IndexOf(map), tileId = map.Tile.tileId, size = map.Size.x, rescuerId };
        }, Int("siteId", "Site world object id (see world.questSites).", true), Bool("withRescuer", "Spawn a drafted colonist if none is there (default true)."),
           Bool("current", "Switch the view to the map."));

        registry.Register("world.mapIndexOfTile", "The current index of the map on world tile tileId (indices shift when a map is removed), or -1.", ctx =>
        {
            int tileId = ctx.RequireInt("tileId");
            return new { mapIndex = Find.Maps.FindIndex(m => m.Tile.tileId == tileId) };
        }, Int("tileId", "World tile id.", true));

        registry.Register("world.sites", "From the map's tile: world objects on space layers (stations, asteroids) with distance and the fuel a passenger shuttle needs, and sample surface tiles below.", ctx =>
        {
            Map map = ctx.RequireMap();
            PlanetTile origin = map.Tile;
            Building_PassengerShuttle? shuttle = OdysseyCommands.FirstShuttle(map);
            float fuelLevel = ctx.GetFloat("fuelLevel", shuttle?.FuelLevel ?? 400f)!.Value;

            (float fuel, int maxDist) Cost(int dist, PlanetLayer layer) => shuttle != null
                ? (shuttle.LaunchableComp.FuelNeededToLaunchAtDist(dist, layer), shuttle.LaunchableComp.MaxLaunchDistanceAtFuelLevel(fuelLevel, layer))
                : (dist * 3f, 62);

            var orbitSites = new List<(int dist, object row)>();
            foreach (WorldObject wo in Find.WorldObjects.AllWorldObjects)
            {
                if (wo.Tile == origin || wo.Tile.LayerDef?.isSpace != true) continue;
                int dist = Find.WorldGrid.TraversalDistanceBetween(origin, wo.Tile, passImpassable: true, maxDist: 500, canTraverseLayers: true);
                var (fuelNeeded, maxDist) = Cost(dist, wo.Tile.Layer);
                orbitSites.Add((dist, new
                {
                    id = wo.ID,
                    defName = wo.def.defName,
                    label = wo.LabelShort,
                    tileId = wo.Tile.tileId,
                    layerId = wo.Tile.Layer.LayerID,
                    distance = dist,
                    fuelNeeded,
                    reachable = dist >= 0 && dist <= maxDist && fuelNeeded <= fuelLevel
                }));
            }

            var surfaceSamples = new List<object>();
            PlanetLayer? surfaceLayer = Find.WorldGrid.Surface;
            if (surfaceLayer != null)
            {
                PlanetTile closest = surfaceLayer.GetClosestTile_NewTemp(origin);
                if (closest.Valid)
                {
                    var tiles = new List<PlanetTile> { closest };
                    var neighbors = new List<PlanetTile>();
                    surfaceLayer.GetTileNeighbors(closest, neighbors);
                    tiles.AddRange(neighbors.Take(8));
                    foreach (PlanetTile st in tiles)
                    {
                        if (Find.World.Impassable(st)) continue;
                        int dist = Find.WorldGrid.TraversalDistanceBetween(origin, st, passImpassable: true, maxDist: 500, canTraverseLayers: true);
                        var (fuelNeeded, maxDist) = Cost(dist, st.Layer);
                        surfaceSamples.Add(new
                        {
                            tileId = st.tileId,
                            layerId = st.Layer.LayerID,
                            biome = st.Tile?.PrimaryBiome?.defName,
                            distance = dist,
                            fuelNeeded,
                            reachable = dist >= 0 && dist <= maxDist && fuelNeeded <= fuelLevel
                        });
                    }
                }
            }

            return new
            {
                originTileId = origin.tileId,
                originLayer = origin.LayerDef?.defName,
                fuelLevel,
                orbitSiteCount = orbitSites.Count,
                orbitSites = orbitSites.OrderBy(o => o.dist).Take(15).Select(o => o.row).ToList(),
                surfaceSampleCount = surfaceSamples.Count,
                surfaceSamples = surfaceSamples.Take(8).ToList()
            };
        }, Num("fuelLevel", "Fuel to assume (default: the map's first passenger shuttle, else 400)."), MapIndex);
    }

    private static void Accept(Quest quest, Map? map)
    {
        foreach (var choice in quest.PartsListForReading.OfType<QuestPart_Choice>().ToList())
            if (choice.choices.Count > 0) choice.Choose(choice.choices[0]);
        Pawn? accepter = map?.mapPawns.FreeColonistsSpawned.FirstOrDefault();
        quest.Accept(accepter);
    }

    private static Quest RequireQuest(CommandContext ctx)
    {
        int questId = ctx.RequireInt("questId");
        return Find.QuestManager.QuestsListForReading.FirstOrDefault(q => q.id == questId)
               ?? throw new BridgeCommandException("QUEST_NOT_FOUND", $"Quest #{questId} not found.");
    }

    private static Faction RequireFaction(CommandContext ctx)
    {
        string key = ctx.RequireString("faction");
        var all = Find.FactionManager.AllFactionsListForReading;
        Faction? f = int.TryParse(key, out int id)
            ? all.FirstOrDefault(x => x.loadID == id)
            : all.FirstOrDefault(x => string.Equals(x.def.defName, key, System.StringComparison.OrdinalIgnoreCase));
        return f ?? throw new BridgeCommandException("FACTION_NOT_FOUND", $"No faction '{key}'.");
    }
}
