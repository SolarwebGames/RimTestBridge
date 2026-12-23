using System;
using System.Linq;
using System.Threading;
using SolarWeb.RimTestBridge.Commands;
using SolarWeb.RimTestBridge.Patches;
using SolarWeb.RimTestBridge.Testing;
using Verse;

namespace SolarWeb.RimTestBridge.Core;

/// <summary>
/// Owns the server, registry, dispatcher and event hub. Started from <see cref="RimTestBridgeMod"/>
/// (command line or settings); every frame <see cref="OnMainThreadUpdate"/> pumps commands and
/// produces the state / tick / frame events.
/// </summary>
public static class BridgeBootstrap
{
    public const int DefaultPort = 8765;

    private static readonly object gate = new();
    private static readonly BridgeCommandRegistry registry = new();
    private static readonly LogCaptureBuffer logBuffer = new();
    private static readonly BridgeEventHub hub = new();
    private static readonly MainThreadDispatcher dispatcher = new(
        registry,
        logBuffer,
        () => Current.ProgramState == ProgramState.Playing ? Find.TickManager?.TicksGame : null);

    private static BridgeServer? server;
    private static bool commandsRegistered;
    private static HealthSnapshot cachedHealth = new() { Pid = Environment.ProcessId };
    private static HealthSnapshot? lastPublishedState;
    private static int lastTickPublished = -1;
    private static float lastFrameCaptureTime = -999f;
    private static bool frameInFlight;
    private static readonly System.Diagnostics.Stopwatch tpsClock = System.Diagnostics.Stopwatch.StartNew();
    private static int tpsTickMark = -1;
    private static double tpsTimeMark;
    private static float measuredTps;

    public static bool IsRunning => server?.IsRunning == true;
    public static int ActivePort => server?.Port ?? 0;
    public static int ClientCount => server?.ClientCount ?? 0;
    public static string? LastStartError { get; private set; }
    public static BridgeCommandRegistry Registry => registry;
    public static LogCaptureBuffer LogBuffer => logBuffer;
    public static BridgeEventHub Events => hub;

    /// <summary>Live settings (set by the Mod). Defaults apply when the Mod has not been constructed.</summary>
    public static RimTestBridgeSettings Settings { get; internal set; } = new();

    static BridgeBootstrap()
    {
        BridgeEvents.Hub = hub;
        logBuffer.EntryRecorded += e =>
        {
            if (hub.HasSubscribers(BridgeEventHub.TopicLogs))
                hub.Publish(BridgeEventHub.TopicLogs, e, e.Level);
        };
        registry.Warn = msg => Log.Warning("[RimTestBridge] " + msg);
    }

    public static void Start(int port = DefaultPort, string? token = null)
    {
        lock (gate)
        {
            if (port is <= 0 or > 65535)
                port = DefaultPort;
            token = string.IsNullOrWhiteSpace(token) ? null : token.Trim();

            if (server != null && server.IsRunning && server.Port == port)
            {
                server.Token = token;
                return;
            }

            StopInternal();
            EnsureInitialized();

            try
            {
                logBuffer.Subscribe();
                logBuffer.SetErrorLogPath(System.IO.Path.Combine(GenFilePaths.SaveDataFolderPath, "RimTestBridge", "errors.log"));
                if (logBuffer.ErrorLogPath != null)
                    Log.Message($"[RimTestBridge] Errors and exceptions are also written to {logBuffer.ErrorLogPath}");
                server = new BridgeServer(port, registry, dispatcher, GetHealthSnapshot, hub)
                {
                    Token = token,
                    HelloExtras = HelloExtras
                };
                server.Start();
                LastStartError = null;
                UpdateHealthSnapshot();
                Log.Message($"[RimTestBridge] Listening on ws://127.0.0.1:{server.Port}/{(token != null ? " (token required)" : "")}");
            }
            catch (Exception ex)
            {
                server?.Dispose();
                server = null;
                LastStartError = ex.Message;
                Log.Error($"[RimTestBridge] Failed to start server on port {port}: {ex}");
            }
        }
    }

    public static void Stop()
    {
        lock (gate)
        {
            StopInternal();
        }
    }

    private static void StopInternal()
    {
        if (server != null)
        {
            int oldPort = server.Port;
            server.Stop();
            server.Dispose();
            server = null;
            logBuffer.Unsubscribe();
            Log.Message($"[RimTestBridge] Stopped server on port {oldPort}.");
        }
    }

    private static void EnsureInitialized()
    {
        BridgeHarmonyPatches.EnsurePatched();

        if (commandsRegistered) return;
        commandsRegistered = true;

        registry.CurrentSource = "RimTestBridge";
        SystemCommands.Register(registry);
        TimeCommands.Register(registry);
        SpawnAndMapCommands.Register(registry);
        DebugCommands.Register(registry);
        QueryCommands.Register(registry);
        LogCommands.Register(registry);
        WaitAndPerfCommands.Register(registry);
        GameStateCommands.Register(registry);
        TestMapCommands.Register(registry);
        PawnCommands.Register(registry);
        ColonyCommands.Register(registry);
        WorldCommands.Register(registry);
        MapToolsCommands.Register(registry);
        OdysseyCommands.Register(registry);
        DiagnosticsCommands.Register(registry);
        AuditCommands.Register(registry);
        HarmonyCommands.Register(registry);
        SampleCommands.Register(registry);
        ScenarioCommands.Register(registry);
        VisualCommands.Register(registry);
        RecordCommands.Register(registry);
        UiCommands.Register(registry);
        ReflectCommands.Register(registry);
        HotReloadCommands.Register(registry);
        TestRunnerCommands.Register(registry);

        DiscoverExtensionProviders();
        BridgeTestDiscovery.Discover();
    }

    private static void DiscoverExtensionProviders()
    {
        foreach (Type type in GenTypes.AllTypes)
        {
            if (type.IsAbstract || type.IsInterface) continue;
            if (!typeof(IBridgeCommandProvider).IsAssignableFrom(type)) continue;
            if (type.Assembly == typeof(BridgeBootstrap).Assembly) continue;

            try
            {
                if (Activator.CreateInstance(type) is IBridgeCommandProvider provider)
                {
                    registry.CurrentSource = $"{type.Assembly.GetName().Name} ({type.FullName})";
                    provider.RegisterCommands(registry);
                    Log.Message($"[RimTestBridge] Registered command provider: {type.FullName}");
                }
            }
            catch (Exception ex)
            {
                Log.Warning($"[RimTestBridge] Failed to load command provider {type.FullName}: {ex.Message}");
            }
            finally
            {
                registry.CurrentSource = "RimTestBridge";
            }
        }
    }

    private static object HelloExtras() => new
    {
        gameVersion = RimWorld.VersionControl.CurrentVersionStringWithRev,
        activeMods = ModsConfig.ActiveModsInLoadOrder.Select(m => m.PackageId).ToList()
    };

    private static int shutdownInFrames = -1;

    /// <summary>Shuts RimWorld down after <paramref name="frames"/> frames (lets pending responses flush).</summary>
    public static void RequestShutdown(int frames) => shutdownInFrames = Math.Max(1, frames);

    /// <summary>True once any game has reached Playing in this session.</summary>
    internal static bool EverPlaying { get; private set; }

    internal static void OnMainThreadUpdate()
    {
        if (shutdownInFrames > 0 && --shutdownInFrames == 0)
        {
            Root.Shutdown();
            return;
        }
        if (Current.ProgramState == ProgramState.Playing) EverPlaying = true;
        if (!logBuffer.StartupComplete && PlayDataLoader.Loaded && !LongEventHandler.AnyEventNowOrWaiting)
            logBuffer.MarkStartupComplete();
        if (server == null || !server.IsRunning) return;
        UpdateHealthSnapshot();
        hub.CurrentTick = cachedHealth.TicksGame;
        if (dispatcher.HasWork)
        {
            DeterministicRand.BeforeBridgeWork();
            dispatcher.PumpMainThread();
            DeterministicRand.AfterBridgeWork();
        }
        ScreenshotService.Update();
        if (hub.SinkCount > 0) PublishFrameEvents();
    }

    private static void PublishFrameEvents()
    {
        var health = cachedHealth;

        if (lastPublishedState == null || !health.SameStateAs(lastPublishedState))
        {
            if (hub.HasSubscribers(BridgeEventHub.TopicState))
                hub.Publish(BridgeEventHub.TopicState, health);
            lastPublishedState = health;
        }

        // Live tick (commands may have stepped ticks during this frame's pump), not the frame-start snapshot.
        int? liveTicks = Current.ProgramState == ProgramState.Playing ? Find.TickManager?.TicksGame : null;
        if (liveTicks is int ticks && ticks != lastTickPublished)
        {
            UpdateTps(ticks);
            if (hub.HasSubscribers(BridgeEventHub.TopicTick))
            {
                var tm = Find.TickManager;
                hub.Publish(BridgeEventHub.TopicTick, new
                {
                    ticksGame = ticks,
                    speed = tm?.CurTimeSpeed.ToString(),
                    paused = tm?.Paused,
                    tps = Math.Round(measuredTps, 1),
                    meanTickTimeMs = tm?.MeanTickTime
                }, ticksGame: ticks);
            }
            lastTickPublished = ticks;
        }

        if (!frameInFlight && hub.HasSubscribers(BridgeEventHub.TopicFrame))
        {
            float fps = Math.Min(Math.Max(0.05f, Settings.frameMaxFps), hub.MaxRequestedFrameFps);
            float now = UnityEngine.Time.realtimeSinceStartup;
            if (fps > 0 && now - lastFrameCaptureTime >= 1f / fps)
            {
                lastFrameCaptureTime = now;
                frameInFlight = true;
                ScreenshotService.Request((bytes, error) =>
                {
                    frameInFlight = false;
                    hub.Publish(BridgeEventHub.TopicFrame, bytes != null
                        ? new { format = "png", base64 = Convert.ToBase64String(bytes), bytes = bytes.Length }
                        : new { format = "png", base64 = (string?)null, bytes = 0, error });
                });
            }
        }
    }

    private static void UpdateTps(int ticks)
    {
        double now = tpsClock.Elapsed.TotalSeconds;
        if (tpsTickMark < 0 || ticks < tpsTickMark)
        {
            tpsTickMark = ticks;
            tpsTimeMark = now;
            return;
        }
        if (now - tpsTimeMark >= 1.0)
        {
            measuredTps = (float)((ticks - tpsTickMark) / (now - tpsTimeMark));
            tpsTickMark = ticks;
            tpsTimeMark = now;
        }
    }

    private static void UpdateHealthSnapshot()
    {
        string scene = GenScene.InPlayScene ? "Play" : (GenScene.InEntryScene ? "Entry" : "Other");
        bool playing = Current.ProgramState == ProgramState.Playing;
        var snapshot = new HealthSnapshot
        {
            Status = "ok",
            Port = server?.Port ?? 0,
            Pid = Environment.ProcessId,
            Scene = scene,
            ProgramState = Current.ProgramState.ToString(),
            InLongEvent = LongEventHandler.AnyEventNowOrWaiting,
            TicksGame = playing ? Find.TickManager?.TicksGame : null,
            Paused = playing ? Find.TickManager?.Paused : null,
            MapCount = playing ? (Find.Maps?.Count ?? 0) : 0,
            LatestLogSeq = logBuffer.LatestSeq,
            Clients = server?.ClientCount ?? 0
        };
        Volatile.Write(ref cachedHealth, snapshot);
    }

    private static HealthSnapshot GetHealthSnapshot() => Volatile.Read(ref cachedHealth);
}
