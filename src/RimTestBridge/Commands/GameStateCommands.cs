using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using HarmonyLib;
using SolarWeb.RimTestBridge.Core;
using Verse;
using static SolarWeb.RimTestBridge.Core.BridgeParam;

namespace SolarWeb.RimTestBridge.Commands;

/// <summary>Isolation, determinism, snapshots, save round trips, saves and mod list.</summary>
internal static class GameStateCommands
{
    private const string TempSavePrefix = "__RimTestBridge_";

    public static string SnapshotFolder => Path.Combine(GenFilePaths.SaveDataFolderPath, "RimTestBridge", "Snapshots");

    public static void Register(BridgeCommandRegistry registry)
    {
        registry.Register("game.overview", "Compact one-shot snapshot of game state, active map, colonists, open windows, log counts and recent watch events.", ctx =>
        {
            var (_, _, warnings, errors, latestLogSeq) = ctx.LogBuffer.GetCounts(0);
            var windows = Find.WindowStack?.Windows.Reverse().Select(w => w.GetType().Name).ToList() ?? new List<string>();
            if (Current.ProgramState != ProgramState.Playing || Find.Maps == null || Find.Maps.Count == 0)
            {
                return (object)new
                {
                    state = Current.ProgramState.ToString(),
                    inLongEvent = LongEventHandler.AnyEventNowOrWaiting,
                    openWindows = windows,
                    logs = new { warnings, errors, latestSeq = latestLogSeq }
                };
            }

            Map map = ctx.RequireMap();
            int mapIdx = Find.Maps.IndexOf(map);
            var tm = Find.TickManager;
            var colonists = map.mapPawns.FreeColonistsSpawned.Select(p => new
            {
                pawnId = p.thingIDNumber,
                name = p.LabelShort,
                pos = new[] { p.Position.x, p.Position.z },
                job = p.CurJobDef?.defName,
                drafted = p.Drafted ? true : (bool?)null,
                downed = p.Downed ? true : (bool?)null,
                mental = p.MentalStateDef?.defName,
                health = Math.Round(p.health?.summaryHealth?.SummaryHealthPercent ?? 1f, 2)
            }).ToList();

            var recentWatch = BridgeWatch.Since(Math.Max(0, BridgeWatch.LatestSeq - 5))
                .Select(e => new { e.Seq, e.Tick, e.Kind, e.Detail, e.Message })
                .ToList();

            return new
            {
                state = Current.ProgramState.ToString(),
                tick = tm?.TicksGame,
                paused = tm?.Paused,
                speed = tm?.CurTimeSpeed.ToString(),
                mapCount = Find.Maps.Count,
                map = new
                {
                    index = mapIdx,
                    size = new[] { map.Size.x, map.Size.z },
                    biome = map.Biome?.defName,
                    weather = map.weatherManager?.curWeather?.defName,
                    tempC = Math.Round(map.mapTemperature?.OutdoorTemp ?? 0f, 1)
                },
                colonistCount = colonists.Count,
                colonists,
                openWindows = windows.Count > 0 ? windows : null,
                logs = new { warnings, errors, latestSeq = latestLogSeq },
                recentWatch = recentWatch.Count > 0 ? recentWatch : null
            };
        }, MapIndex);

        registry.Register("game.isolation", "Turns off sources of randomness for tests: storyteller, incidents (all), raids, disease, pregnancy, breakdowns, weather (changes), wildlife (spawning). Omitted switches are unchanged; reset=true restores vanilla. Explicit incident.fire still works.", ctx =>
        {
            if (ctx.GetBool("reset", false)) GameIsolation.Reset();
            if (ctx.Has("storyteller")) GameIsolation.StorytellerEnabled = ctx.GetBool("storyteller");
            if (ctx.Has("incidents")) GameIsolation.AllIncidentsEnabled = ctx.GetBool("incidents");
            if (ctx.Has("raids")) GameIsolation.RaidsEnabled = ctx.GetBool("raids");
            if (ctx.Has("disease")) GameIsolation.DiseaseEnabled = ctx.GetBool("disease");
            if (ctx.Has("pregnancy")) GameIsolation.PregnancyEnabled = ctx.GetBool("pregnancy");
            if (ctx.Has("breakdowns")) GameIsolation.BreakdownsEnabled = ctx.GetBool("breakdowns");
            if (ctx.Has("weather")) GameIsolation.WeatherChangesEnabled = ctx.GetBool("weather");
            if (ctx.Has("wildlife")) GameIsolation.WildlifeEnabled = ctx.GetBool("wildlife");
            if (ctx.Has("autosave")) GameIsolation.AutosaveEnabled = ctx.GetBool("autosave");
            if (ctx.GetBool("all", true) == false)
            {
                GameIsolation.StorytellerEnabled = GameIsolation.AllIncidentsEnabled = GameIsolation.RaidsEnabled =
                    GameIsolation.DiseaseEnabled = GameIsolation.WeatherChangesEnabled = GameIsolation.WildlifeEnabled =
                    GameIsolation.PregnancyEnabled = GameIsolation.BreakdownsEnabled = false;
            }
            return GameIsolation.State();
        }, Bool("storyteller", "Storyteller ticks."), Bool("incidents", "Any incident firing."), Bool("raids", "ThreatBig/ThreatSmall incidents."),
           Bool("disease", "Disease incidents."), Bool("pregnancy", "Pawns generated pregnant and lovin' conceiving (Biotech)."), Bool("breakdowns", "Random component breakdowns."), Bool("weather", "Weather changes."), Bool("wildlife", "Wild animal spawning."), Bool("autosave", "Vanilla autosaves (default off when launched with -testbridge)."),
           Bool("all", "false turns every source off."), Bool("reset", "Restore vanilla (everything on) first."));

        registry.Register("game.seed", "Seeds Verse.Rand so following random draws are reproducible (main-thread Rand only).", ctx =>
        {
            int seed = ctx.RequireInt("seed");
            // Fenced from frame-time draws until the next game; see DeterministicRand.
            DeterministicRand.Seed((uint)seed);
            return new { seed, sample = Rand.ValueSeeded(seed) };
        }, Int("seed", "Seed value.", true));

        registry.Register("game.snapshot", "Saves the current game as a named snapshot in the bridge's own folder (not the player's save list).", ctx =>
        {
            RequirePlaying();
            string name = SafeName(ctx.RequireString("name"));
            Directory.CreateDirectory(SnapshotFolder);
            string path = Path.Combine(SnapshotFolder, name + ".rws");
            SaveTo(path);
            return new { name, path, ticksGame = Find.TickManager.TicksGame, bytes = new FileInfo(path).Length };
        }, Str("name", "Snapshot name.", true));

        registry.Register("game.snapshots", "Lists snapshots saved with game.snapshot.", _ =>
        {
            var dir = new DirectoryInfo(SnapshotFolder);
            var list = dir.Exists
                ? dir.GetFiles("*.rws").OrderBy(f => f.Name).Select(f => new { name = Path.GetFileNameWithoutExtension(f.Name), bytes = f.Length, modified = f.LastWriteTimeUtc }).ToList<object>()
                : new List<object>();
            return new { folder = SnapshotFolder, count = list.Count, snapshots = list };
        });

        registry.RegisterAsync("game.restore", "Loads a snapshot saved with game.snapshot and waits until the game is playing.", ctx =>
        {
            string name = SafeName(ctx.RequireString("name"));
            string path = Path.Combine(SnapshotFolder, name + ".rws");
            if (!File.Exists(path)) throw new BridgeCommandException("SNAPSHOT_NOT_FOUND", $"No snapshot '{name}' in {SnapshotFolder}.");
            bool pause = ctx.GetBool("pause", false);
            int? seed = ctx.GetInt("seed");
            return LoadContinuation.FromFile(path, () => new { restored = name, ticksGame = Find.TickManager?.TicksGame ?? 0, mapCount = Find.Maps.Count },
                pause: pause, seed: seed);
        }, Str("name", "Snapshot name.", true),
           Bool("pause", "Pause as loading finishes, before any tick runs (default false: the game keeps its speed)."),
           Int("seed", "Seed Rand (as game.seed) as loading finishes, before any tick runs. With pause, two restores of the same snapshot replay identically."));

        registry.RegisterAsync("game.loadSaveFile", "Loads any .rws file (copied into Saves for the load) and waits until Playing. Returns the errors and warnings logged while it loaded; fails with LOAD_FAILED if the game falls back to the main menu.", ctx =>
        {
            string path = ctx.RequireString("path");
            if (!File.Exists(path)) throw new BridgeCommandException("SAVE_NOT_FOUND", $"No file at {path}.");
            long seq = ctx.LogBuffer.LatestSeq;
            bool pause = ctx.GetBool("pause", false);
            int? seed = ctx.GetInt("seed");
            return LoadContinuation.FromFile(path, () =>
            {
                var logged = ctx.LogBuffer.GetSince(seq).Where(e => e.Level != "Message").ToList();
                return new
                {
                    loaded = Path.GetFileName(path),
                    paused = Find.TickManager?.Paused ?? false,
                    ticksGame = Find.TickManager?.TicksGame ?? 0,
                    mapCount = Find.Maps.Count,
                    errorCount = logged.Count(e => e.Level == "Error"),
                    warningCount = logged.Count(e => e.Level == "Warning"),
                    errors = logged.Where(e => e.Level == "Error").Take(50).Select(e => e.Message).ToList(),
                    warnings = logged.Where(e => e.Level == "Warning").Take(50).Select(e => e.Message).ToList()
                };
            }, seq, ctx.LogBuffer, pause, seed);
        }, Str("path", "Full path to a .rws save.", true),
           Bool("pause", "Pause as loading finishes, before any tick runs (default false: the game keeps its speed)."),
           Int("seed", "Seed Rand (as game.seed) as loading finishes, before any tick runs. With pause, two loads of the same save replay identically."));

        registry.RegisterAsync("game.roundTrip", "Runs queries, saves, reloads, re-runs the queries and returns every difference plus errors logged while loading. queries: [{command, params}].", ctx =>
        {
            RequirePlaying();
            var queries = new List<(string command, JsonElement? p)>();
            if (ctx.TryGetProperty("queries", out var qEl) && qEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var q in qEl.EnumerateArray())
                {
                    string cmd = q.GetProperty("command").GetString() ?? throw new BridgeCommandException("INVALID_PARAM", "query needs command");
                    queries.Add((cmd, q.TryGetProperty("params", out var p) ? p : null));
                }
            }
            double tolerance = ctx.GetFloat("tolerance", 1e-4f)!.Value;
            var ignore = new HashSet<string>(ctx.GetStringList("ignore"), StringComparer.OrdinalIgnoreCase);

            var before = queries.Select(q => ctx.InvokeCommand(q.command, q.p)).ToList();
            string fileName = TempSavePrefix + "roundtrip";
            string path = GenFilePaths.FilePathForSavedGame(fileName);
            long seqBeforeSave = ctx.LogBuffer.LatestSeq;
            SaveTo(path);
            var saveErrors = ctx.LogBuffer.GetSince(seqBeforeSave, "Error");
            int ticksBefore = Find.TickManager.TicksGame;
            long seqBeforeLoad = ctx.LogBuffer.LatestSeq;

            return LoadContinuation.FromSaveName(fileName, () =>
            {
                TryDelete(path);
                var after = queries.Select(q => ctx.InvokeCommand(q.command, q.p)).ToList();
                var diffs = new List<object>();
                for (int i = 0; i < queries.Count; i++)
                {
                    var d = new List<JsonDiff.Difference>();
                    JsonDiff.Compare(before[i], after[i], "$", tolerance, ignore, d);
                    if (d.Count > 0) diffs.Add(new { query = i, command = queries[i].command, differences = d.Take(50).ToList(), total = d.Count });
                }
                var loadErrors = ctx.LogBuffer.GetSince(seqBeforeLoad, "Error");
                return new
                {
                    ok = diffs.Count == 0 && loadErrors.Count == 0 && saveErrors.Count == 0,
                    ticksBefore,
                    ticksAfter = Find.TickManager.TicksGame,
                    queryCount = queries.Count,
                    differingQueries = diffs.Count,
                    diffs,
                    saveErrors = saveErrors.Select(e => e.Message).ToList(),
                    loadErrors = loadErrors.Select(e => e.Message).ToList()
                };
            });
        }, Arr("queries", "[{command, params}] sync commands whose results must survive the round trip."),
           Num("tolerance", "Numeric tolerance for comparisons (default 1e-4)."), Arr("ignore", "JSON property names to skip when comparing."));

        registry.Register("game.listSaves", "Lists the player's save files.", _ =>
        {
            var saves = GenFilePaths.AllSavedGameFiles
                .Where(f => !f.Name.StartsWith(TempSavePrefix, StringComparison.Ordinal))
                .Select(f => new { name = Path.GetFileNameWithoutExtension(f.Name), bytes = f.Length, modified = f.LastWriteTimeUtc })
                .ToList();
            return new { folder = GenFilePaths.SavedGamesFolderPath, count = saves.Count, saves };
        });

        registry.Register("game.mods", "Active mods in load order with packageId, name, version folder, and whether each is official.", _ => new
        {
            gameVersion = RimWorld.VersionControl.CurrentVersionStringWithRev,
            mods = ModsConfig.ActiveModsInLoadOrder.Select((m, i) => new
            {
                order = i,
                packageId = m.PackageIdPlayerFacing,
                name = m.Name,
                official = m.Official,
                rootDir = m.RootDir?.FullName
            }).ToList()
        });
    }

    internal static void RequirePlaying()
    {
        if (Current.ProgramState != ProgramState.Playing || Current.Game == null)
            throw new BridgeCommandException("NOT_PLAYING", "No game is loaded.");
    }

    private static string SafeName(string name)
    {
        foreach (char c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
        return name;
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    /// <summary>Saves the running game to any path (same format as a normal save).</summary>
    internal static void SaveTo(string path)
    {
        SafeSaver.Save(path, "savegame", delegate
        {
            ScribeMetaHeaderUtility.WriteMetaHeader();
            Game target = Current.Game;
            Scribe_Deep.Look(ref target, "game");
        });
    }

    /// <summary>Loads a save and finishes once the game is playing again with a current map.</summary>
    internal sealed class LoadContinuation : IFrameContinuation
    {
        private readonly Func<object?> onLoaded;
        private readonly string? tempCopy;
        private readonly long startSeq;
        private readonly LogCaptureBuffer? log;
        private bool sawLongEvent;
        private int idleNotPlayingFrames;

        private LoadContinuation(string saveName, Func<object?> onLoaded, string? tempCopy, long startSeq = 0, LogCaptureBuffer? log = null,
            bool pause = false, int? seed = null)
        {
            this.onLoaded = onLoaded;
            this.tempCopy = tempCopy;
            this.startSeq = startSeq;
            this.log = log;
            LoadHold.Arm(pause, seed);
            GameDataSaveLoader.LoadGame(saveName);
        }

        public static LoadContinuation FromSaveName(string saveName, Func<object?> onLoaded) => new(saveName, onLoaded, null);

        /// <summary>Loads a save that lives outside the Saves folder by copying it in for the load.</summary>
        public static LoadContinuation FromFile(string path, Func<object?> onLoaded, long startSeq = 0, LogCaptureBuffer? log = null,
            bool pause = false, int? seed = null)
        {
            string name = TempSavePrefix + "restore";
            string dest = GenFilePaths.FilePathForSavedGame(name);
            File.Copy(path, dest, overwrite: true);
            return new LoadContinuation(name, onLoaded, dest, startSeq, log, pause, seed);
        }

        public bool Step(out object? result)
        {
            if (LongEventHandler.AnyEventNowOrWaiting) sawLongEvent = true;
            if (!sawLongEvent || LongEventHandler.AnyEventNowOrWaiting || Current.ProgramState != ProgramState.Playing || Find.CurrentMap == null)
            {
                // A save that fails to load drops back to the main menu: give up after ~2 s idle there.
                if (sawLongEvent && !LongEventHandler.AnyEventNowOrWaiting && Current.ProgramState == ProgramState.Entry && ++idleNotPlayingFrames > 120)
                {
                    if (tempCopy != null) TryDelete(tempCopy);
                    string errors = log == null ? "" : string.Join(" | ", log.GetSince(startSeq, "Error").Take(5).Select(e => e.Message.Length > 300 ? e.Message[..300] : e.Message));
                    throw new BridgeCommandException("LOAD_FAILED", "The save did not load (the game returned to the main menu)." + (errors.Length > 0 ? " Errors: " + errors : ""));
                }
                result = null;
                return false;
            }
            if (tempCopy != null) TryDelete(tempCopy);
            // RimWorld triggers a brief screen fade on save load; while fading,
            // Current.Game.PlayerHasControl is false and QuestUtility.CanAcceptQuest returns empty rejection.
            ScreenFader.SetColor(UnityEngine.Color.clear);
            result = onLoaded();
            return true;
        }
    }
}
