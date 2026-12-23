using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using RimWorld;
using SolarWeb.RimTestBridge.Core;
using Verse;
using Verse.AI.Group;
using static SolarWeb.RimTestBridge.Core.BridgeParam;

namespace SolarWeb.RimTestBridge.Commands;

/// <summary>
/// Reusable test maps. <c>map.captureBaseline</c> records a freshly generated map's terrain, clock and
/// weather; <c>map.resetForTest</c> wipes the map back to that baseline as a blank map — every thing
/// destroyed, no roofs, zones, designations, lords or conditions, the as-generated terrain, the
/// baseline tick and weather, and a seeded <see cref="Rand"/> — so every test on it starts from the
/// same state whether it runs first or fiftieth.
/// </summary>
internal static class TestMapCommands
{
    private sealed class Baseline
    {
        public Game Game = null!;
        public int TicksGame;
        public TerrainDef?[] Top = Array.Empty<TerrainDef?>();
        public TerrainDef?[] Under = Array.Empty<TerrainDef?>();
        public float[] Snow = Array.Empty<float>();
        public WeatherDef Weather = WeatherDefOf.Clear;
        public int NextThingID;
        // Indestructible things the map was generated with (geysers, ...): the wipe keeps these and only these.
        public HashSet<Thing> Indestructible = new();
    }

    private static readonly AccessTools.FieldRef<UniqueIDsManager, int> NextThingIdRef =
        AccessTools.FieldRefAccess<UniqueIDsManager, int>("nextThingID");

    private static readonly Dictionary<int, Baseline> Baselines = new();

    private static readonly AccessTools.FieldRef<TerrainGrid, TerrainDef[]> UnderGridRef =
        AccessTools.FieldRefAccess<TerrainGrid, TerrainDef[]>("underGrid");

    private static Baseline? BaselineFor(Map map)
    {
        if (!Baselines.TryGetValue(map.uniqueID, out var b)) return null;
        if (!ReferenceEquals(b.Game, Current.Game)) { Baselines.Remove(map.uniqueID); return null; }
        return b;
    }

    public static void Register(BridgeCommandRegistry registry)
    {
        registry.Register("map.captureBaseline", "Records the map's terrain, snow, clock and weather as the state map.resetForTest restores. Call once, right after the map is generated.", ctx =>
        {
            Map map = ctx.RequireMap();
            int n = map.cellIndices.NumGridCells;
            var b = new Baseline
            {
                Game = Current.Game,
                TicksGame = Find.TickManager.TicksGame,
                Top = (TerrainDef?[])map.terrainGrid.topGrid.Clone(),
                Under = (TerrainDef?[])UnderGridRef(map.terrainGrid).Clone(),
                Snow = new float[n],
                Weather = map.weatherManager.curWeather ?? WeatherDefOf.Clear,
                NextThingID = NextThingIdRef(Find.UniqueIDsManager),
                Indestructible = map.listerThings.AllThings.Where(t => t.Spawned && !t.def.destroyable).ToHashSet(),
            };
            for (int i = 0; i < n; i++) b.Snow[i] = map.snowGrid.GetDepth(map.cellIndices.IndexToCell(i));
            Baselines[map.uniqueID] = b;
            return new { mapId = map.uniqueID, ticksGame = b.TicksGame, weather = b.Weather.defName, cells = n };
        }, MapIndex);

        registry.Register("map.resetForTest", "Wipes the map to its captured baseline as a blank map: destroys every thing (pawns included), removes roofs, zones, designations, lords and game conditions, restores the as-generated terrain and snow, rewinds the clock to the baseline tick, restores the baseline weather and seeds Rand.", ctx =>
        {
            Map map = ctx.RequireMap();
            Baseline b = BaselineFor(map)
                ?? throw new BridgeCommandException("NO_BASELINE", $"No baseline captured for map {map.uniqueID} in this game; call map.captureBaseline first.");
            int seed = ctx.GetInt("seed") ?? 0;

            // Lords first: their toils react to pawns despawning.
            foreach (Lord lord in map.lordManager.lords.ToList())
                map.lordManager.RemoveLord(lord);

            int destroyed = 0;
            foreach (Thing t in map.listerThings.AllThings.ToList())
            {
                if (t.Destroyed || !t.Spawned) continue;
                if (t.def.destroyable) t.Destroy(DestroyMode.Vanish);
                // A test-spawned indestructible thing (a geyser) cannot be destroyed but must still go: its
                // ID is handed out again below, and two things sharing one ID break lookups and saves.
                else if (!b.Indestructible.Contains(t)) t.DeSpawn(DestroyMode.Vanish);
                else continue;
                destroyed++;
            }

            // Pawns a test created that outlive the map (a spawned colonist's generated relatives sit in
            // the world) are discarded, so the thing IDs they hold can be handed out again below.
            int worldPawnsDiscarded = 0;
            foreach (Pawn p in Find.WorldPawns.AllPawnsAliveOrDead.ToList())
            {
                if (p.thingIDNumber < b.NextThingID) continue;
                Find.WorldPawns.RemoveAndDiscardPawnViaGC(p);
                worldPawnsDiscarded++;
            }

            foreach (Designation d in map.designationManager.AllDesignations.ToList())
                map.designationManager.RemoveDesignation(d);
            foreach (Zone z in map.zoneManager.AllZones.ToList())
                z.Delete();
            foreach (Area a in map.areaManager.AllAreas.ToList())
            {
                if (a.Mutable) a.Delete();
                else a.Clear();
            }

            int terrainRestored = 0;
            TerrainDef[] under = UnderGridRef(map.terrainGrid);
            for (int i = 0; i < b.Top.Length; i++)
            {
                IntVec3 c = map.cellIndices.IndexToCell(i);
                if (map.roofGrid.RoofAt(i) != null) map.roofGrid.SetRoof(c, null);
                if (map.terrainGrid.TerrainAt(i) != b.Top[i] && b.Top[i] != null)
                {
                    map.terrainGrid.SetTerrain(c, b.Top[i]!);
                    terrainRestored++;
                }
                if (under[i] != b.Under[i])
                {
                    under[i] = b.Under[i]!;
                    map.events.Notify_TerrainChanged(c);
                }
                if (Math.Abs(map.snowGrid.GetDepth(c) - b.Snow[i]) > 1e-4f)
                    map.snowGrid.SetDepth(c, b.Snow[i]);
            }
            map.roofCollapseBuffer.Clear();
            map.fogGrid.ClearAllFog();
            // Rooms are rebuilt lazily; settle them now so anything reading map.regionGrid (mods'
            // atmosphere topology) sees the empty, roofless map rather than the last test's rooms.
            map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();

            foreach (GameCondition gc in map.gameConditionManager.ActiveConditions.ToList()) gc.End();
            foreach (GameCondition gc in Find.World.gameConditionManager.ActiveConditions.ToList()) gc.End();

            // Rewind before the weather so its age and sky caches are computed against the baseline clock.
            Find.TickManager.DebugSetTicksGame(b.TicksGame);
            // Tile temperatures cache until an absolute tick; after a rewind that tick is in the future
            // and the cache would keep serving the last test's later temperature.
            Find.World.tileTemperatures.ClearCaches();
            // Deadlines and caches kept as absolute ticks would now lie in the future. A "force normal
            // speed until" set late in the last test held every later test at 1x speed when unpaused.
            AccessTools.Field(typeof(TimeSlower), "forceNormalSpeedUntil").SetValue(Find.TickManager.slower, 0);
            AccessTools.Field(typeof(TickManager), "lastNothingHappeningCheckTick").SetValue(Find.TickManager, -1);
            // The pathfinder skips its data refresh when lastGatherTick equals the current tick. After
            // a rewind the new test reaches the old test's tick numbers, so a refresh was skipped and an
            // allowed area made since then was missing (KeyNotFoundException in AreaSource). -1 forces
            // a full recompute on the next path request.
            AccessTools.Field(typeof(PathFinderMapData), "lastGatherTick").SetValue(map.pathFinder.MapData, -1);
            // Same pattern: the path jobs' door/pawn/cost-provider lists are rebuilt only when the tick
            // changes, so a repeated tick number handed paths the last test's destroyed doors and pawns.
            AccessTools.Field(typeof(PathFinder), "cachedTick").SetValue(map.pathFinder, -1);
            AccessTools.Field(typeof(ExitMapGrid), "lastCheckedMapTick").SetValue(map.exitMapGrid, -99999);
            map.windManager.WindManagerTick(); // its speed is cached from the last tick run
            var wm = map.weatherManager;
            wm.TransitionTo(b.Weather);
            wm.lastWeather = b.Weather;
            wm.curWeatherAge = 4000; // past the transition: fully settled

            // Things tick on intervals staggered by a hash of their ID (IsHashIntervalTick). IDs kept
            // climbing from test to test, so the same rig updated at a different phase each time;
            // handing out the baseline's IDs again makes every test's things tick in step.
            // Never below an ID still in use on the map (something the wipe could not remove).
            int nextId = b.NextThingID;
            foreach (Thing t in map.listerThings.AllThings)
                if (t.thingIDNumber >= nextId) nextId = t.thingIDNumber + 1;
            NextThingIdRef(Find.UniqueIDsManager) = nextId;

            // Seeded and fenced: frame-time draws between this test's commands must not shift its rolls.
            DeterministicRand.Seed((uint)seed);

            return new
            {
                mapId = map.uniqueID,
                destroyed,
                worldPawnsDiscarded,
                terrainRestored,
                ticksGame = Find.TickManager.TicksGame,
                weather = wm.curWeather.defName,
                outdoorTempC = Math.Round(map.mapTemperature.OutdoorTemp, 3),
                seed
            };
        }, Int("seed", "Seed for Verse.Rand after the wipe (default 0)."), MapIndex);
    }
}
