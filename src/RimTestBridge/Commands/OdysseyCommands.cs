using System;
using System.Linq;
using RimWorld;
using RimWorld.Planet;
using SolarWeb.RimTestBridge.Core;
using Verse;
using static SolarWeb.RimTestBridge.Core.BridgeParam;

namespace SolarWeb.RimTestBridge.Commands;

/// <summary>Odyssey travel: passenger shuttles (<c>shuttle.*</c>) and gravships (<c>gravship.*</c>).</summary>
internal static class OdysseyCommands
{
    internal static Building_PassengerShuttle? FirstShuttle(Map map)
    {
        ThingDef? def = DefDatabase<ThingDef>.GetNamedSilentFail("PassengerShuttle");
        return def == null ? null : map.listerThings.ThingsOfDef(def).OfType<Building_PassengerShuttle>().FirstOrDefault();
    }

    private static void RequireOdyssey()
    {
        if (!ModsConfig.OdysseyActive)
            throw new BridgeCommandException("ODYSSEY_INACTIVE", "Odyssey DLC is not active.");
    }

    public static void Register(BridgeCommandRegistry registry)
    {
        registry.Register("shuttle.inspect", "A passenger shuttle's faction, fuel, launch readiness, load and range (thingId, or the map's first PassengerShuttle).", ctx =>
        {
            RequireOdyssey();
            Map map = ctx.RequireMap();
            Building_PassengerShuttle shuttle = (ctx.Has("thingId") ? ctx.RequireThing(map) as Building_PassengerShuttle : FirstShuttle(map))
                ?? throw new BridgeCommandException("NO_SHUTTLE", "No Building_PassengerShuttle found on map.");

            var launchable = shuttle.LaunchableComp;
            var refuelable = shuttle.RefuelableComp;
            AcceptanceReport canLaunch = launchable.CanLaunch();
            float fuel = refuelable?.Fuel ?? 0f;
            PlanetLayer? orbitLayer = Find.WorldGrid.PlanetLayers.Values.FirstOrDefault(l => l.Def.isSpace);
            PlanetLayer? surfaceLayer = Find.WorldGrid.Surface;

            return new
            {
                thingId = shuttle.thingIDNumber,
                defName = shuttle.def.defName,
                faction = shuttle.Faction?.def?.defName,
                isPlayerFaction = shuttle.Faction == Faction.OfPlayer,
                pos = new { x = shuttle.Position.x, z = shuttle.Position.z },
                fuel,
                maxFuel = refuelable?.Props.fuelCapacity ?? 0f,
                minFuelCost = launchable.Props.minFuelCost,
                canLaunch = canLaunch.Accepted,
                cannotLaunchReason = canLaunch.Reason,
                loadedCount = shuttle.TransporterComp?.innerContainer?.Count ?? 0,
                maxLaunchDistanceOrbit = orbitLayer != null ? launchable.MaxLaunchDistanceAtFuelLevel(fuel, orbitLayer) : -1,
                maxLaunchDistanceSurface = surfaceLayer != null ? launchable.MaxLaunchDistanceAtFuelLevel(fuel, surfaceLayer) : -1
            };
        }, Int("thingId", "The shuttle (default: first PassengerShuttle on the map)."), MapIndex);

        registry.Register("shuttle.loadAndLaunch", "Loads a pawn into a player-owned passenger shuttle and launches it to a PlanetTile (tileId, layerId). Lands on a Site as a visit, elsewhere as a caravan.", ctx =>
        {
            RequireOdyssey();
            Map map = ctx.RequireMap();
            Thing shuttleThing = ctx.RequireThing(map);
            if (shuttleThing is not Building_PassengerShuttle shuttle)
                throw new BridgeCommandException("NOT_SHUTTLE", $"Thing #{shuttleThing.thingIDNumber} is not a Building_PassengerShuttle.");
            if (shuttle.Faction != Faction.OfPlayer)
                throw new BridgeCommandException("NOT_PLAYER_FACTION", "Shuttle is not owned by the player.");

            Pawn pawn = ctx.RequirePawn(map);
            int targetTileId = ctx.RequireInt("tileId");
            int targetLayerId = ctx.GetInt("layerId", map.Tile.Layer.LayerID)!.Value;
            var destTile = new PlanetTile(targetTileId, targetLayerId);
            if (!destTile.Valid)
                throw new BridgeCommandException("INVALID_TILE", $"Invalid destination PlanetTile ({targetTileId}, layer {targetLayerId}).");

            var transporter = shuttle.TransporterComp;
            if (!transporter.LoadingInProgressOrReadyToLaunch)
                transporter.groupID = Find.UniqueIDsManager.GetNextTransporterGroupID();
            if (pawn.Spawned) pawn.DeSpawn(DestroyMode.Vanish);
            if (!transporter.innerContainer.TryAddOrTransfer(pawn, canMergeWithExistingStacks: false))
                throw new BridgeCommandException("LOAD_FAILED", $"Failed to load pawn #{pawn.thingIDNumber} into shuttle.");

            float? refuelTo = ctx.GetFloat("refuelTo");
            if (refuelTo.HasValue && shuttle.FuelLevel < refuelTo.Value)
                shuttle.RefuelableComp.Refuel(refuelTo.Value - shuttle.FuelLevel);

            AcceptanceReport canLaunch = shuttle.LaunchableComp.CanLaunch();
            if (!canLaunch.Accepted)
                throw new BridgeCommandException("CANNOT_LAUNCH", $"Shuttle cannot launch: {canLaunch.Reason}");

            float fuelBefore = shuttle.FuelLevel;
            TransportersArrivalAction arrivalAction = new TransportersArrivalAction_LandInSpecificCell(map.Parent, shuttle.Position);
            if (destTile != map.Tile)
            {
                arrivalAction = Find.WorldObjects.AllWorldObjects.FirstOrDefault(w => w.Tile == destTile) is Site site
                    ? new TransportersArrivalAction_VisitSite(site, PawnsArrivalModeDefOf.EdgeDrop)
                    : new TransportersArrivalAction_FormCaravan("MessageShuttleArrived");
            }
            shuttle.LaunchableComp.TryLaunch(destTile, arrivalAction);

            return new { launched = true, shuttleThingId = shuttle.thingIDNumber, pawnId = pawn.thingIDNumber, fuelBefore, destTileId = targetTileId, destLayerId = targetLayerId };
        }, Int("thingId", "The shuttle.", true), Int("pawnId", "Pawn to load.", true), Int("tileId", "Destination tile.", true),
           Int("layerId", "Destination layer (default: this map's)."), Num("refuelTo", "Top the fuel up to this level first."), MapIndex);

        registry.Register("gravship.setSubstructure", "Lays Substructure foundation across a rect (x1, z1, x2, z2) so a grav engine sees the ship footprint.", ctx =>
        {
            RequireOdyssey();
            Map map = ctx.RequireMap();
            int count = 0;
            foreach (IntVec3 c in ctx.RequireRect(map))
            {
                // A foundation can only go on bare ground: strip any floor (ruins, built tiles) first,
                // or SetFoundation refuses the cell and the ship has holes in it.
                for (int guard = 0; guard < 4 && map.terrainGrid.UnderTerrainAt(c) != null; guard++)
                    map.terrainGrid.RemoveTopLayer(c, doLeavings: false);
                map.terrainGrid.SetFoundation(c, TerrainDefOf.Substructure);
                count++;
            }
            map.substructureGrid.MarkDirty();
            foreach (var eng in map.listerThings.ThingsOfDef(ThingDefOf.GravEngine).OfType<Building_GravEngine>())
                eng.ForceSubstructureDirty();
            return new { count };
        }, Int("x1", "Corner x.", true), Int("z1", "Corner z.", true), Int("x2", "Opposite corner x.", true), Int("z2", "Opposite corner z.", true), MapIndex);

        registry.Register("gravship.launch", "Launches a gravship from a grav engine (thingId) to tileId/layerId, or to a free tile 1-5 tiles away. skipCutscene (default true) travels at once.", ctx =>
        {
            RequireOdyssey();
            Map map = ctx.RequireMap();
            Thing engineThing = ctx.RequireThing(map);
            if (engineThing is not Building_GravEngine engine)
                throw new BridgeCommandException("NOT_GRAVENGINE", $"Thing #{engineThing.thingIDNumber} is not a Building_GravEngine.");

            engine.ForceSubstructureDirty();
            int subCount = engine.ValidSubstructure.Count;
            if (subCount == 0)
                throw new BridgeCommandException("NO_SUBSTRUCTURE", "The grav engine has no valid substructure cells. Call gravship.setSubstructure first.");

            PlanetTile targetTile = PlanetTile.Invalid;
            if (ctx.GetInt("tileId") is int explicitTileId)
            {
                targetTile = new PlanetTile(explicitTileId, ctx.GetInt("layerId", map.Tile.Layer.LayerID)!.Value);
            }
            else
            {
                var query = new FastTileFinder.TileQueryParams(map.Tile, 1f, 5f, FastTileFinder.LandmarkMode.Any, reachable: false);
                foreach (var c in map.Tile.Layer.FastTileFinder.Query(query))
                {
                    if (c.Valid && c != map.Tile && !Find.World.Impassable(c) && Find.WorldObjects.MapParentAt(c) == null)
                    {
                        targetTile = c;
                        break;
                    }
                }
            }
            if (!targetTile.Valid)
                throw new BridgeCommandException("NO_TARGET_TILE", "Could not find a valid nearby destination tile for the gravship.");

            if (engine.Faction != Faction.OfPlayer) engine.SetFaction(Faction.OfPlayer);
            engine.launchInfo = new LaunchInfo { quality = 1f, doNegativeOutcome = false };

            bool prevCutscenes = Prefs.GravshipCutscenes;
            string? landingRot = ctx.GetString("landingRot");
            PlanetTile originTile = map.Tile;
            try
            {
                if (ctx.GetBool("skipCutscene", true))
                {
                    Prefs.GravshipCutscenes = false;
                    bool hasAnchor = map.listerThings.AnyThingWithDef(ThingDefOf.GravAnchor);
                    Gravship gravship = GravshipUtility.GenerateGravship(engine)
                        ?? throw new BridgeCommandException("GENERATE_GRAVSHIP_FAILED", "GravshipUtility.GenerateGravship returned null.");
                    if (!string.IsNullOrEmpty(landingRot))
                        gravship.Rotation = ctx.GetRot("landingRot");
                    if (!hasAnchor) GravshipUtility.AbandonMap(map);
                    else GravshipUtility.UpdateBillDestinations(map);
                    GravshipUtility.TravelTo(gravship, originTile, targetTile);
                }
                else
                {
                    Find.GravshipController.InitiateTakeoff(engine, targetTile);
                }
            }
            catch (BridgeCommandException) { throw; }
            catch (Exception ex)
            {
                throw new BridgeCommandException("GRAVSHIP_LAUNCH_ERROR", $"{ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}");
            }

            return new
            {
                initiated = true,
                originTileId = originTile.tileId,
                targetTileId = targetTile.tileId,
                targetLayerId = targetTile.Layer.LayerID,
                prevCutscenes,
                validSubstructureCount = subCount
            };
        }, Int("thingId", "The grav engine.", true), Int("tileId", "Destination tile (default: a free tile nearby)."), Int("layerId", "Destination layer."),
           Bool("skipCutscene", "Travel at once without the takeoff cutscene (default true)."), Str("landingRot", "Landing rotation: North, East, South, West."), MapIndex);
    }
}
