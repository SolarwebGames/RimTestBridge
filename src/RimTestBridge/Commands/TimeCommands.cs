using System.Collections.Generic;
using System.Linq;
using System;
using SolarWeb.RimTestBridge.Core;
using Verse;
using static SolarWeb.RimTestBridge.Core.BridgeParam;

namespace SolarWeb.RimTestBridge.Commands;

internal static class TimeCommands
{
    public static void Register(BridgeCommandRegistry registry)
    {
        registry.Register("time.getState", "Returns current TickManager state.", _ =>
        {
            var tm = RequireTickManager();
            return new
            {
                ticksGame = tm.TicksGame,
                ticksAbs = tm.TicksAbs,
                timeSpeed = tm.CurTimeSpeed.ToString(),
                paused = tm.Paused,
                forcePaused = tm.ForcePaused,
                meanTickTimeMs = tm.MeanTickTime
            };
        });

        registry.Register("time.setSpeed", "Sets TickManager time speed (Paused, Normal, Fast, Superfast, Ultrafast).", ctx =>
        {
            var tm = RequireTickManager();
            string speedStr = ctx.RequireString("speed");
            if (!Enum.TryParse<TimeSpeed>(speedStr, ignoreCase: true, out var speed))
                throw new BridgeCommandException("INVALID_PARAM", $"Invalid TimeSpeed '{speedStr}'. Expected: Paused, Normal, Fast, Superfast, Ultrafast.");

            tm.CurTimeSpeed = speed;
            return new
            {
                timeSpeed = tm.CurTimeSpeed.ToString(),
                paused = tm.Paused
            };
        }, Str("speed", "Paused, Normal, Fast, Superfast, or Ultrafast.", true));

        registry.Register("time.pause", "Pauses the game simulation.", _ =>
        {
            var tm = RequireTickManager();
            tm.CurTimeSpeed = TimeSpeed.Paused;
            return new { paused = tm.Paused, ticksGame = tm.TicksGame };
        });

        registry.Register("time.unpause", "Resumes simulation at optional speed (default Normal).", ctx =>
        {
            var tm = RequireTickManager();
            string speedStr = ctx.GetString("speed", "Normal")!;
            if (!Enum.TryParse<TimeSpeed>(speedStr, ignoreCase: true, out var speed) || speed == TimeSpeed.Paused)
                speed = TimeSpeed.Normal;

            tm.CurTimeSpeed = speed;
            return new { paused = tm.Paused, timeSpeed = tm.CurTimeSpeed.ToString(), ticksGame = tm.TicksGame };
        }, Str("speed", "Normal, Fast, Superfast, or Ultrafast (default Normal)."));

        registry.RegisterAsync("time.stepTicks", "Deterministically steps N ticks via TickManager.DoSingleTick().", ctx =>
        {
            var tm = RequireTickManager();
            int count = ctx.RequireInt("count");
            if (count < 0)
                throw new BridgeCommandException("INVALID_PARAM", "count must be >= 0.");

            int maxPerFrame = Math.Max(1, ctx.GetInt("maxTicksPerFrame", 60)!.Value);
            int maxFrameMs = Math.Max(0, ctx.GetInt("maxFrameMs", 0)!.Value);
            bool stopOnError = ctx.GetBool("stopOnError", false);
            bool ensurePausedAfter = ctx.GetBool("pauseAfter", true);

            return new StepTicksContinuation(tm, ctx.LogBuffer, count, maxPerFrame, maxFrameMs, stopOnError, ensurePausedAfter);
        }, Int("count", "Number of ticks to step.", true), Int("maxTicksPerFrame", "Ticks per frame (default 60)."),
           Int("maxFrameMs", "Optional millisecond budget per frame (0 = use maxTicksPerFrame only)."),
           Bool("stopOnError", "Stop early if an Error log occurs."), Bool("pauseAfter", "Pause when done (default true)."));

        registry.Register("watch.configure", "Chooses which watched events halt time.stepTicks: stopOn = [\"colonistDied\", \"colonistDowned\", \"fire\", \"fire:indoors\", \"letter\", \"letter:ThreatBig\", ...]; clear = true forgets recorded events.", ctx =>
        {
            var stopOn = new List<string>();
            if (ctx.TryGetProperty("stopOn", out var arr) && arr.ValueKind == System.Text.Json.JsonValueKind.Array)
                foreach (var e in arr.EnumerateArray()) if (e.ValueKind == System.Text.Json.JsonValueKind.String) stopOn.Add(e.GetString()!);
            BridgeWatch.Configure(stopOn, ctx.GetBool("clear", false));
            return new { stopOn = BridgeWatch.StopOn, latestSeq = BridgeWatch.LatestSeq };
        }, Arr("stopOn", "Event kinds that halt stepTicks (e.g. colonistDied, fire:indoors, letter:ThreatBig)."),
           Bool("clear", "Clear previously recorded watch events."));

        registry.Register("world.wildlife", "Test isolation: enabled=false stops vanilla wild animal spawning (WildAnimalSpawner); clear=true also removes wild animals already on the current map. Incidents that bring animals still fire.", ctx =>
        {
            bool enabled = ctx.GetBool("enabled", true);
            SolarWeb.RimTestBridge.Patches.BridgeWatchPatches.WildAnimalSpawningEnabled = enabled;
            int removed = 0;
            if (ctx.GetBool("clear", false) && Find.CurrentMap is { } map)
            {
                foreach (Pawn p in map.mapPawns.AllPawnsSpawned.ToList())
                {
                    if (p.Faction == null && p.RaceProps.Animal)
                    {
                        p.Destroy(DestroyMode.Vanish);
                        removed++;
                    }
                }
            }
            return new { wildAnimalSpawning = enabled, removed };
        }, Bool("enabled", "Enable or disable wild animal spawning (default true)."), Bool("clear", "Destroy existing wild animals on current map."));

        registry.Register("watch.events", "Lists watched events (colonist deaths/downings, letters, fires) recorded after sinceSeq.", ctx =>
        {
            long since = ctx.GetInt("sinceSeq", 0)!.Value;
            var events = BridgeWatch.Since(since);
            return new { latestSeq = BridgeWatch.LatestSeq, count = events.Count, events = events.Select(e => new { seq = e.Seq, tick = e.Tick, kind = e.Kind, detail = e.Detail, message = e.Message }).ToList() };
        }, Int("sinceSeq", "Return events with seq > sinceSeq (default 0)."));

        registry.RegisterAsync("time.waitTicks", "Waits for game simulation to naturally advance by N ticks.", ctx =>
        {
            var tm = RequireTickManager();
            int count = ctx.RequireInt("count");
            if (count < 0)
                throw new BridgeCommandException("INVALID_PARAM", "count must be >= 0.");

            int startTick = tm.TicksGame;
            int targetTick = startTick + count;

            if (tm.CurTimeSpeed == TimeSpeed.Paused && ctx.GetBool("autoUnpause", true))
            {
                string speedStr = ctx.GetString("speed", "Ultrafast")!;
                if (Enum.TryParse<TimeSpeed>(speedStr, ignoreCase: true, out var speed) && speed != TimeSpeed.Paused)
                    tm.CurTimeSpeed = speed;
                else
                    tm.CurTimeSpeed = TimeSpeed.Ultrafast;
            }

            bool pauseAfter = ctx.GetBool("pauseAfter", false);

            return new SystemCommands.PredicateContinuation(
                () => tm.TicksGame >= targetTick,
                () =>
                {
                    if (pauseAfter) tm.CurTimeSpeed = TimeSpeed.Paused;
                    return new
                    {
                        startTick,
                        endTick = tm.TicksGame,
                        ticksElapsed = tm.TicksGame - startTick
                    };
                });
        }, Int("count", "Number of ticks to wait.", true), Bool("autoUnpause", "Unpause if paused (default true)."),
           Str("speed", "Speed when auto-unpausing (default Ultrafast)."), Bool("pauseAfter", "Pause when done (default false)."));
    }

    private static TickManager RequireTickManager()
    {
        if (Current.ProgramState != ProgramState.Playing || Find.TickManager == null)
            throw new BridgeCommandException("NOT_PLAYING", "Game is not currently in Playing state.");
        return Find.TickManager;
    }

    private sealed class StepTicksContinuation : IFrameContinuation
    {
        private readonly TickManager tickManager;
        private readonly LogCaptureBuffer logBuffer;
        private readonly int targetCount;
        private readonly int maxPerFrame;
        private readonly int maxFrameMs;
        private readonly bool stopOnError;
        private readonly bool pauseAfter;
        private readonly int startTick;
        private readonly long startLogSeq;
        private readonly long startWatchSeq;
        private readonly System.Diagnostics.Stopwatch frameSw = new();
        private int executed;

        public StepTicksContinuation(
            TickManager tickManager,
            LogCaptureBuffer logBuffer,
            int targetCount,
            int maxPerFrame,
            int maxFrameMs,
            bool stopOnError,
            bool pauseAfter)
        {
            this.tickManager = tickManager;
            this.logBuffer = logBuffer;
            this.targetCount = targetCount;
            this.maxPerFrame = maxPerFrame;
            this.maxFrameMs = maxFrameMs;
            this.stopOnError = stopOnError;
            this.pauseAfter = pauseAfter;
            startTick = tickManager.TicksGame;
            startLogSeq = logBuffer.LatestSeq;
            startWatchSeq = BridgeWatch.LatestSeq;

            // Pause natural ticking so only our deterministic loop advances ticks.
            tickManager.CurTimeSpeed = TimeSpeed.Paused;
        }

        public bool Step(out object? result)
        {
            int remaining = targetCount - executed;
            int budget = maxFrameMs > 0 ? remaining : Math.Min(maxPerFrame, remaining);
            bool abortedOnError = false;
            BridgeWatch.WatchEvent? watchStop = null;
            bool checkWatch = BridgeWatch.HasStopKinds;
            if (maxFrameMs > 0) frameSw.Restart();

            for (int i = 0; i < budget; i++)
            {
                long seqBefore = stopOnError ? logBuffer.LatestSeq : 0;
                tickManager.DoSingleTick();
                executed++;

                if (stopOnError && logBuffer.LatestSeq != seqBefore && logBuffer.GetCounts(seqBefore).errors > 0)
                {
                    abortedOnError = true;
                    break;
                }

                if (checkWatch)
                {
                    watchStop = BridgeWatch.FirstStopEventSince(startWatchSeq);
                    if (watchStop != null) break;
                }

                if (maxFrameMs > 0 && frameSw.ElapsedMilliseconds >= maxFrameMs)
                    break;
            }

            if (abortedOnError || watchStop != null || executed >= targetCount)
            {
                if (pauseAfter)
                    tickManager.CurTimeSpeed = TimeSpeed.Paused;

                var counts = logBuffer.GetCounts(startLogSeq);
                result = new
                {
                    startTick,
                    endTick = tickManager.TicksGame,
                    ticksExecuted = executed,
                    abortedOnError,
                    abortedOnWatch = watchStop != null,
                    watchEvent = watchStop == null ? null : new { seq = watchStop.Seq, tick = watchStop.Tick, kind = watchStop.Kind, detail = watchStop.Detail, message = watchStop.Message },
                    errorCount = counts.errors,
                    warningCount = counts.warnings
                };
                return true;
            }

            result = null;
            return false;
        }
    }
}
