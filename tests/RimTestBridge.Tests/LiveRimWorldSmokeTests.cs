using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using SolarWeb.RimTestBridge.Client;

namespace SolarWeb.RimTestBridge.Tests;

[TestFixture]
[Category("LiveRimWorld")]
public sealed class LiveRimWorldSmokeTests
{
    private RimWorldProcessHarness? harness;

    [OneTimeSetUp]
    public async Task SetUp()
    {
        if (Environment.GetEnvironmentVariable("RIMBRIDGE_RUN_LIVE") != "1")
        {
            var probe = new RimBridgeClient(8765);
            var health = await probe.TryGetHealthAsync();
            probe.Dispose();
            if (health == null)
                Assert.Ignore("No running RimWorld bridge detected on port 8765 (set RIMBRIDGE_RUN_LIVE=1 to auto-launch).");
        }

        // Attach to a running game if there is one; otherwise launch into a throwaway profile (the
        // user's mod list + RimTestBridge) so the user's own config is never touched.
        var probeClient = new RimBridgeClient(8765);
        bool running = await probeClient.TryGetHealthAsync() != null;
        probeClient.Dispose();
        harness = await RimWorldProcessHarness.ConnectOrLaunchAsync(new HarnessOptions
        {
            Port = 8765,
            IsolatedProfile = !running,
            StartupTimeout = TimeSpan.FromMinutes(4)
        });
    }

    [OneTimeTearDown]
    public async Task TearDown()
    {
        if (harness != null)
            await harness.DisposeAsync();
    }

    [Test]
    public async Task QuickTest_BuildRoom_Spawn_DebugAction_And_StepTicks()
    {
        var client = harness!.Client;
        var health = await client.WaitUntilReadyAsync();

        if (health.ProgramState != "Playing")
        {
            await client.QuickTestAsync(mapSize: 100, pauseOnLoad: true);
        }

        int stepDelayMs = int.TryParse(Environment.GetEnvironmentVariable("RIMBRIDGE_STEP_DELAY_MS"), out int d) ? d : 0;
        async Task PauseForVisualAsync() { if (stepDelayMs > 0) await Task.Delay(stepDelayMs); }

        long logSeq = await client.GetLatestLogSeqAsync();

        var room = await client.BuildRoomAsync(x: 40, z: 40, width: 7, height: 7, doorSide: "south");
        int centerX = room.GetProperty("center").GetProperty("x").GetInt32();
        int centerZ = room.GetProperty("center").GetProperty("z").GetInt32();
        await client.MoveCameraAsync(centerX, centerZ, rootSize: 18f);
        await PauseForVisualAsync();

        var spawned = await client.SpawnThingAsync("Steel", centerX, centerZ, stackCount: 25);
        Assert.That(spawned.GetProperty("defName").GetString(), Is.EqualTo("Steel"));
        await PauseForVisualAsync();

        var cell = await client.QueryCellAsync(centerX, centerZ);
        Assert.That(cell.GetProperty("roof").GetString(), Is.Not.Null);

        var actions = await client.InvokeAsync("debug.listActions", new { search = "Destroy", expandDepth = 1 });
        Assert.That(actions.GetProperty("count").GetInt32(), Is.GreaterThan(0));

        // Invoke a ToolMap debug action ("T: Destroy") at the room center via scoped mouse override
        var destroyResult = await client.InvokeDebugActionAsync("T: Destroy", x: centerX, z: centerZ);
        Assert.That(destroyResult.GetProperty("invoked").GetBoolean(), Is.True);
        await PauseForVisualAsync();

        var stepped = await client.StepTicksAsync(count: 30, stopOnError: true);
        Assert.That(stepped.GetProperty("ticksExecuted").GetInt32(), Is.EqualTo(30));
        Assert.That(stepped.GetProperty("errorCount").GetInt32(), Is.EqualTo(0));
        await PauseForVisualAsync();

        var mods = await client.InvokeAsync("game.mods");
        Assert.That(mods.GetProperty("mods").GetArrayLength(), Is.GreaterThan(0));

        await client.AssertNoNewErrorsAsync(logSeq);
    }

    [Test]
    public async Task Batch_StepUntil_Isolation_And_Pawn_Commands()
    {
        var client = harness!.Client;
        await EnsurePlayingAsync(client);
        long logSeq = await client.GetLatestLogSeqAsync();

        var iso = await client.SetIsolationAsync(storyteller: false, raids: false, weather: false, wildlife: false);
        Assert.That(iso.GetProperty("storyteller").GetBoolean(), Is.False);

        var batch = await client.BatchAsync(Enumerable.Range(0, 5).Select(i => new BridgeBatchItem("spawn.thing", new { defName = "Steel", x = 30 + i, z = 30, stackCount = 10 })));
        Assert.That(batch.OkCount, Is.EqualTo(5));

        var state = await client.InvokeAsync("time.getState");
        int start = state.GetProperty("ticksGame").GetInt32();
        var until = await client.StepUntilAsync("time.getState", null, "ticksGame", ">=", start + 90, maxTicks: 500, checkEvery: 10);
        Assert.That(until.GetProperty("satisfied").GetBoolean(), Is.True);
        Assert.That(until.GetProperty("ticksExecuted").GetInt32(), Is.EqualTo(90));

        var pawns = await client.InvokeAsync("query.pawns", new { faction = "player" });
        var colonist = pawns.GetProperty("pawns").EnumerateArray()
            .First(p => p.GetProperty("kindDef").GetString()!.Contains("Colonist", StringComparison.OrdinalIgnoreCase));
        int pawnId = colonist.GetProperty("thingId").GetInt32();
        var drafted = await client.PawnDraftAsync(pawnId, true);
        Assert.That(drafted.GetProperty("drafted").GetBoolean(), Is.True);
        var inspect = await client.PawnInspectAsync(pawnId);
        Assert.That(inspect.GetProperty("drafted").GetBoolean(), Is.True);
        await client.PawnDraftAsync(pawnId, false);

        var perf = await client.InvokeAsync("perf.measure", new { ticks = 60 });
        Assert.That(perf.GetProperty("meanMs").GetDouble(), Is.GreaterThan(0));

        await client.SetIsolationAsync(storyteller: true, raids: true, weather: true, wildlife: true);
        await client.AssertNoNewErrorsAsync(logSeq);
    }

    [Test]
    public async Task Ui_Windows_Screenshot_And_Event_Stream()
    {
        var client = harness!.Client;
        await EnsurePlayingAsync(client);

        var windows = await client.ListWindowsAsync();
        Assert.That(windows.GetProperty("count").GetInt32(), Is.GreaterThanOrEqualTo(0));

        byte[] png = await client.ScreenshotAsync();
        Assert.That(png.Length, Is.GreaterThan(1000));
        Assert.That(png[1..4], Is.EqualTo(new byte[] { (byte)'P', (byte)'N', (byte)'G' }));

        await client.SubscribeAsync(new[] { "tick" }, new SubscribeOptions { TickInterval = 30 });
        client.DrainEvents();
        await client.StepTicksAsync(120);
        var ticks = new List<BridgeEvent>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await foreach (var e in client.ReadEventsAsync(cts.Token))
        {
            if (e.Topic == "tick") ticks.Add(e);
            if (ticks.Count >= 2) break;
        }
        await client.UnsubscribeAsync(new[] { "tick" });
        Assert.That(ticks, Has.Count.GreaterThanOrEqualTo(2));
    }

    [Test]
    public async Task InGame_SelfTests_Pass()
    {
        var client = harness!.Client;
        await EnsurePlayingAsync(client);
        var results = await client.RunInGameTestsAsync(category: "RimTestBridge.Self");
        Assert.That(results, Has.Count.GreaterThanOrEqualTo(5));
        Assert.That(results.Where(r => !r.Passed).Select(r => $"{r.Name}: {r.Outcome} {r.Message}"), Is.Empty);
    }

    [Test]
    public async Task Promoted_Map_Def_Quest_And_Diagnostic_Commands()
    {
        var client = harness!.Client;
        await EnsurePlayingAsync(client);
        long logSeq = await client.GetLatestLogSeqAsync();

        var sow = await client.InvokeAsync("plant.sow", new { x = 20, z = 20, plantDefName = "Plant_Potato", growth = 0.6 });
        Assert.That(sow.GetProperty("spawned").GetInt32(), Is.EqualTo(1));

        // Mods may take over vanilla gas (Kalyphos routes GasGrid.AddGas into its own simulation), so
        // only the shape is checked here, not that the density rose.
        var gas = await client.InvokeAsync("gas.inspect", new { x = 22, z = 22, addGasType = "BlindSmoke", amount = 200 });
        foreach (string field in new[] { "blindSmoke", "toxGas", "rotStink", "deadlifeDust" })
            Assert.That(gas.GetProperty(field).GetInt32(), Is.InRange(0, 255), field);

        var rock = await client.SpawnThingAsync("MineableSteel", 24, 24);
        var mined = await client.InvokeAsync("thing.mine", new { thingId = rock.GetProperty("thingId").GetInt32() });
        Assert.That(mined.GetProperty("dropped").TryGetProperty("Steel", out var steel) && steel.GetInt32() > 0, Is.True, mined.ToString());

        var estimate = await client.InvokeAsync("build.estimate", new { items = new object[] { new { defName = "Wall", stuff = "Steel", count = 4 } } });
        Assert.That(estimate.GetProperty("totalCost").GetProperty("Steel").GetInt32(), Is.GreaterThan(0));

        var trade = await client.InvokeAsync("trade.willTrade", new { traderKind = "Orbital_BulkGoods", thingDef = "Steel" });
        Assert.That(trade.GetProperty("willTrade").GetBoolean(), Is.True);

        var recipe = await client.InvokeAsync("recipe.allows", new { recipeDefName = "CookMealSimple", thingDef = "RawPotatoes" });
        Assert.That(recipe.GetProperty("allows").GetBoolean(), Is.True);

        var audit = await client.InvokeAsync("incident.audit", new { bypass = true });
        Assert.That(audit.GetProperty("incidentCount").GetInt32(), Is.GreaterThan(0));
        string? questScript = audit.GetProperty("quests").EnumerateArray().Select(q => q.GetProperty("defName").GetString()).FirstOrDefault();
        if (questScript != null)
        {
            var canRun = await client.InvokeAsync("quest.canRun", new { questScriptDefName = questScript });
            Assert.That(canRun.GetProperty("canRun").GetBoolean(), Is.True, $"incident.audit listed {questScript} as runnable.");
        }

        var colonist = (await client.InvokeAsync("query.pawns", new { faction = "player" })).GetProperty("pawns").EnumerateArray()
            .First(p => p.GetProperty("kindDef").GetString()!.Contains("Colonist", StringComparison.OrdinalIgnoreCase));
        int pawnId = colonist.GetProperty("thingId").GetInt32();
        var work = await client.InvokeAsync("pawn.workDiag", new { pawnId });
        Assert.That(work.GetProperty("pawns").GetArrayLength(), Is.EqualTo(1));
        var wander = await client.InvokeAsync("pawn.wanderDiag", new { pawnId });
        Assert.That(wander.GetProperty("inRadius").GetInt32(), Is.GreaterThanOrEqualTo(0));
        var ate = await client.InvokeAsync("pawn.ingest", new { pawnId, thingDef = "MealSimple", ingredients = "RawPotatoes", maxFoodBefore = 0.2 });
        Assert.That(ate.GetProperty("nutritionBefore").GetDouble(), Is.LessThanOrEqualTo(0.2001));
        Assert.That(ate.GetProperty("nutritionGained").GetDouble(), Is.GreaterThan(0));

        var aurora = await client.InvokeAsync("condition.start", new { defName = "Aurora", durationTicks = 2000 });
        Assert.That(aurora.GetProperty("active").GetBoolean(), Is.True);
        await client.InvokeAsync("condition.end", new { defName = "Aurora" });

        var maps = await client.InvokeAsync("map.list");
        int tile = maps.GetProperty("maps")[0].GetProperty("tile").GetInt32();
        var idx = await client.InvokeAsync("world.mapIndexOfTile", new { tileId = tile });
        Assert.That(idx.GetProperty("mapIndex").GetInt32(), Is.EqualTo(0));
        var sites = await client.InvokeAsync("world.questSites");
        Assert.That(sites.GetProperty("sites").ValueKind, Is.EqualTo(System.Text.Json.JsonValueKind.Array));

        var quest = await client.InvokeAsync("quest.list");
        if (quest.GetProperty("count").GetInt32() > 0)
        {
            int questId = quest.GetProperty("quests")[0].GetProperty("questId").GetInt32();
            var status = await client.InvokeAsync("quest.status", new { questId });
            Assert.That(status.GetProperty("parts").ValueKind, Is.EqualTo(System.Text.Json.JsonValueKind.Array));
            await client.InvokeAsync("quest.advanceTimers", new { questId, which = "all", ticksAhead = 60000 });
        }

        await client.AssertNoNewErrorsAsync(logSeq);
    }

    [Test]
    public async Task Tooling_Audit_Harmony_ThinkTrace_Perf_And_Sampling()
    {
        var client = harness!.Client;
        await EnsurePlayingAsync(client);
        long logSeq = await client.GetLatestLogSeqAsync();

        var audit = await client.AuditLoadAsync(includeOfficial: false);
        Assert.That(audit.GetProperty("startupComplete").GetBoolean(), Is.True);
        Assert.That(audit.GetProperty("mods").EnumerateArray().Any(m => m.GetProperty("packageId").GetString()!.Equals("SolarWeb.RimTestBridge", StringComparison.OrdinalIgnoreCase)), Is.True);

        var patches = await client.InvokeAsync("harmony.patches", new { type = "Verse.Root", method = "Update" });
        Assert.That(patches.GetProperty("methods")[0].GetProperty("patches").EnumerateArray()
            .Any(p => p.GetProperty("owner").GetString() == "com.solarweb.rimtestbridge"), Is.True);
        Assert.That((await client.InvokeAsync("harmony.owners")).GetProperty("count").GetInt32(), Is.GreaterThan(0));
        await client.InvokeAsync("harmony.conflicts", new { limit = 5 });

        int pawnId = (await client.InvokeAsync("query.pawns", new { faction = "player" })).GetProperty("pawns").EnumerateArray()
            .First(p => p.GetProperty("kindDef").GetString()!.Contains("Colonist", StringComparison.OrdinalIgnoreCase)).GetProperty("thingId").GetInt32();
        var trace = await client.InvokeAsync("pawn.thinkTrace", new { pawnId });
        Assert.That(trace.GetProperty("patchedOverrides").GetInt32(), Is.GreaterThan(0));
        Assert.That(trace.GetProperty("main").GetProperty("node").GetString(), Is.Not.Null);
        Assert.That(trace.GetProperty("wouldChoose").ValueKind, Is.EqualTo(System.Text.Json.JsonValueKind.Object), "A free colonist always has something to do (at least wander).");

        var breakdown = await client.InvokeAsync("perf.tickBreakdown", new { ticks = 60, top = 5 }, 120_000);
        Assert.That(breakdown.GetProperty("breakdown").GetProperty("wrappedMethods").GetInt32(), Is.GreaterThan(10));
        Assert.That(breakdown.GetProperty("breakdown").GetProperty("byKind").GetArrayLength(), Is.GreaterThan(0));

        await client.SubscribeAsync(new[] { "sample" });
        client.DrainEvents();
        await client.StartSamplingAsync("smoke", "time.getState", path: "ticksGame", every: 20, count: 3);
        await client.StepTicksAsync(80);
        var samples = new List<int>();
        using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
            await foreach (var e in client.ReadEventsAsync(cts.Token))
            {
                if (e.Topic == "sample" && e.Data.GetProperty("id").GetString() == "smoke") samples.Add(e.Data.GetProperty("value").GetInt32());
                if (samples.Count >= 3) break;
            }
        await client.UnsubscribeAsync(new[] { "sample" });
        Assert.That(samples, Has.Count.EqualTo(3));
        Assert.That(samples.All(t => t % 20 == 0), Is.True, string.Join(",", samples));

        await client.AssertNoNewErrorsAsync(logSeq);
    }

    [Test]
    public async Task Tooling_Scenario_Capture_Record_And_SaveLoad()
    {
        var client = harness!.Client;
        await EnsurePlayingAsync(client);
        long logSeq = await client.GetLatestLogSeqAsync();
        await client.SetIsolationAsync(storyteller: false, raids: false, weather: false, wildlife: false);

        var scenario = await client.ApplyScenarioAsync(RimBridgeClientTooling.YamlToJson("""
            clear:
              - { x1: 10, z1: 10, x2: 24, z2: 22, includePawns: true }
            rooms:
              - { id: lab, x: 12, z: 12, width: 9, height: 7, doorSide: south }
            things:
              - { id: heater, defName: Heater, x: "${lab.center.x}", z: "${lab.center.z}" }
            pawns:
              - { id: tester, kindDef: Colonist, faction: player, x: 14, z: 13, skills: { Construction: 9 } }
            """));
        int heater = scenario.GetProperty("ids").GetProperty("heater").GetInt32();
        int tester = scenario.GetProperty("ids").GetProperty("tester").GetInt32();
        Assert.That(heater, Is.GreaterThan(0));
        var skills = (await client.PawnInspectAsync(tester)).GetProperty("skills");
        Assert.That(skills.EnumerateArray().First(s => s.GetProperty("def").GetString() == "Construction").GetProperty("level").GetInt32(), Is.EqualTo(9));
        await client.InvokeAsync("pawn.draft", new { pawnId = tester, drafted = true });

        string dir = Path.Combine(Path.GetTempPath(), "rimbridge_smoke_" + Guid.NewGuid().ToString("N")[..6]);
        try
        {
            // Same rect, same framing: two captures have identical dimensions (whole pixels per cell).
            byte[] shot1 = await client.CaptureRectAsync(11, 11, 21, 19);
            byte[] shot2 = await client.CaptureRectAsync(11, 11, 21, 19);
            Assert.That(shot1[1..4], Is.EqualTo(new byte[] { (byte)'P', (byte)'N', (byte)'G' }));
            Assert.That(PngSize(shot2), Is.EqualTo(PngSize(shot1)));

            string recording = Path.Combine(dir, "session.jsonl");
            var started = await client.StartRecordingAsync(recording, includeReads: false);
            Assert.That(started.GetProperty("snapshot").GetString(), Is.Not.Null);
            var spawned = await client.SpawnThingAsync("Steel", 18, 14, stackCount: 10);
            await client.InvokeAsync("thing.forbid", new { thingId = spawned.GetProperty("thingId").GetInt32(), forbidden = true });
            var stopped = await client.StopRecordingAsync();
            Assert.That(stopped.GetProperty("count").GetInt32(), Is.EqualTo(2));

            await client.InvokeAsync("game.restore", new { name = started.GetProperty("snapshot").GetString() }, 300_000);
            var steps = await SessionReplayer.ReplayAsync(client, SessionReplayer.Read(recording), verify: true, ignore: new[] { "thingId" });
            Assert.That(steps.All(s => s.Ok && s.Differences.Count == 0), Is.True,
                string.Join("; ", steps.Select(s => $"{s.Command} ok={s.Ok} {s.Error} {string.Join(",", s.Differences)}")));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }

        var snap = await client.InvokeAsync("game.snapshot", new { name = "smoke_load" }, 120_000);
        var loaded = await client.InvokeAsync("game.loadSaveFile", new { path = snap.GetProperty("path").GetString() }, 300_000);
        Assert.That(loaded.GetProperty("mapCount").GetInt32(), Is.GreaterThan(0));
        Assert.That(loaded.GetProperty("errorCount").GetInt32(), Is.EqualTo(0), string.Join(" | ", loaded.GetProperty("errors").EnumerateArray()));

        await client.SetIsolationAsync(storyteller: true, raids: true, weather: true, wildlife: true);
        await client.AssertNoNewErrorsAsync(logSeq);
    }

    private static (int width, int height) PngSize(byte[] png) =>
        ((png[16] << 24) | (png[17] << 16) | (png[18] << 8) | png[19], (png[20] << 24) | (png[21] << 16) | (png[22] << 8) | png[23]);

    private static async Task EnsurePlayingAsync(RimBridgeClient client)
    {
        var health = await client.WaitUntilReadyAsync();
        if (health.ProgramState != "Playing")
            await client.QuickTestAsync(mapSize: 100, pauseOnLoad: true);
    }
}
