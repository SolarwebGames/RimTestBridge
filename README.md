# RimTestBridge

A RimWorld 1.7 mod that lets test suites, scripts and AI agents drive a running game over a local WebSocket. You can spawn things, step ticks deterministically, drive the UI, stream logs and events, take screenshots, and run in-game tests written by any mod.

It is a developer tool. The server is off by default, binds only to `127.0.0.1`, and rejects browser origins and non-local `Host` headers.

```
RimTestBridge/
  Mod/                      the RimWorld mod folder (About, Languages, 1.7/Assemblies)
  src/RimTestBridge/        in-game assembly: server, commands, test runner
  src/RimTestBridge.Client/ net10.0 client library (no RimWorld references)
  src/RimTestBridge.Cli/    `rimbridge` CLI and stdio MCP server
  tests/RimTestBridge.Tests protocol/security tests + [Category("LiveRimWorld")] smoke tests
  tools/rimbridge.ps1       PowerShell wrapper around the CLI
  docs/PROTOCOL.md          wire protocol
```

## Install and enable

1. Build (`dotnet build RimTestBridge.sln`). A Debug build deploys straight to `<RimWorld>/Mods/RimTestBridge`. A Release build writes into `Mod/`. Paths default to the values in `Directory.Build.props`; override them with `-p:RimWorldDir=... -p:HarmonyDir=...` (trailing slash).
2. Enable **Harmony** and **RimTestBridge** in the mod list. **Load RimTestBridge directly after Harmony**, before any mod that extends it. RimWorld loads assemblies in mod-list order and does not re-sort by `loadAfter`, so if a mod's bridge assembly loads first, its types fail with `TypeLoadException` and its commands are missing. The harness's isolated profile handles this ordering for you.
3. Turn the server on in one of two ways:
   - **Command line** (recommended for automation): `RimWorld.exe -testbridge [-testbridge-port=8765] [-testbridge-token=SECRET] [-testbridge-reflection]`
   - **Mod settings**: Options → Mod Settings → RimTestBridge. This also has the port, optional token, the reflection switch, the screenshot-stream fps cap, and a live status line.

The bridge starts in the mod constructor. It answers `hello` and `bridge.health` while defs are still loading.

## Quick start

```powershell
.\tools\rimbridge.ps1 launch --quicktest            # start RimWorld with the bridge, wait until ready
.\tools\rimbridge.ps1 health
.\tools\rimbridge.ps1 commands pawn.                # list commands (with parameter schemas)
.\tools\rimbridge.ps1 call spawn.thing '{"defName":"Steel","x":20,"z":20,"stackCount":75}'
.\tools\rimbridge.ps1 call time.stepUntil '{"command":"time.getState","path":"ticksGame","op":">=","value":5000,"maxTicks":6000}'
.\tools\rimbridge.ps1 stream logs watch --level Warning
.\tools\rimbridge.ps1 screenshot shot.png
.\tools\rimbridge.ps1 tests run --category RimTestBridge.Self
```

From C#:

```csharp
await using var harness = await RimWorldProcessHarness.ConnectOrLaunchAsync(new HarnessOptions { QuickTest = true });
var c = harness.Client;
await c.SetIsolationAsync(storyteller: false, raids: false, weather: false, wildlife: false);
await c.BatchAsync(cells.Select(p => new BridgeBatchItem("spawn.thing", new { defName = "Wall", stuff = "Steel", p.x, p.z })));
var r = await c.StepUntilAsync("pawn.inspect", new { pawnId }, "position.x", "==", 50, maxTicks: 5000);
await c.SubscribeAsync(new[] { "watch" });
await foreach (var e in c.ReadEventsAsync(ct)) Console.WriteLine(e);
```

## MCP server (AI agents)

`rimbridge mcp` is a stdio MCP server. For Claude Code, add it to `.mcp.json`:

```json
{
  "mcpServers": {
    "rimworld": {
      "command": "D:/Programming/DeadOrbit/RimTestBridge/src/RimTestBridge.Cli/bin/Debug/rimbridge.exe",
      "args": ["mcp"],
      "env": { "RIMBRIDGE_PORT": "8765" }
    }
  }
}
```

Tools (23 domain-focused tools with `ServerInstructions` and response truncation guards):
- **Lifecycle & orientation:** `rimworld_launch`, `rimworld_health`, `rimworld_overview` (one-call state/map/colonists/windows/logs summary), `rimworld_game`
- **Discovery & generic:** `rimworld_commands` (category index / compact signatures / exact full schema), `rimworld_call` (with `select` path projection), `rimworld_batch` (with `${id}`/`${id.path}` chaining & `returnMode`)
- **Time:** `rimworld_step_ticks`, `rimworld_step_until`
- **Queries:** `rimworld_query_pawns`, `rimworld_query_things`, `rimworld_query_cell`, `rimworld_query_defs`
- **Pawns:** `rimworld_pawn_inspect` (accepts `pawnId` or name, supports `sections` & `brief`), `rimworld_pawn_act`
- **World building:** `rimworld_spawn`, `rimworld_map_edit`, `rimworld_scenario` (`scenario.apply`)
- **UI & visuals:** `rimworld_ui`, `rimworld_screenshot` (supports optional cell `rect` crop + `maxWidth` downscaling, default `1024`)
- **Observability & tests:** `rimworld_events`, `rimworld_run_tests`, `rimworld_record`

`rimworld_call` reaches every built-in and mod command, so new mod commands never need a new tool.

## Commands

Every command lists its parameters in `bridge.commands` / `sys.listCommands`. Commands that take a map accept `mapIndex` and default to the current map.

| Area | Commands |
|---|---|
| Connection (answered off the main thread) | `bridge.health`, `bridge.hello`, `bridge.commands` |
| System and game | `sys.ping`, `sys.status`, `sys.listCommands`, `sys.shutdown`, `game.quickTest` / `game.newGame` (scenario, seed, biome, storyteller, difficulty, mapSize), `game.loadSave`, `game.save`, `game.listSaves`, `game.mainMenu`, `game.waitIdle`, `game.mods` |
| Isolation and state | `game.isolation` (storyteller, incidents, raids, disease, breakdowns, weather, wildlife), `game.seed`, `game.snapshot`, `game.snapshots`, `game.restore`, `game.roundTrip`, `world.wildlife` |
| Time and performance | `time.getState`, `time.setSpeed`, `time.pause`, `time.unpause`, `time.stepTicks`, `time.waitTicks`, `time.stepUntil`, `perf.measure`, `perf.patches`, `perf.tickBreakdown` (ms per tick by MapComponent, GameComponent, comp and thing type, and by mod) |
| Sampling | `sample.start` (run a query every N ticks and stream the value on the `sample` topic), `sample.stop`, `sample.list` |
| Watch | `watch.configure`, `watch.events` |
| Spawning and map | `spawn.thing`, `spawn.pawn`, `spawn.blueprint`, `map.setTerrain`, `map.setRoof`, `map.clearRect`, `map.buildRoom`, `map.destroyThing`, `map.moveCamera`, `map.list`, `map.setCurrent`, `map.unforbidAll` |
| Pawns | `pawn.inspect`, `pawn.draft`, `pawn.goto`, `pawn.job`, `pawn.jobs`, `pawn.stopJobs`, `pawn.setWork`, `pawn.setArea`, `pawn.setNeed`, `pawn.setSkill`, `pawn.addHediff`, `pawn.removeHediff`, `pawn.heal`, `pawn.teleport`, `pawn.mentalState`, `pawn.kill`, `pawn.ingest`, `pawn.workDiag` (why a pawn idles), `pawn.wanderDiag` (why it wanders where it does) |
| Things and colony | `thing.forbid`, `thing.designate`, `thing.flick`, `thing.repair`, `thing.setHitPoints`, `thing.destroy`, `thing.use`, `items.count`, `bill.add`, `place.check`, `power.summary`, `refuelable.inspect`, `refuelable.setFuel`, `zone.grow`, `plant.sow`, `plant.designateHarvest`, `plant.setGrowth`, `thing.mine`, `gas.inspect` (vanilla GasGrid) |
| Research, incidents, environment | `research.unlock`, `research.status`, `research.setCurrent`, `incident.fire`, `incident.audit`, `condition.start`, `condition.end`, `condition.list`, `weather.set`, `weather.status`, `letters.recent`, `letters.dismissAll` |
| World and quests | `world.factions`, `world.questSites`, `world.enterSite`, `world.mapIndexOfTile`, `world.sites`, `faction.setGoodwill`, `quest.list`, `quest.generate`, `quest.canRun`, `quest.status`, `quest.advanceTimers`, `quest.accept`, `quest.end` |
| Odyssey travel | `shuttle.inspect`, `shuttle.loadAndLaunch`, `gravship.setSubstructure`, `gravship.launch` |
| Def queries and planning | `build.estimate`, `trade.willTrade`, `recipe.allows` |
| UI | `ui.windows.list`, `ui.windows.close`, `ui.dialog.choose`, `ui.select`, `ui.selection`, `ui.inspect`, `ui.gizmos`, `ui.gizmo.invoke`, `ui.target`, `ui.floatMenu`, `ui.floatMenu.choose`, `ui.designators`, `ui.designate`, `ui.openTab`, `ui.pressKeyBinding`, `ui.screenshot` (alias `sys.screenshot`) |
| Debug and dev | `dev.texture.export`, `dev.texture.recolor`, `debug.listActions`, `debug.invokeAction`, `debug.listSettings`, `debug.setSetting`, `debug.listTweakValues`, `debug.setTweakValue` |
| Inspection and logs | `query.maps`, `query.cell`, `query.things`, `query.thing`, `query.pawns`, `query.defs`, `logs.get`, `logs.counts`, `logs.clear` |
| In-game tests | `tests.list`, `tests.run` (a failing test's screenshot is saved and its path returned) |
| Load audit | `audit.load`: per mod, startup log warnings and errors, def ConfigErrors, missing textures, missing Keyed translations |
| Harmony and AI | `harmony.patches`, `harmony.conflicts` (methods several mods patch, flagging skipping prefixes and stacked transpilers), `harmony.owners`, `pawn.thinkTrace` (every think node tried and the job it chose) |
| Scenarios | `scenario.apply` (see [docs/SCENARIOS.md](docs/SCENARIOS.md)) |
| Screenshots | `ui.screenshot`, `ui.captureRect` (a cell rect at a fixed zoom with the UI hidden; the camera is restored afterwards) |
| Recording | `record.start` (snapshots the game, then logs every command any client runs), `record.stop`, `record.status`; replay with `rimbridge replay` |
| Saves | `game.loadSaveFile` (load any .rws; fails with LOAD_FAILED if the game falls back to the menu) |
| Reflection (off by default) | `reflect.get`, `reflect.set`, `reflect.call` |

### Watch events and stop conditions

Notable events are always recorded and are streamed on the `watch` topic. `watch.configure { stopOn: [...] }` chooses which of them halt `time.stepTicks` and `time.stepUntil`. The client then throws `RimBridgeWatchException` at the tick the event happened.

The available kinds are `colonistDied`, `colonistDowned`, `fire`, `letter`, `incident`, `mentalBreak` and `message`. You can narrow a kind by its detail, for example `fire:indoors`, `letter:ThreatBig`, `incident:RaidEnemy` or `message:NegativeEvent`.

## Extending from another mod

1. Reference `SolarWeb.RimTestBridge.dll` with `Private=false`. Put the code that uses it in an assembly that RimWorld loads **only when the bridge is active**. Players without the bridge then never load a type that references it:

   ```xml
   <!-- YourMod/LoadFolders.xml: list "/" and "1.7" explicitly, a v1.7 block replaces the defaults -->
   <loadFolders><v1.7>
     <li>/</li><li>1.7</li>
     <li IfModActive="SolarWeb.RimTestBridge">TestBridge/1.7</li>
   </v1.7></loadFolders>
   ```

   Kalyphos (`Kalyphos/TestBridge`) is the reference example. Add `SolarWeb.RimTestBridge` to your `loadAfter`, but not to your dependencies.

2. **Commands.** Implement `IBridgeCommandProvider`. It is found automatically. Prefix command names with your mod name, because a duplicate name replaces the earlier command and logs a warning.

   ```csharp
   public sealed class MyModBridgeCommands : IBridgeCommandProvider
   {
       public void RegisterCommands(BridgeCommandRegistry registry)
       {
           registry.Register("mymod.reactor.status", "Reactor temperature and output.", ctx =>
           {
               Map map = ctx.RequireMap();
               var reactor = (Building_Reactor)ctx.RequireThing(map);
               return new { reactor.Temperature, reactor.OutputW };
           }, BridgeParam.Int("thingId", "Reactor thing id.", required: true), BridgeParam.MapIndex);

           registry.RegisterAlias("mymod.oldName", "mymod.reactor.status"); // keep renamed commands working
       }
   }
   ```

   **Extending a built-in command.** `registry.Extend(command, (ctx, result) => new { ... })` runs after the command succeeds and adds the returned fields to its result. Use it to report your mod's state from a generic command instead of copying the command. Kalyphos adds its orbital quest parts to `quest.status` this way, and biosphere compatibility to `pawn.ingest`. An extender can also act on the game, for example to give the colonist `world.enterSite` spawns a pressure suit. It may read the base result, and it sees fields from earlier extenders.

   For work that spans frames, use `RegisterAsync` with an `IFrameContinuation`. Implement `ICancellableContinuation` if it must undo something on timeout or cancel. `ctx.InvokeCommand(name, params)` runs another synchronous command inline.

3. **Events.** Call `BridgeEvents.Publish("mymod.reactor", new { temp })`. It does almost nothing when no client is subscribed, and you can check `BridgeEvents.HasSubscribers(topic)` first.

4. **In-game tests.** Mark methods with `[BridgeTest]`. They run on the main thread and can wait ticks with no RPC overhead:

   ```csharp
   public static class ReactorTests
   {
       [BridgeTest(Category = "MyMod", MaxTicks = 10_000)]
       public static IEnumerator ReactorHeatsUp(BridgeTestContext t)
       {
           var reactor = GenSpawn.Spawn(MyDefOf.Reactor, t.RequireMap.Center, t.RequireMap);
           yield return t.Ticks(2500);
           yield return t.Until(() => ((Building_Reactor)reactor).Temperature > 300, maxTicks: 5000, "reactor reaches 300K");
           t.InRange(((Building_Reactor)reactor).OutputW, 900, 1100, "steady output");
       }
   }
   ```

   - **Signature.** `void Name(BridgeTestContext t)`, or `IEnumerator Name(BridgeTestContext t)`, yielding `t.Ticks(n)`, `t.Frames(n)`, `t.Until(...)` or `null`. Instance methods get a fresh instance for each test.
   - **Setup and teardown.** Use `[BridgeTestSetUp]` and `[BridgeTestTearDown]`.
   - **Programmatic tests.** Implement `IBridgeTestSuite` for data-driven tests.
   - **Failures.** An error logged during a test fails it, unless the test sets `FailOnErrorLog = false`.
   - **Running them.** Use `tests.run`. Progress streams on the `tests` topic.
   - **Inside NUnit.** Each in-game test can show up as its own NUnit case:

   ```csharp
   static IEnumerable<string> InGame() => InGameTestSource.Names(category: "MyMod");
   [TestCaseSource(nameof(InGame))] public Task Run(string name) => InGameTestSource.RunAsync(name);
   ```

## Test harness and CI

`RimWorldProcessHarness.ConnectOrLaunchAsync(HarnessOptions)` attaches to a running game, or launches one. Its options:

- **`IsolatedProfile = true`.** Runs the game against a throwaway `-savedatafolder`. The folder gets a generated `ModsConfig.xml`, which is your `Mods` list, or a copy of your own mod list, with Harmony and RimTestBridge always added. It also gets a `Prefs.xml` with dev mode on, run in background on, and sound off. The folder is deleted afterwards.
- **`ExtraArgs`, `Token`, `AllowReflection`, `KeepOpen`.** `KeepOpen` can also be set with `RIMBRIDGE_KEEP_OPEN=1`.
- **Executable.** The game executable comes from `ExecutablePath`, then `RIMWORLD_EXE`, then the usual Steam path for each OS.
- **Fails fast.** If RimWorld exits before the bridge answers, the error includes the end of `Player.log` and of the bridge's `errors.log`.

The bridge also writes every error and exception to `<save data>/RimTestBridge/errors.log`. The previous session's log is kept as `errors.previous.log`.

`RimWorldProcessHarness.RunIsolatedAsync(options, harness => ...)` launches a throwaway game on a free port, waits for the main menu (or Playing with `QuickTest`), runs your code, then shuts the game down and deletes the profile.

### CI commands

These launch their own throwaway game (your mod list, or `--modlist a,b` / `--modsconfig PATH`) unless you pass `--current`, and return exit code 1 when something is wrong:

```sh
rimbridge check --junit load.xml                 # load audit for every non-official mod
rimbridge check --modlist ludeon.rimworld,my.mod --ticks 2000   # also run 2000 ticks of a quick-test colony
rimbridge saves check saves/ --ticks 600 --junit saves.xml      # every save must load (and run) without errors
rimbridge tests run --category MyMod --junit tests.xml          # in-game [BridgeTest]s, with failure screenshots
rimbridge bisect --error "NullReferenceException.*MyComp"       # smallest set of mods that reproduces an error
```

`bisect` uses delta debugging over your mod list. Harmony, RimTestBridge, Core and any `--keep` mods are always loaded, each probe is closed over its mods' dependencies (from `About.xml`), and the original load order is kept. Each probe is one game launch, so expect about a minute per probe.

### Writing tests

- **Scenarios.** `client.ApplyScenarioFileAsync("lab.yaml")` or `rimbridge scenario lab.yaml` builds rooms, things, pawns, research and conditions from a JSON or YAML spec, and returns the ids of entries you named. See [docs/SCENARIOS.md](docs/SCENARIOS.md).
- **Approval baselines.** `await BaselineAssert.MatchAsync(client, "heater-room", "query.cell", new { x = 40, z = 40 }, ignore: new[] { "thingId" })` stores the result as `Baselines/heater-room.approved.json` next to your test the first time, and fails with a readable diff when it changes. `RIMBRIDGE_UPDATE_BASELINES=1` accepts the new results. The CLI has `rimbridge baseline <name> <command> [json]`.
- **Rect captures.** `await client.CaptureRectAsync(x1, z1, x2, z2)` returns a PNG of just those cells with the UI hidden, at a whole number of pixels per cell, so repeat captures of a rect have the same size. Useful for agents and failure artifacts. The bridge does not compare images: RimWorld isn't deterministic across sessions (generated pawns, random rotations, the simulation itself), so pixel baselines would be flaky.
- **Record and replay.** `rimbridge record start`, then drive the game by hand, through the CLI, or through an agent (MCP: `rimworld_record_start`/`rimworld_record_stop`), then `rimbridge record stop`. `rimbridge replay session.jsonl --verify` restores the starting snapshot, replays every command with thing ids remapped, and reports any call whose outcome or result differs. `--emit-cs Session.cs` turns the recording into an NUnit test.
- **Failure artifacts.** In a `[TearDown]`, call `client.CaptureFailureArtifactsAsync(name, dir, logSeq, (path, desc) => TestContext.AddTestAttachment(path, desc))` to keep a screenshot and the game log for each failed test.
- **Reports.** `TestReportWriter.WriteJUnit(...)` / `WriteTrx(...)` write CI reports from any list of results; `rimbridge check`, `saves check` and `tests run` take `--junit` / `--trx`.

### Debugging

- `perf.tickBreakdown { ticks: 600 }` times every MapComponent, GameComponent, WorldComponent, ThingComp and Thing tick override while stepping, and reports self and inclusive ms per tick by type and by mod. `perf.patches` does the same for Harmony patch methods.
- `harmony.conflicts` lists methods that more than one mod patches, flags bool prefixes that can skip the original (and other mods' patches) and methods with several transpilers. `harmony.patches { type, method }` shows every patch on a method with owner, mod and priority.
- `pawn.thinkTrace { pawnId }` runs the pawn's think trees once, as the job tracker does, and returns every node tried with the job it issued, so you can see why a pawn does (or doesn't do) something. `pawn.workDiag` and `pawn.wanderDiag` dig into work givers and wandering.
- `rimbridge sample query.cell '{"x":40,"z":40}' --path temperature --every 250 --out temp.csv` streams a value as the game runs.

## Security

- The server binds to `127.0.0.1` only and speaks WebSocket only. Plain HTTP gets `426`.
- On the upgrade, the server rejects any `Host` that isn't `127.0.0.1`, `localhost` or `[::1]`, which blocks DNS rebinding. It also rejects any request that carries an `Origin` header, which blocks web pages.
- You can set a token, in the settings or with `-testbridge-token`. Clients must then send `Authorization: Bearer <token>` or `?token=`. The client reads `RIMBRIDGE_TOKEN`.
- `reflect.*` can read and write anything in the game and can corrupt a save. It stays off unless you enable it in the settings or pass `-testbridge-reflection`.

## Tests

```powershell
dotnet test tests/RimTestBridge.Tests --filter "Category!=LiveRimWorld"      # no game needed
$env:RIMBRIDGE_RUN_LIVE = "1"; dotnet test tests/RimTestBridge.Tests --filter "Category=LiveRimWorld"
```
