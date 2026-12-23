using System;
using System.IO;
using System.Linq;
using RimWorld;
using RimWorld.Planet;
using SolarWeb.RimTestBridge.Core;
using Verse;
using Verse.Profile;
using static SolarWeb.RimTestBridge.Core.BridgeParam;

namespace SolarWeb.RimTestBridge.Commands;

internal static class SystemCommands
{
    public static void Register(BridgeCommandRegistry registry)
    {
        registry.Register("sys.ping", "Returns basic liveness and current game tick.", _ => new
        {
            pong = true,
            pid = Environment.ProcessId,
            programState = Current.ProgramState.ToString(),
            ticksGame = Current.ProgramState == ProgramState.Playing ? Find.TickManager?.TicksGame : (int?)null
        });

        registry.Register("sys.status", "Returns detailed runtime, scene, tick, and mod status.", _ =>
        {
            bool playing = Current.ProgramState == ProgramState.Playing;
            return new
            {
                pid = Environment.ProcessId,
                port = BridgeBootstrap.ActivePort,
                scene = GenScene.InPlayScene ? "Play" : (GenScene.InEntryScene ? "Entry" : "Other"),
                programState = Current.ProgramState.ToString(),
                inLongEvent = LongEventHandler.AnyEventNowOrWaiting,
                devMode = Prefs.DevMode,
                averageFrameTimeMs = Root.AverageFrameTime,
                ticksGame = playing ? Find.TickManager?.TicksGame : (int?)null,
                timeSpeed = playing ? Find.TickManager?.CurTimeSpeed.ToString() : null,
                paused = playing ? Find.TickManager?.Paused : (bool?)null,
                mapCount = playing ? (Find.Maps?.Count ?? 0) : 0,
                activeMods = ModsConfig.ActiveModsInLoadOrder.Select(m => m.PackageId).ToList()
            };
        });

        registry.Register("sys.longEvents", "What LongEventHandler is busy with: the current event (text, action, async thread, level load), the queue, and the pending toExecuteWhenFinished actions. For diagnosing a game stuck with inLongEvent true.", _ => LongEventDiagnostics.Snapshot());

        registry.Register("sys.listCommands", "Lists registered commands (same as bridge.commands). detail: categories | compact | full.",
            ctx => ctx.Registry.Describe(ctx.GetString("filter"), ctx.GetString("detail")),
            Str("filter", "Substring of command name or description, or exact command name."),
            Str("detail", "categories, compact, or full (default: categories if unfiltered, compact if filtered, full on exact match)."));

        registry.Register("sys.shutdown", "Requests a clean RimWorld shutdown.", _ =>
        {
            // Deferred a few frames so this response reaches the client before the socket closes.
            BridgeBootstrap.RequestShutdown(frames: 10);
            return new { shuttingDown = true };
        });

        registry.RegisterAsync("game.waitIdle", "Waits until LongEventHandler has no active or queued events.", _ =>
            new PredicateContinuation(
                () => !LongEventHandler.AnyEventNowOrWaiting,
                () => new
                {
                    programState = Current.ProgramState.ToString(),
                    inLongEvent = false,
                    mapCount = Current.ProgramState == ProgramState.Playing ? (Find.Maps?.Count ?? 0) : 0
                }));

        registry.RegisterAsync("game.quickTest", "Starts a new colony map and waits until Playing. With no options it is vanilla quick-test; scenario, seed, biome, storyteller or difficulty generate a world with those settings.", ctx =>
        {
            int? mapSize = ctx.GetInt("mapSize");
            string? seed = ctx.GetString("seed");
            string? scenarioDefName = ctx.GetString("scenario");
            string? biomeDefName = ctx.GetString("biome");
            bool pauseOnLoad = ctx.GetBool("pauseOnLoad", true);
            bool runScenarioHooks = ctx.GetBool("runScenarioHooks", true);
            StorytellerDef? storytellerDef = ctx.GetDef<StorytellerDef>("storyteller");
            DifficultyDef? difficultyDef = ctx.GetDef<DifficultyDef>("difficulty");

            // Starting a game while another is loading (e.g. the -quicktest launch flag) runs two
            // InitNewGame calls back to back and corrupts the second.
            // Queuing behind the startup load is fine (the new game starts once mods are loaded); queuing
            // behind a game that is being created or loaded is not.
            if (LongEventHandler.AnyEventNowOrWaiting && Current.Game != null && Current.ProgramState != ProgramState.Playing)
                throw new BridgeCommandException("BUSY", "A game is being created or loaded. Wait for it (e.g. game.waitIdle) before starting another.");
            // With -quicktest the entry scene switches to Play on its own (QuickStarter), between long events.
            if (GenCommandLine.CommandLineArgPassed("quicktest") && GenScene.InEntryScene && Current.ProgramState != ProgramState.Playing
                && HarmonyLib.AccessTools.Field(typeof(QuickStarter), "quickStarted")?.GetValue(null) is bool started
                && (!started || Find.Maps == null || Find.Maps.Count == 0) && !BridgeBootstrap.EverPlaying)
                throw new BridgeCommandException("BUSY", "The game was launched with -quicktest and is still starting that game. Wait until it is Playing.");

            LongEventHandler.QueueLongEvent(() =>
            {
                if (Current.Game != null)
                {
                    Current.Game.Dispose();
                    MemoryUtility.ClearAllMapsAndWorld();
                    Current.Game = null;
                }

                if (!string.IsNullOrWhiteSpace(scenarioDefName) || !string.IsNullOrWhiteSpace(seed) || !string.IsNullOrWhiteSpace(biomeDefName)
                    || storytellerDef != null || difficultyDef != null)
                {
                    ScenarioDef scenDef = !string.IsNullOrWhiteSpace(scenarioDefName)
                        ? (DefDatabase<ScenarioDef>.GetNamedSilentFail(scenarioDefName)
                            ?? throw new BridgeCommandException("UNKNOWN_DEF", $"ScenarioDef '{scenarioDefName}' not found."))
                        : ScenarioDefOf.Crashlanded;

                    Current.ProgramState = ProgramState.Entry;
                    Game.ClearCaches();
                    Current.Game = new Game();
                    Current.Game.InitData = new GameInitData();
                    Current.Game.Scenario = scenDef.scenario;
                    Find.Scenario.PreConfigure();
                    // The new-game UI builds the scenario's config page chain before anything else, and
                    // mods arm their start sequences from it: Save Our Ship 2 postfixes
                    // Scenario.GetFirstConfigPage to flag a start-in-space or load-ship scenario, and that
                    // flag is what swaps the planet map for its ship map. Vanilla only constructs the
                    // pages here (nothing opens), so building and discarding the chain is side-effect free.
                    if (runScenarioHooks)
                        Find.Scenario.GetFirstConfigPage();
                    Current.Game.storyteller = new Storyteller(storytellerDef ?? StorytellerDefOf.Cassandra, difficultyDef ?? DifficultyDefOf.Rough);
                    Current.Game.World = WorldGenerator.GenerateWorld(
                        0.3f,
                        string.IsNullOrWhiteSpace(seed) ? GenText.RandomSeedString() : seed,
                        OverallRainfall.Normal,
                        OverallTemperature.Normal,
                        OverallPopulation.Normal,
                        LandmarkDensity.Normal);

                    if (!string.IsNullOrWhiteSpace(biomeDefName))
                    {
                        BiomeDef targetBiome = DefDatabase<BiomeDef>.GetNamedSilentFail(biomeDefName)
                            ?? throw new BridgeCommandException("UNKNOWN_DEF", $"BiomeDef '{biomeDefName}' not found.");

                        PlanetTile matched = PlanetTile.Invalid;
                        PlanetTile fallback = PlanetTile.Invalid;
                        PlanetLayer? preferredLayer = Find.GameInitData.startingTile.Valid
                            ? Find.GameInitData.startingTile.Layer
                            : Find.WorldGrid.Surface;

                        foreach (PlanetLayer layer in Find.WorldGrid.PlanetLayers.Values
                            .OrderByDescending(l => l == preferredLayer))
                        {
                            for (int i = 0; i < layer.TilesCount; i++)
                            {
                                var pt = new PlanetTile(i, layer);
                                var tile = layer[i];
                                if (tile.PrimaryBiome == targetBiome && TileFinder.IsValidTileForNewSettlement(pt))
                                {
                                    if (!fallback.Valid) fallback = pt;
                                    if (tile.Mutators == null || !tile.Mutators.Any())
                                    {
                                        matched = pt;
                                        break;
                                    }
                                }
                            }
                            if (matched.Valid) break;
                        }
                        if (!matched.Valid) matched = fallback;

                        if (!matched.Valid)
                            throw new BridgeCommandException("BIOME_TILE_NOT_FOUND", $"No valid settleable tile found for biome '{biomeDefName}'.");

                        Find.GameInitData.startingTile = matched;
                    }
                    else if (!Find.GameInitData.startingTile.Valid)
                    {
                        // A seeded world should always start on the same tile (and so the same biome,
                        // date and weather). Unseeded, the pick drew on whatever Rand state world
                        // generation left behind and changed from run to run.
                        if (!string.IsNullOrWhiteSpace(seed)) Rand.PushState(GenText.StableStringHash(seed));
                        try { Find.GameInitData.ChooseRandomStartingTile(); }
                        finally { if (!string.IsNullOrWhiteSpace(seed)) Rand.PopState(); }
                    }

                    Find.GameInitData.mapSize = mapSize is >= 50 ? mapSize.Value : 250;
                    if (ModsConfig.IdeologyActive)
                        Find.Scenario.PostIdeoChosen();
                }
                else
                {
                    Root_Play.SetupForQuickTestPlay();

                    if (mapSize.HasValue && mapSize.Value >= 50)
                    {
                        Find.GameInitData.mapSize = mapSize.Value;
                    }
                }

                Find.GameInitData.PrepForMapGen();
                Find.Scenario.PreMapGenerate();
            }, "Play", "GeneratingMap", doAsynchronously: true, GameAndMapInitExceptionHandlers.ErrorWhileGeneratingMap);

            bool sawLongEvent = false;
            return new PredicateContinuation(
                () =>
                {
                    if (LongEventHandler.AnyEventNowOrWaiting)
                    {
                        sawLongEvent = true;
                        return false;
                    }
                    return sawLongEvent && Current.ProgramState == ProgramState.Playing && Find.CurrentMap != null;
                },
                () =>
                {
                    if (pauseOnLoad && Find.TickManager != null)
                        Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;

                    var map = Find.CurrentMap!;
                    return new
                    {
                        ready = true,
                        ticksGame = Find.TickManager?.TicksGame ?? 0,
                        mapIndex = Find.Maps.IndexOf(map),
                        mapSize = new { x = map.Size.x, z = map.Size.z },
                        biome = map.Biome?.defName,
                        planetLayer = map.Tile.LayerDef?.defName,
                        tile = map.Tile.tileId
                    };
                });
        }, Int("mapSize", "Map size (>= 50)."), Str("seed", "World seed."), Str("scenario", "ScenarioDef (default Crashlanded when other options are set)."),
           Str("biome", "BiomeDef for the starting tile."), Str("storyteller", "StorytellerDef (default Cassandra)."), Str("difficulty", "DifficultyDef (default Rough)."),
           Bool("pauseOnLoad", "Pause once loaded (default true)."),
           Bool("runScenarioHooks", "With scenario/seed/biome options: build the scenario's config page chain as the new-game UI does, so mods that arm their start from Scenario.GetFirstConfigPage (Save Our Ship 2's space starts) run (default true)."));
        registry.RegisterAlias("game.newGame", "game.quickTest");

        registry.RegisterAsync("game.loadSave", "Loads a save game by file name (without .rws) and waits until Playing.", ctx =>
        {
            string saveName = ctx.RequireString("name");
            string filePath = GenFilePaths.FilePathForSavedGame(saveName);
            if (!File.Exists(filePath))
                throw new BridgeCommandException("SAVE_NOT_FOUND", $"Save file not found: {filePath}");

            GameDataSaveLoader.LoadGame(saveName);
            bool sawLongEvent = false;

            return new PredicateContinuation(
                () =>
                {
                    if (LongEventHandler.AnyEventNowOrWaiting)
                    {
                        sawLongEvent = true;
                        return false;
                    }
                    return sawLongEvent && Current.ProgramState == ProgramState.Playing && Find.CurrentMap != null;
                },
                () => new
                {
                    loaded = saveName,
                    ticksGame = Find.TickManager?.TicksGame ?? 0,
                    mapCount = Find.Maps.Count
                });
        });

        registry.Register("game.save", "Saves the current game under the specified file name.", ctx =>
        {
            if (Current.ProgramState != ProgramState.Playing)
                throw new BridgeCommandException("NOT_PLAYING", "Cannot save when not in Playing state.");

            string saveName = ctx.RequireString("name");
            GameDataSaveLoader.SaveGame(saveName);
            return new
            {
                saved = saveName,
                path = GenFilePaths.FilePathForSavedGame(saveName)
            };
        });

        registry.RegisterAsync("game.mainMenu", "Returns to the Entry main menu scene.", _ =>
        {
            GenScene.GoToMainMenu();
            return new PredicateContinuation(
                () => GenScene.InEntryScene && !LongEventHandler.AnyEventNowOrWaiting,
                () => new { scene = "Entry", programState = Current.ProgramState.ToString() });
        });
    }

    internal sealed class PredicateContinuation : IFrameContinuation
    {
        private readonly Func<bool> isDone;
        private readonly Func<object?> resultFactory;

        public PredicateContinuation(Func<bool> isDone, Func<object?> resultFactory)
        {
            this.isDone = isDone;
            this.resultFactory = resultFactory;
        }

        public bool Step(out object? result)
        {
            if (isDone())
            {
                result = resultFactory();
                return true;
            }
            result = null;
            return false;
        }
    }
}
