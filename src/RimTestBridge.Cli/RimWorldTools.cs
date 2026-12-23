using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using SolarWeb.RimTestBridge.Client;

namespace SolarWeb.RimTestBridge.Cli;

[McpServerToolType]
public sealed class RimWorldTools
{
    public const int DefaultMaxChars = 12_000;

    internal static readonly JsonSerializerOptions CompactJson = new()
    {
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly BridgeSession session;

    public RimWorldTools(BridgeSession session) => this.session = session;

    private RimBridgeClient Client => session.Client;

    // ---- Lifecycle & Orientation (4) -----------------------------------------------------------

    [McpServerTool(Name = "rimworld_launch"), Description("Starts RimWorld with the bridge (or attaches to a running one) and waits until ready. quickTest=true loads a test colony; isolated=true uses a throwaway profile.")]
    public async Task<CallToolResult> Launch(bool quickTest = false, bool isolated = false, CancellationToken ct = default)
    {
        try
        {
            if (session.Harness != null) return Text("Already launched by this server.");
            var options = new HarnessOptions { Port = session.Port, Token = session.Token, QuickTest = quickTest, IsolatedProfile = isolated, KeepOpen = true };
            session.Harness = await RimWorldProcessHarness.ConnectOrLaunchAsync(options, ct);
            var h = await Client.WaitUntilReadyAsync(TimeSpan.FromSeconds(120), ct);
            return Text(JsonSerializer.Serialize(new { launched = session.Harness.Process != null, pid = h.Pid, state = h.ProgramState, tick = h.TicksGame, maps = h.MapCount }, CompactJson));
        }
        catch (Exception ex) { return Error(ex.Message); }
    }

    [McpServerTool(Name = "rimworld_health"), Description("Fast off-main-thread check: program state, tick, paused, map count, protocol version.")]
    public async Task<CallToolResult> Health(CancellationToken ct = default)
    {
        var h = await Client.TryGetHealthAsync(ct);
        return h == null
            ? Error($"No RimTestBridge on ws://127.0.0.1:{session.Port}/. Start with rimworld_launch or launch RimWorld with -testbridge.")
            : Text(JsonSerializer.Serialize(h, CompactJson));
    }

    [McpServerTool(Name = "rimworld_overview"), Description("One-call game snapshot: state, tick, active map, colonists (id/name/pos/job/health), open windows, log error/warning counts, and recent watch events. Call this first to orient.")]
    public Task<CallToolResult> Overview(int? mapIndex = null, CancellationToken ct = default) =>
        Wrap(() => Client.OverviewAsync(mapIndex, ct));

    [McpServerTool(Name = "rimworld_game"), Description("Game lifecycle & isolation. action: quickTest, newGame, loadSave, save, listSaves, mainMenu, isolation, snapshot, restore, snapshots, seed.")]
    public Task<CallToolResult> Game(
        [Description("quickTest|newGame|loadSave|save|listSaves|mainMenu|isolation|snapshot|restore|snapshots|seed")] string action,
        [Description("Action parameters (e.g. {name:'base'} for snapshot/restore, {all:false} for isolation, {seed:42} for seed).")] JsonElement? parameters = null,
        CancellationToken ct = default)
    {
        string? cmd = action.Trim().ToLowerInvariant() switch
        {
            "quicktest" => "game.quickTest",
            "newgame" => "game.newGame",
            "loadsave" => "game.loadSave",
            "save" => "game.save",
            "listsaves" => "game.listSaves",
            "mainmenu" => "game.mainMenu",
            "isolation" => "game.isolation",
            "snapshot" => "game.snapshot",
            "restore" => "game.restore",
            "snapshots" => "game.snapshots",
            "seed" => "game.seed",
            _ => null
        };
        if (cmd == null) return Task.FromResult(Error($"Unknown game action '{action}'. Expected: quickTest, newGame, loadSave, save, listSaves, mainMenu, isolation, snapshot, restore, snapshots, seed."));
        int timeout = cmd is "game.quickTest" or "game.newGame" or "game.loadSave" or "game.restore" ? 180_000 : 30_000;
        return Wrap(() => Client.InvokeAsync(cmd, parameters, timeout, ct));
    }

    // ---- Discovery & Generic Escape Hatch (3) --------------------------------------------------

    [McpServerTool(Name = "rimworld_commands"), Description("Discover bridge commands. No filter returns compact categories; a filter (e.g. 'kalyphos.', 'quest.', 'harmony.') returns compact signatures; an exact command name returns its full parameter schema.")]
    public Task<CallToolResult> ListCommands(
        [Description("Category prefix, substring, or exact command name.")] string? filter = null,
        [Description("Optional override: categories | compact | full.")] string? detail = null,
        CancellationToken ct = default) =>
        Wrap(() => Client.InvokeAsync("bridge.commands", new { filter, detail }, ct: ct));

    [McpServerTool(Name = "rimworld_call"), Description("Runs any bridge command (built-in or mod). Use select=['path1','path2'] to return only needed fields. Errors include close command/def suggestions and usage signatures.")]
    public Task<CallToolResult> Call(
        [Description("Command name, e.g. 'kalyphos.atmosphere.status', 'quest.list', 'harmony.conflicts'.")] string command,
        [Description("Parameters object.")] JsonElement? parameters = null,
        [Description("Optional JSON paths to project from the result, e.g. ['position','curJob.def'].")] string[]? select = null,
        [Description("Server-side timeout in ms (default 30000).")] int? timeoutMs = null,
        [Description("Max response characters (default 12000).")] int maxChars = DefaultMaxChars,
        CancellationToken ct = default) =>
        Wrap(async () =>
        {
            var env = await Client.InvokeRawAsync(command, parameters, timeoutMs, includeLogs: true, ct, select);
            var errors = env.Logs?.Where(l => l.Level != "Message").Select(l => $"[{l.Level}] {l.Message}").Take(15).ToList();
            return JsonSerializer.SerializeToElement(new
            {
                result = env.Result,
                ticksGame = env.TicksGame,
                durationMs = env.DurationMs >= 500 ? env.DurationMs : (double?)null,
                logs = errors is { Count: > 0 } ? errors : null
            }, CompactJson);
        }, maxChars);

    [McpServerTool(Name = "rimworld_batch"), Description("Runs multiple commands in one round-trip with ${id} / ${id.path} / ${0} chaining. Items: [{command, params, id?, silent?, select?}]. Use returnMode='last'|'named'|'summary' to avoid echoing setup results.")]
    public Task<CallToolResult> Batch(
        [Description("Array of {command, params?, id?, silent?, select?}.")] JsonElement items,
        [Description("all | last | named | summary (default 'all').")] string returnMode = "all",
        bool stopOnError = true,
        int? timeoutMs = null,
        int maxChars = DefaultMaxChars,
        CancellationToken ct = default) =>
        Wrap(async () =>
        {
            var list = items.EnumerateArray().Select(i => new BridgeBatchItem(
                i.GetProperty("command").GetString()!,
                i.TryGetProperty("params", out var p) && p.ValueKind != JsonValueKind.Null ? p : null,
                i.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String ? idEl.GetString() : null,
                i.TryGetProperty("silent", out var sil) && sil.ValueKind == JsonValueKind.True,
                ReadSelect(i))).ToList();
            return await Client.BatchRawAsync(list, stopOnError, returnMode, timeoutMs, ct);
        }, maxChars);

    // ---- Time & Waiting (2) --------------------------------------------------------------------

    [McpServerTool(Name = "rimworld_step_ticks"), Description("Advances the game deterministically by N ticks (60=1s, 2500=1h, 60000=1d) and pauses. Stops early on watch events configured via watch.configure.")]
    public Task<CallToolResult> StepTicks(int count, bool stopOnError = false, CancellationToken ct = default) =>
        Wrap(() => Client.InvokeAsync("time.stepTicks", new { count, stopOnError, maxTicksPerFrame = 250 }, Math.Max(60_000, count * 2), ct));

    [McpServerTool(Name = "rimworld_step_until"), Description("Steps ticks until a query command's result satisfies a condition. Ops: == != < <= > >= contains exists notExists truthy falsy.")]
    public Task<CallToolResult> StepUntil(
        string command,
        JsonElement? parameters,
        [Description("JSON path into the result, e.g. 'position.x' or 'count'.")] string path,
        string op,
        JsonElement? value,
        int maxTicks,
        int checkEvery = 1,
        CancellationToken ct = default) =>
        Wrap(() => Client.InvokeAsync("time.stepUntil", new { command, @params = parameters, path, op, value, maxTicks, checkEvery }, Math.Max(60_000, maxTicks * 2), ct));

    // ---- Queries & Inspection (4) --------------------------------------------------------------

    [McpServerTool(Name = "rimworld_query_pawns"), Description("Lists spawned pawns (compact by default: pawnId, name, kindDef, faction, pos, curJob).")]
    public Task<CallToolResult> QueryPawns(
        [Description("'player' or faction name.")] string? faction = null,
        bool includeHediffs = false,
        int limit = 50,
        int? mapIndex = null,
        CancellationToken ct = default) =>
        Wrap(() => Client.InvokeAsync("query.pawns", new { faction, includeHediffs, limit, mapIndex }, ct: ct));

    [McpServerTool(Name = "rimworld_query_things"), Description("Queries spawned things on the map by defName, category, or rect (x1,z1..x2,z2).")]
    public Task<CallToolResult> QueryThings(
        string? defName = null,
        [Description("Building, Item, Pawn, Plant, etc.")] string? category = null,
        int? x1 = null, int? z1 = null, int? x2 = null, int? z2 = null,
        int limit = 50,
        int? mapIndex = null,
        CancellationToken ct = default) =>
        Wrap(() => Client.InvokeAsync("query.things", new { defName, category, x1, z1, x2, z2, limit, mapIndex }, ct: ct));

    [McpServerTool(Name = "rimworld_query_cell"), Description("Inspects terrain, roof, temperature, room, and things at cell (x, z).")]
    public Task<CallToolResult> QueryCell(int x, int z, int? mapIndex = null, CancellationToken ct = default) =>
        Wrap(() => Client.InvokeAsync("query.cell", new { x, z, mapIndex }, ct: ct));

    [McpServerTool(Name = "rimworld_query_defs"), Description("Searches DefDatabase<T>. defType: ThingDef, PawnKindDef, TerrainDef, RoofDef, BiomeDef, HediffDef, ScenarioDef, FactionDef.")]
    public Task<CallToolResult> QueryDefs(string defType, string? search = null, int limit = 50, CancellationToken ct = default) =>
        Wrap(() => Client.InvokeAsync("query.defs", new { defType, search, limit }, ct: ct));

    // ---- Pawn Control (2) ----------------------------------------------------------------------

    [McpServerTool(Name = "rimworld_pawn_inspect"), Description("Inspects a pawn by pawnId or name. Pass sections=['job','needs','hediffs','skills','capacities','traits','work','equipment'] or brief=true to save tokens.")]
    public Task<CallToolResult> PawnInspect(
        [Description("Integer pawnId or pawn name (e.g. 1234 or 'Alice').")] JsonElement pawn,
        string[]? sections = null,
        bool brief = false,
        int? mapIndex = null,
        CancellationToken ct = default) =>
        Wrap(() => Client.InvokeAsync("pawn.inspect", new { pawnId = pawn, sections, brief, mapIndex }, ct: ct));

    [McpServerTool(Name = "rimworld_pawn_act"), Description("Control a pawn (by pawnId or name). action: draft, goto, stopJobs, teleport, heal, setWork, setNeed, setSkill, addHediff, removeHediff, kill, jobs, workDiag, thinkTrace.")]
    public Task<CallToolResult> PawnAct(
        [Description("draft|goto|stopJobs|teleport|heal|setWork|setNeed|setSkill|addHediff|removeHediff|kill|jobs|workDiag|thinkTrace")] string action,
        [Description("Integer pawnId or pawn name.")] JsonElement pawn,
        [Description("Action-specific params (e.g. {x:10,z:12} for goto/teleport, {drafted:true} for draft, {need:'Food',level:0.5} for setNeed).")] JsonElement? parameters = null,
        int? mapIndex = null,
        CancellationToken ct = default)
    {
        string? cmd = action.Trim().ToLowerInvariant() switch
        {
            "draft" => "pawn.draft",
            "goto" => "pawn.goto",
            "stopjobs" => "pawn.stopJobs",
            "teleport" => "pawn.teleport",
            "heal" => "pawn.heal",
            "setwork" => "pawn.setWork",
            "setneed" => "pawn.setNeed",
            "setskill" => "pawn.setSkill",
            "addhediff" => "pawn.addHediff",
            "removehediff" => "pawn.removeHediff",
            "kill" => "pawn.kill",
            "jobs" => "pawn.jobs",
            "workdiag" => "pawn.workDiag",
            "thinktrace" => "pawn.thinkTrace",
            _ => null
        };
        if (cmd == null) return Task.FromResult(Error($"Unknown pawn action '{action}'."));
        var merged = MergeParams(parameters, ("pawnId", pawn), ("mapIndex", mapIndex.HasValue ? JsonSerializer.SerializeToElement(mapIndex.Value) : (JsonElement?)null));
        return Wrap(() => Client.InvokeAsync(cmd, merged, ct: ct));
    }

    // ---- Spawning, Map & Scenarios (3) ---------------------------------------------------------

    [McpServerTool(Name = "rimworld_spawn"), Description("Spawns a thing (defName), pawn (kindDef), or blueprint (defName) at (x, z).")]
    public Task<CallToolResult> Spawn(
        [Description("thing | pawn | blueprint")] string kind,
        [Description("ThingDef, PawnKindDef, or BuildableDef defName.")] string defName,
        int x, int z,
        [Description("Optional extra params (stuff, rot, stackCount, faction, name, drafted, quality).")] JsonElement? options = null,
        int? mapIndex = null,
        CancellationToken ct = default)
    {
        string k = kind.Trim().ToLowerInvariant();
        string? cmd = k switch { "thing" => "spawn.thing", "pawn" => "spawn.pawn", "blueprint" => "spawn.blueprint", _ => null };
        if (cmd == null) return Task.FromResult(Error($"Unknown spawn kind '{kind}'. Expected: thing, pawn, blueprint."));
        string defKey = k == "pawn" ? "kindDef" : "defName";
        var merged = MergeParams(options,
            (defKey, JsonSerializer.SerializeToElement(defName)),
            ("x", JsonSerializer.SerializeToElement(x)),
            ("z", JsonSerializer.SerializeToElement(z)),
            ("mapIndex", mapIndex.HasValue ? JsonSerializer.SerializeToElement(mapIndex.Value) : (JsonElement?)null));
        return Wrap(() => Client.InvokeAsync(cmd, merged, ct: ct));
    }

    [McpServerTool(Name = "rimworld_map_edit"), Description("Edit map terrain/roof/rooms/things or move camera. action: buildRoom, clearRect, setTerrain, setRoof, destroyThing, moveCamera, unforbidAll.")]
    public Task<CallToolResult> MapEdit(
        [Description("buildRoom|clearRect|setTerrain|setRoof|destroyThing|moveCamera|unforbidAll")] string action,
        [Description("Action parameters (e.g. {x:60,z:60,width:9,height:7,doorSide:'south'} for buildRoom).")] JsonElement? parameters = null,
        CancellationToken ct = default)
    {
        string? cmd = action.Trim().ToLowerInvariant() switch
        {
            "buildroom" => "map.buildRoom",
            "clearrect" => "map.clearRect",
            "setterrain" => "map.setTerrain",
            "setroof" => "map.setRoof",
            "destroything" => "map.destroyThing",
            "movecamera" => "map.moveCamera",
            "unforbidall" => "map.unforbidAll",
            _ => null
        };
        if (cmd == null) return Task.FromResult(Error($"Unknown map_edit action '{action}'."));
        return Wrap(() => Client.InvokeAsync(cmd, parameters, ct: ct));
    }

    [McpServerTool(Name = "rimworld_scenario"), Description("Builds a multi-entity test setup in one call (seed, isolation, weather, research, clear, terrain, roof, rooms, things, pawns with skills/needs/hediffs, commands). Supports ${id} and ${id.path} references.")]
    public Task<CallToolResult> Scenario(
        [Description("Scenario spec object (sections: seed, isolation, weather, conditions, research, clear, terrain, roof, rooms, things, pawns, commands).")] JsonElement spec,
        int? mapIndex = null,
        CancellationToken ct = default) =>
        Wrap(async () =>
        {
            var r = await Client.InvokeAsync("scenario.apply", new { spec, mapIndex }, 60_000, ct);
            return JsonSerializer.SerializeToElement(new
            {
                ok = true,
                steps = r.GetProperty("steps").GetInt32(),
                ids = r.GetProperty("ids")
            }, CompactJson);
        });

    // ---- UI & Visuals (2) ----------------------------------------------------------------------

    [McpServerTool(Name = "rimworld_ui"), Description("Drive RimWorld UI. action: windows, closeWindow, chooseDialog, select, selection, gizmos, invokeGizmo, floatMenu, chooseFloatMenu, openTab, pressKey.")]
    public Task<CallToolResult> Ui(
        [Description("windows|closeWindow|chooseDialog|select|selection|gizmos|invokeGizmo|floatMenu|chooseFloatMenu|openTab|pressKey")] string action,
        [Description("Action parameters.")] JsonElement? parameters = null,
        CancellationToken ct = default)
    {
        string? cmd = action.Trim().ToLowerInvariant() switch
        {
            "windows" => "ui.windows.list",
            "closewindow" => "ui.windows.close",
            "choosedialog" => "ui.dialog.choose",
            "select" => "ui.select",
            "selection" => "ui.selection",
            "gizmos" => "ui.gizmos",
            "invokegizmo" => "ui.gizmo.invoke",
            "floatmenu" => "ui.floatMenu",
            "choosefloatmenu" => "ui.floatMenu.choose",
            "opentab" => "ui.openTab",
            "presskey" => "ui.pressKeyBinding",
            _ => null
        };
        if (cmd == null) return Task.FromResult(Error($"Unknown ui action '{action}'."));
        return Wrap(() => Client.InvokeAsync(cmd, parameters, ct: ct));
    }

    [McpServerTool(Name = "rimworld_screenshot"), Description("Captures the RimWorld window (or a cropped map cell rect x1,z1..x2,z2 with UI hidden) as PNG, downscaled to maxWidth (default 1024) to save vision tokens.")]
    public async Task<CallToolResult> Screenshot(
        int? x1 = null, int? z1 = null, int? x2 = null, int? z2 = null,
        [Description("Max image width in pixels (default 1024; 0 for native resolution).")] int maxWidth = 1024,
        int? mapIndex = null,
        CancellationToken ct = default)
    {
        try
        {
            int? mw = maxWidth > 0 ? maxWidth : null;
            byte[] png;
            if (x1.HasValue && z1.HasValue && x2.HasValue && z2.HasValue)
            {
                var r = await Client.InvokeAsync("ui.captureRect", new { x1, z1, x2, z2, maxWidth = mw, mapIndex, includeData = true }, 30_000, ct);
                png = Convert.FromBase64String(r.GetProperty("base64").GetString()!);
            }
            else
            {
                png = await Client.ScreenshotAsync(mw, ct);
            }
            return new CallToolResult { Content = new List<ContentBlock> { ImageContentBlock.FromBytes(png, "image/png") } };
        }
        catch (Exception ex) { return Error(ex.Message); }
    }

    // ---- Observability, Tests & Recording (3) --------------------------------------------------

    [McpServerTool(Name = "rimworld_events"), Description("Returns buffered game events after sinceSeq (subscribing on first use): logs, watch, state, tick, tests, or mod topics. Pass back lastSeq.")]
    public Task<CallToolResult> Events(
        [Description("Topics, e.g. ['watch','logs'].")] string[] topics,
        long sinceSeq = 0,
        int waitMs = 0,
        int max = 50,
        [Description("For logs: Message, Warning, or Error (default Warning).")] string? logLevel = "Warning",
        CancellationToken ct = default) =>
        Wrap(async () =>
        {
            await session.EnsureSubscribedAsync(topics, new SubscribeOptions { LogLevel = logLevel, TickInterval = 2500 }, ct);
            var events = await session.EventsSinceAsync(topics, sinceSeq, Math.Clamp(waitMs, 0, 60_000), Math.Clamp(max, 1, 500), ct);
            return JsonSerializer.SerializeToElement(new
            {
                count = events.Count,
                lastSeq = events.Count > 0 ? events[^1].Seq : sinceSeq,
                dropped = Client.DroppedEvents > 0 ? Client.DroppedEvents : (long?)null,
                events = events.Select(e => new { e.Topic, e.Seq, e.TicksGame, e.Data })
            }, CompactJson);
        });

    [McpServerTool(Name = "rimworld_run_tests"), Description("Runs in-game [BridgeTest] methods. Returns a compact pass summary and full details for any failing tests.")]
    public Task<CallToolResult> RunTests(string? filter = null, string? category = null, CancellationToken ct = default) =>
        Wrap(async () =>
        {
            var results = await Client.RunInGameTestsAsync(filter, category, ct: ct);
            var failed = results.Where(r => !r.Passed).Select(r => new { r.Name, r.Outcome, r.Message, r.Ticks, r.Screenshot, r.Errors }).ToList();
            return JsonSerializer.SerializeToElement(new
            {
                total = results.Count,
                passed = results.Count(r => r.Passed),
                failedCount = failed.Count,
                failed = failed.Count > 0 ? failed : null
            }, CompactJson);
        });

    [McpServerTool(Name = "rimworld_record"), Description("Record commands to JSONL for replay / NUnit emission. action: start, stop, status.")]
    public Task<CallToolResult> Record(
        [Description("start | stop | status")] string action,
        string? path = null,
        bool includeReads = false,
        CancellationToken ct = default) =>
        action.Trim().ToLowerInvariant() switch
        {
            "start" => Wrap(() => Client.StartRecordingAsync(path, includeReads, ct)),
            "stop" => Wrap(() => Client.StopRecordingAsync(ct)),
            "status" => Wrap(() => Client.InvokeAsync("record.status", ct: ct)),
            _ => Task.FromResult(Error($"Unknown record action '{action}'. Expected: start, stop, status."))
        };

    // ---- Helpers -------------------------------------------------------------------------------

    public static string TruncateIfNeeded(string text, int maxChars)
    {
        if (maxChars <= 0 || text.Length <= maxChars) return text;
        int omitted = text.Length - maxChars;
        return text[..maxChars] + $"... [truncated {omitted} chars; use select/limit/sections to narrow]";
    }

    private static List<string>? ReadSelect(JsonElement item)
    {
        if (!item.TryGetProperty("select", out var sel)) return null;
        if (sel.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(sel.GetString()))
            return new List<string> { sel.GetString()! };
        if (sel.ValueKind == JsonValueKind.Array)
            return sel.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(x.GetString())).Select(x => x.GetString()!).ToList();
        return null;
    }

    private static Dictionary<string, JsonElement> MergeParams(JsonElement? baseParams, params (string key, JsonElement? value)[] overrides)
    {
        var dict = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        if (baseParams is { ValueKind: JsonValueKind.Object } obj)
        {
            foreach (var p in obj.EnumerateObject())
                dict[p.Name] = p.Value.Clone();
        }
        foreach (var (key, val) in overrides)
            if (val.HasValue && val.Value.ValueKind != JsonValueKind.Null)
                dict[key] = val.Value;
        return dict;
    }

    private static async Task<CallToolResult> Wrap(Func<Task<JsonElement>> action, int maxChars = DefaultMaxChars)
    {
        try
        {
            var el = await action();
            return Text(TruncateIfNeeded(el.GetRawText(), maxChars));
        }
        catch (RimBridgeException ex) { return Error(ex.Message); }
        catch (TimeoutException ex) { return Error(ex.Message); }
        catch (KeyNotFoundException ex) { return Error("Bad input: " + ex.Message); }
        catch (InvalidOperationException ex) { return Error("Bad input: " + ex.Message); }
    }

    private static CallToolResult Text(string text) => new() { Content = new List<ContentBlock> { new TextContentBlock { Text = text } } };

    private static CallToolResult Error(string message) => new() { IsError = true, Content = new List<ContentBlock> { new TextContentBlock { Text = message } } };
}
