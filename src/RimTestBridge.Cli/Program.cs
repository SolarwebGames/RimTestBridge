using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SolarWeb.RimTestBridge.Cli;
using SolarWeb.RimTestBridge.Client;

const string McpServerInstructions = """
RimTestBridge controls a running RimWorld 1.7 instance.
- Orient fast: call rimworld_overview first (state, tick, map, colonists, windows, log counts in 1 call).
- Coordinates are (x, z) ints; mapIndex defaults to the current map. Pawn tools accept integer pawnId or pawn name.
- Multi-entity setup: use rimworld_scenario (rooms, things, pawns with skills/needs/hediffs in 1 call).
- Multi-step workflows: use rimworld_batch with id + ${id} / ${id.path} / ${0} chaining and returnMode='last'|'named'|'summary' to avoid extra turns and setup noise.
- Keep responses small: use sections on rimworld_pawn_inspect, select=['path1','path2'] on rimworld_call, and rect (x1,z1,x2,z2) + maxWidth on rimworld_screenshot.
- For mod or less-common commands (e.g. kalyphos.*, quest.*, harmony.*, perf.*), call rimworld_commands(filter) then rimworld_call.
""";

const string Usage = """
rimbridge - RimTestBridge command-line client

Usage: rimbridge [--port N] [--token T] <command> [args]

  health                          Bridge and game state
  overview                        Compact snapshot of state, map, colonists, windows and logs
  commands [filter] [--full] [--json]
                                  List command categories or compact signatures
  help <command>                  Show full parameter schema and aliases for one command
  call <command> [json|@file]     Run one command, e.g. call spawn.thing '{"defName":"Steel","x":10,"z":10}'
       [--select p1,p2] [--timeout ms]
  batch <file.json> [--continue] [--return all|last|named|summary]
                                  Run [{command, params, id?, silent?, select?}, ...] in one request
  stream <topic...> [--level L]   Print events as JSON lines until Ctrl+C (logs watch state tick tests frame ...)
       [--tick-interval N]
  screenshot <out.png> [--max-width N]
                                  Save a PNG of the game window
  tests list [filter]             List in-game tests
  tests run [filter] [--category C] [--junit F] [--trx F]
  launch [--quicktest] [--isolated] [--reflection] [--hotreload] [--exe PATH] [--keep]
                                  Start RimWorld with the bridge and wait until it answers
  mcp                             Run as a stdio MCP server (for Claude Code and other agents)

CI and quality (each launches a throwaway game unless --current):
  check [--mods a,b] [--fail-on error|warning] [--ticks N] [--include-official] [--junit F] [--trx F]
                                  Load audit per mod: log errors, ConfigErrors, missing textures and
                                  translations. Exit 1 on problems. Load set: your mod list, or
                                  --modlist a,b / --modsconfig PATH.
  saves check <files|folders> [--ticks N] [--fail-on-warnings] [--junit F]
                                  Load each save and report errors (Scribe, missing defs, exceptions)
  bisect (--error REGEX | --any-error) [--modlist a,b | --modsconfig PATH] [--keep ids] [--ticks N]
                                  Find the smallest set of mods that reproduces an error
Debugging (running game):
  sample <command> [json] [--path P] [--every N] [--count N] [--out F.csv]
                                  Stream a value every N ticks (e.g. a room's temperature)
Test authoring (running game):
  scenario <file.json|yaml>       Build a test setup from a declarative spec (docs/SCENARIOS.md)
  baseline <name> <command> [json] [--ignore p] [--dir D] [--update]
                                  Approval test: compare a command's result with a stored baseline
  record start [path] [--no-reads] | record stop | record status
  replay <file.jsonl> [--verify] [--ignore p] [--no-restore] [--emit-cs Out.cs] [--class Name]
                                  Replay a recorded session from its starting snapshot (ids remapped),
                                  or turn it into an NUnit test
Shared: --exe PATH, --game-port N (default: a free port for throwaway games), --startup-minutes N.

Environment: RIMBRIDGE_PORT, RIMBRIDGE_TOKEN, RIMWORLD_EXE.
""";

var argList = args.ToList();
int port = int.TryParse(Environment.GetEnvironmentVariable("RIMBRIDGE_PORT"), out int envPort) ? envPort : 8765;
string? token = Environment.GetEnvironmentVariable("RIMBRIDGE_TOKEN");
if (TakeOption(argList, "--port") is { } portRaw) port = int.Parse(portRaw);
if (TakeOption(argList, "--token") is { } tokenRaw) token = tokenRaw;

if (argList.Count == 0 || argList[0] is "-h" or "--help" or "help")
{
    Console.WriteLine(Usage);
    return 0;
}

string verb = argList[0];
argList.RemoveAt(0);

if (verb == "mcp")
{
    var builder = Host.CreateApplicationBuilder();
    builder.Logging.ClearProviders();
    builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace); // stdout carries the protocol
    builder.Services.AddSingleton(new BridgeSession(port, token));
    builder.Services
        .AddMcpServer(o =>
        {
            o.ServerInfo = new() { Name = "rimworld", Version = "3.0.0" };
            o.ServerInstructions = McpServerInstructions;
        })
        .WithStdioServerTransport()
        .WithTools<RimWorldTools>();
    await builder.Build().RunAsync();
    return 0;
}

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
await using var client = new RimBridgeClient(port, token);
var json = new JsonSerializerOptions { WriteIndented = true };

try
{
    switch (verb)
    {
        case "health":
        {
            var h = await client.TryGetHealthAsync(cts.Token);
            if (h == null)
            {
                Console.Error.WriteLine($"No RimTestBridge on ws://127.0.0.1:{port}/");
                return 2;
            }
            Print(JsonSerializer.SerializeToElement(h));
            return 0;
        }
        case "overview":
            Print(await client.OverviewAsync(ct: cts.Token));
            return 0;

        case "commands":
        {
            bool full = argList.Remove("--full");
            bool asJson = argList.Remove("--json");
            string? filter = argList.FirstOrDefault();
            string? detail = full ? "full" : null;
            var res = await client.InvokeAsync("bridge.commands", new { filter, detail }, ct: cts.Token);
            if (asJson || full) { Print(res); return 0; }
            string mode = res.TryGetProperty("detail", out var dm) ? dm.GetString() ?? "" : "";
            if (mode == "categories" && res.TryGetProperty("categories", out var cats))
            {
                Console.WriteLine($"{"Category",-28} {"Count",5}  Examples");
                foreach (var c in cats.EnumerateArray())
                {
                    string cat = c.GetProperty("category").GetString()!;
                    int cnt = c.GetProperty("count").GetInt32();
                    string ex = string.Join(", ", c.GetProperty("examples").EnumerateArray().Select(e => e.GetString()));
                    Console.WriteLine($"{cat,-28} {cnt,5}  {ex}");
                }
                Console.WriteLine($"\n{res.GetProperty("count").GetInt32()} commands total. Run `rimbridge commands <prefix>` or `rimbridge help <command>`.");
            }
            else if (mode == "compact" && res.TryGetProperty("commands", out var lines))
            {
                foreach (var l in lines.EnumerateArray()) Console.WriteLine(l.GetString());
            }
            else
            {
                Print(res);
            }
            return 0;
        }
        case "help":
        {
            if (argList.Count == 0) { Console.WriteLine(Usage); return 0; }
            var res = await client.InvokeAsync("bridge.commands", new { filter = argList[0], detail = "full" }, ct: cts.Token);
            var cmds = res.GetProperty("commands").EnumerateArray().ToList();
            if (cmds.Count == 0) { Console.Error.WriteLine($"No command matching '{argList[0]}'."); return 1; }
            foreach (var c in cmds)
            {
                Console.WriteLine($"{c.GetProperty("name").GetString()}  ({c.GetProperty("source").GetString()}{(c.GetProperty("isAsync").GetBoolean() ? ", async" : "")})");
                Console.WriteLine($"  {c.GetProperty("description").GetString()}");
                if (c.TryGetProperty("params", out var ps) && ps.ValueKind == JsonValueKind.Array)
                {
                    foreach (var p in ps.EnumerateArray())
                        Console.WriteLine($"  - {p.GetProperty("name").GetString()}{(p.GetProperty("required").GetBoolean() ? "*" : "?")} ({p.GetProperty("type").GetString()}): {p.GetProperty("description").GetString()}");
                }
                if (c.TryGetProperty("aliases", out var al) && al.ValueKind == JsonValueKind.Array)
                    Console.WriteLine($"  Aliases: {string.Join(", ", al.EnumerateArray().Select(a => a.GetString()))}");
            }
            return 0;
        }

        case "call":
        {
            if (argList.Count == 0) throw new ArgumentException("call needs a command name.");
            int? timeout = TakeOption(argList, "--timeout") is { } t ? int.Parse(t) : null;
            string[]? select = TakeOption(argList, "--select")?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            string command = argList[0];
            JsonElement? p = argList.Count > 1 ? ParseJsonArg(argList[1]) : null;
            var env = await client.InvokeRawAsync(command, p, timeout, includeLogs: true, cts.Token, select);
            Print(env.Result ?? default);
            foreach (var log in env.Logs ?? new())
                if (log.Level != "Message") Console.Error.WriteLine($"[{log.Level}] {log.Message}");
            return 0;
        }
        case "batch":
        {
            bool cont = argList.Remove("--continue");
            string? retMode = TakeOption(argList, "--return");
            if (argList.Count == 0) throw new ArgumentException("batch needs a JSON file.");
            var doc = ParseJsonArg("@" + argList[0].TrimStart('@'));
            var items = doc.EnumerateArray().Select(i => new BridgeBatchItem(
                i.GetProperty("command").GetString()!,
                i.TryGetProperty("params", out var pp) && pp.ValueKind != JsonValueKind.Null ? pp : null,
                i.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String ? idEl.GetString() : null,
                i.TryGetProperty("silent", out var sil) && sil.ValueKind == JsonValueKind.True));
            var r = await client.BatchRawAsync(items, stopOnError: !cont, returnMode: retMode, ct: cts.Token);
            Print(r);
            return r.TryGetProperty("failed", out var f) && f.GetBoolean() ? 1 : 0;
        }
        case "stream":
        {
            string? level = TakeOption(argList, "--level");
            int? interval = TakeOption(argList, "--tick-interval") is { } ti ? int.Parse(ti) : null;
            if (argList.Count == 0) argList.AddRange(new[] { "logs", "watch", "state" });
            await client.SubscribeAsync(argList, new SubscribeOptions { LogLevel = level, TickInterval = interval }, cts.Token);
            Console.Error.WriteLine($"Streaming {string.Join(", ", argList)} - Ctrl+C to stop.");
            try
            {
                await foreach (var e in client.ReadEventsAsync(cts.Token))
                    Console.WriteLine(JsonSerializer.Serialize(new { e.Topic, e.Seq, e.TicksGame, e.Data }));
            }
            catch (OperationCanceledException) { }
            return 0;
        }
        case "screenshot":
        {
            int? maxWidth = TakeOption(argList, "--max-width") is { } mw ? int.Parse(mw) : null;
            string outPath = argList.FirstOrDefault() ?? $"rimworld_{DateTime.Now:yyyyMMdd_HHmmss}.png";
            byte[] png = await client.ScreenshotAsync(maxWidth, cts.Token);
            await File.WriteAllBytesAsync(outPath, png, cts.Token);
            Console.WriteLine(Path.GetFullPath(outPath));
            return 0;
        }
        case "tests":
        {
            string sub = argList.FirstOrDefault() ?? "list";
            if (argList.Count > 0) argList.RemoveAt(0);
            string? category = TakeOption(argList, "--category");
            string? filter = argList.FirstOrDefault();
            if (sub == "list")
            {
                Print(await client.InvokeAsync("tests.list", new { filter, category }, ct: cts.Token));
                return 0;
            }
            string? junitArg = ToolVerbs.TakeOption(argList, "--junit"), trxArg = ToolVerbs.TakeOption(argList, "--trx");
            filter = argList.FirstOrDefault();
            var reportArgs = new List<string>();
            if (junitArg != null) reportArgs.AddRange(new[] { "--junit", junitArg });
            if (trxArg != null) reportArgs.AddRange(new[] { "--trx", trxArg });
            return await ToolVerbs.TestsRunAsync(client, filter, category, reportArgs, cts.Token);
        }
        case "launch":
        {
            var options = new HarnessOptions
            {
                Port = port,
                Token = token,
                QuickTest = argList.Remove("--quicktest"),
                IsolatedProfile = argList.Remove("--isolated"),
                AllowReflection = argList.Remove("--reflection"),
                HotReload = argList.Remove("--hotreload"),
                KeepOpen = true,
                ExecutablePath = TakeOption(argList, "--exe")
            };
            argList.Remove("--keep");
            await using var harness = await RimWorldProcessHarness.ConnectOrLaunchAsync(options, cts.Token);
            var h = await harness.Client.WaitUntilReadyAsync(TimeSpan.FromSeconds(120), cts.Token);
            Print(JsonSerializer.SerializeToElement(new { launched = harness.Process != null, pid = h.Pid, profile = harness.SaveDataFolder, h.ProgramState }));
            return 0;
        }
        case "check": return await ToolVerbs.CheckAsync(client, argList, token, cts.Token);
        case "saves": return await ToolVerbs.SavesAsync(client, argList, token, cts.Token);
        case "bisect": return await ToolVerbs.BisectAsync(argList, token, cts.Token);
        case "sample": return await ToolVerbs.SampleAsync(client, argList, cts.Token);
        case "baseline": return await ToolVerbs.BaselineAsync(client, argList, cts.Token);
        case "scenario": return await ToolVerbs.ScenarioAsync(client, argList, cts.Token);
        case "record": return await ToolVerbs.RecordAsync(client, argList, cts.Token);
        case "replay": return await ToolVerbs.ReplayAsync(client, argList, cts.Token);
        default:
            Console.Error.WriteLine($"Unknown command '{verb}'.\n");
            Console.Error.WriteLine(Usage);
            return 64;
    }
}
catch (RimBridgeException ex)
{
    Console.Error.WriteLine(ex.Message);
    if (ex.RemoteStackTrace != null) Console.Error.WriteLine(ex.RemoteStackTrace);
    return 1;
}
catch (Exception ex) when (ex is ArgumentException or TimeoutException or FileNotFoundException or JsonException or InvalidOperationException)
{
    Console.Error.WriteLine(ex.Message);
    return 1;
}

void Print(JsonElement el) => Console.WriteLine(JsonSerializer.Serialize(el, json));

static string? TakeOption(List<string> list, string name)
{
    int i = list.IndexOf(name);
    if (i < 0 || i + 1 >= list.Count) return null;
    string value = list[i + 1];
    list.RemoveRange(i, 2);
    return value;
}

static JsonElement ParseJsonArg(string arg)
{
    string text = arg.StartsWith('@') ? File.ReadAllText(arg[1..]) : arg;
    return JsonDocument.Parse(text).RootElement.Clone();
}
