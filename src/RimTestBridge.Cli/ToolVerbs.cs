using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using SolarWeb.RimTestBridge.Client;

namespace SolarWeb.RimTestBridge.Cli;

/// <summary>The CI, debugging and authoring verbs of <c>rimbridge</c>.</summary>
internal static class ToolVerbs
{
    private static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true };

    internal static string? TakeOption(List<string> list, string name)
    {
        int i = list.IndexOf(name);
        if (i < 0 || i + 1 >= list.Count) return null;
        string value = list[i + 1];
        list.RemoveRange(i, 2);
        return value;
    }

    private static List<string> TakeList(List<string> args, string name) =>
        TakeOption(args, name)?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList() ?? new List<string>();

    private static JsonElement? ParseJson(string? arg) =>
        arg == null ? null : JsonDocument.Parse(arg.StartsWith('@') ? File.ReadAllText(arg[1..]) : arg).RootElement.Clone();

    private static HarnessOptions IsolatedOptions(List<string> args, string? token)
    {
        var o = new HarnessOptions
        {
            Port = int.TryParse(TakeOption(args, "--game-port"), out int gp) ? gp : 0,
            Token = token,
            ExecutablePath = TakeOption(args, "--exe"),
            QuickTest = args.Remove("--quicktest"),
            StartupTimeout = TimeSpan.FromMinutes(int.TryParse(TakeOption(args, "--startup-minutes"), out int m) ? m : 6)
        };
        foreach (string id in TakeList(args, "--modlist")) o.Mods.Add(id);
        string? config = TakeOption(args, "--modsconfig");
        if (config != null) foreach (string id in ModCatalog.ReadModsConfig(config)) o.Mods.Add(id);
        return o;
    }

    // ---- check ------------------------------------------------------------------------------------

    public static async Task<int> CheckAsync(RimBridgeClient current, List<string> args, string? token, CancellationToken ct)
    {
        bool useCurrent = args.Remove("--current");
        string failOn = TakeOption(args, "--fail-on") ?? "error";
        var auditMods = TakeList(args, "--mods");
        bool includeOfficial = args.Remove("--include-official");
        int ticks = int.TryParse(TakeOption(args, "--ticks"), out int t) ? t : 0;
        string? junit = TakeOption(args, "--junit"), trx = TakeOption(args, "--trx");
        var options = IsolatedOptions(args, token);
        if (ticks > 0) options.QuickTest = true;

        async Task<JsonElement> Audit(RimBridgeClient client)
        {
            if (ticks > 0)
            {
                Console.Error.WriteLine($"Stepping {ticks} ticks on a quick-test map...");
                await client.InvokeAsync("time.stepTicks", new { count = ticks, stopOnError = false }, Math.Max(120_000, ticks * 20), ct);
            }
            return await client.InvokeAsync("audit.load", new { mods = auditMods.Count > 0 ? auditMods : null, includeOfficial, includeWarnings = true, includePlayLog = ticks > 0 }, 300_000, ct);
        }

        JsonElement audit;
        if (useCurrent) audit = await Audit(current);
        else
        {
            Console.Error.WriteLine("Launching RimWorld in a temporary profile...");
            audit = await RimWorldProcessHarness.RunIsolatedAsync(options, h => Audit(h.Client), ct);
        }

        var cases = new List<ReportCase>();
        int failing = 0;
        Console.WriteLine($"{"Mod",-40} {"Errors",6} {"Warnings",8}");
        foreach (var mod in audit.GetProperty("mods").EnumerateArray())
        {
            string name = mod.GetProperty("name").GetString()!;
            int errors = mod.GetProperty("errors").GetInt32(), warnings = mod.GetProperty("warnings").GetInt32();
            Console.WriteLine($"{Shorten(name, 40),-40} {errors,6} {warnings,8}");
            var lines = new List<string>();
            foreach (var cat in mod.GetProperty("byCategory").EnumerateObject())
                foreach (var item in cat.Value.GetProperty("items").EnumerateArray())
                {
                    string sev = item.GetProperty("severity").GetString()!;
                    string msg = item.GetProperty("message").GetString()!;
                    string? detail = item.TryGetProperty("detail", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null;
                    lines.Add($"[{sev}] {cat.Name}: {msg}{(detail != null ? "\n      " + detail : "")}");
                    if (sev == "error" || failOn == "warning") Console.WriteLine($"    [{sev}] {cat.Name}: {Shorten(msg, 160)}");
                }
            bool fails = errors > 0 || (failOn == "warning" && warnings > 0);
            if (fails) failing++;
            cases.Add(new ReportCase("LoadCheck", name, fails ? "Failed" : "Passed", 0,
                fails ? $"{errors} error(s), {warnings} warning(s)" : null, lines.Count > 0 ? string.Join("\n", lines) : null));
        }
        foreach (var u in audit.GetProperty("unattributedErrors").EnumerateArray())
            Console.WriteLine($"    [unattributed] {Shorten(u.GetProperty("message").GetString()!, 160)}");
        if (junit != null) { TestReportWriter.WriteJUnit(junit, cases, "rimbridge check"); Console.Error.WriteLine($"JUnit report: {Path.GetFullPath(junit)}"); }
        if (trx != null) { TestReportWriter.WriteTrx(trx, cases, "rimbridge check"); Console.Error.WriteLine($"TRX report: {Path.GetFullPath(trx)}"); }
        Console.WriteLine(failing == 0 ? "Load check passed." : $"Load check failed: {failing} mod(s) with problems at or above '{failOn}'.");
        return failing == 0 ? 0 : 1;
    }

    // ---- saves check ------------------------------------------------------------------------------

    public static async Task<int> SavesAsync(RimBridgeClient current, List<string> args, string? token, CancellationToken ct)
    {
        if (args.Count > 0 && args[0] == "check") args.RemoveAt(0);
        bool useCurrent = args.Remove("--current");
        int ticks = int.TryParse(TakeOption(args, "--ticks"), out int t) ? t : 0;
        bool failOnWarnings = args.Remove("--fail-on-warnings");
        string? junit = TakeOption(args, "--junit"), trx = TakeOption(args, "--trx");
        var options = IsolatedOptions(args, token);
        var files = args.SelectMany(a => Directory.Exists(a) ? Directory.GetFiles(a, "*.rws") : new[] { a }).Select(Path.GetFullPath).ToList();
        if (files.Count == 0) throw new ArgumentException("saves check needs save files or folders.");

        async Task<List<ReportCase>> Run(RimBridgeClient client)
        {
            var cases = new List<ReportCase>();
            foreach (string file in files)
            {
                var sw = Stopwatch.StartNew();
                string name = Path.GetFileNameWithoutExtension(file);
                Console.Write($"{Shorten(name, 50),-50} ");
                try
                {
                    var r = await client.InvokeAsync("game.loadSaveFile", new { path = file }, 600_000, ct);
                    long seq = await client.GetLatestLogSeqAsync(ct);
                    var errors = r.GetProperty("errors").EnumerateArray().Select(e => e.GetString()!).ToList();
                    var warnings = r.GetProperty("warnings").EnumerateArray().Select(e => e.GetString()!).ToList();
                    if (ticks > 0)
                    {
                        await client.InvokeAsync("time.stepTicks", new { count = ticks, stopOnError = false }, Math.Max(120_000, ticks * 20), ct);
                        var logs = await client.InvokeAsync("logs.get", new { afterSeq = seq, limit = 200 }, ct: ct);
                        foreach (var e in logs.GetProperty("entries").EnumerateArray())
                        {
                            string lvl = e.GetProperty("level").GetString()!;
                            if (lvl == "Error") errors.Add("(after load) " + e.GetProperty("message").GetString());
                            else if (lvl == "Warning") warnings.Add("(after load) " + e.GetProperty("message").GetString());
                        }
                    }
                    bool fail = errors.Count > 0 || (failOnWarnings && warnings.Count > 0);
                    Console.WriteLine($"{(fail ? "FAIL" : "ok")}  {errors.Count} error(s), {warnings.Count} warning(s)");
                    foreach (string e in errors.Take(5)) Console.WriteLine($"    {Shorten(e, 160)}");
                    cases.Add(new ReportCase("SaveCheck", name, fail ? "Failed" : "Passed", sw.Elapsed.TotalMilliseconds,
                        fail ? $"{errors.Count} error(s), {warnings.Count} warning(s)" : null, string.Join("\n", errors.Concat(warnings.Select(w => "[warning] " + w)))));
                }
                catch (RimBridgeException ex)
                {
                    Console.WriteLine($"FAIL  {Shorten(ex.Message, 200)}");
                    cases.Add(new ReportCase("SaveCheck", name, "Error", sw.Elapsed.TotalMilliseconds, ex.Message));
                }
            }
            return cases;
        }

        var results = useCurrent ? await Run(current) : await RimWorldProcessHarness.RunIsolatedAsync(options, h => Run(h.Client), ct);
        if (junit != null) TestReportWriter.WriteJUnit(junit, results, "rimbridge saves");
        if (trx != null) TestReportWriter.WriteTrx(trx, results, "rimbridge saves");
        int failed = results.Count(c => c.Failed);
        Console.WriteLine($"{results.Count} save(s), {failed} failed.");
        return failed == 0 ? 0 : 1;
    }

    // ---- bisect -----------------------------------------------------------------------------------

    public static async Task<int> BisectAsync(List<string> args, string? token, CancellationToken ct)
    {
        string? pattern = TakeOption(args, "--error");
        bool anyError = args.Remove("--any-error");
        if (pattern == null && !anyError) throw new ArgumentException("bisect needs --error <regex> or --any-error.");
        var regex = pattern != null ? new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) : null;
        int ticks = int.TryParse(TakeOption(args, "--ticks"), out int t) ? t : 0;
        var keep = TakeList(args, "--keep").Select(ModCatalog.Normalize).ToHashSet();
        var template = IsolatedOptions(args, token);
        if (ticks > 0) template.QuickTest = true;

        var catalog = ModCatalog.Load(template.ExecutablePath);
        List<string> full = template.Mods.Count > 0
            ? template.Mods.Select(ModCatalog.Normalize).ToList()
            : ModCatalog.ReadModsConfig(Path.Combine(RimWorldProcessHarness.UserSaveDataFolder, "Config", "ModsConfig.xml"));
        var fixedSet = new HashSet<string>(new[] { "brrainz.harmony", RimWorldProcessHarness.BridgePackageId.ToLowerInvariant(), "ludeon.rimworld" }.Concat(keep));
        var candidates = full.Where(m => !fixedSet.Contains(m)).ToList();
        Console.WriteLine($"Bisecting {candidates.Count} mod(s) (always loaded: {string.Join(", ", fixedSet)}). Each probe launches the game.");

        async Task<bool> Probe(IReadOnlyList<string> subset, CancellationToken token2)
        {
            var missing = new List<string>();
            var mods = catalog.CloseOverDependencies(fixedSet.Concat(subset), full, missing);
            var o = new HarnessOptions { Port = 0, Token = template.Token, ExecutablePath = template.ExecutablePath, QuickTest = template.QuickTest, StartupTimeout = template.StartupTimeout, CopyUserModList = false };
            foreach (string m in mods) o.Mods.Add(m);
            return await RimWorldProcessHarness.RunIsolatedAsync(o, async h =>
            {
                if (ticks > 0) await h.Client.InvokeAsync("time.stepTicks", new { count = ticks, stopOnError = false }, Math.Max(120_000, ticks * 20), token2);
                var logs = await h.Client.InvokeAsync("logs.get", new { afterSeq = 0, level = "Error", limit = 2000 }, ct: token2);
                foreach (var e in logs.GetProperty("entries").EnumerateArray())
                {
                    string text = e.GetProperty("message").GetString() + "\n" + (e.TryGetProperty("stackTrace", out var st) ? st.GetString() : "");
                    if (text.Contains("[RimTestBridge]", StringComparison.Ordinal)) continue;
                    if (regex == null || regex.IsMatch(text)) return true;
                }
                return false;
            }, token2);
        }

        var bisector = new Bisector(Probe, line => Console.WriteLine(line));
        var result = await bisector.RunAsync(candidates, ct);
        Console.WriteLine();
        if (result.ReproducesWithBaseOnly)
            Console.WriteLine("The failure happens with only the always-loaded mods: it is in the base set, not a combination.");
        else
            Console.WriteLine($"Minimal set that reproduces it ({result.Culprits.Count} mod(s), {result.Probes} probe(s)):\n  " +
                              string.Join("\n  ", result.Culprits.Select(c => catalog.TryGet(c, out var e) ? $"{e.Name} ({c})" : c)));
        return 0;
    }

    // ---- sample -----------------------------------------------------------------------------------

    public static async Task<int> SampleAsync(RimBridgeClient client, List<string> args, CancellationToken ct)
    {
        string? path = TakeOption(args, "--path");
        int every = int.TryParse(TakeOption(args, "--every"), out int e) ? e : 60;
        int? count = int.TryParse(TakeOption(args, "--count"), out int c) ? c : null;
        string? outFile = TakeOption(args, "--out");
        if (args.Count == 0) throw new ArgumentException("sample needs a command, e.g. sample query.cell '{\"x\":10,\"z\":10}' --path temperature --every 60");
        string command = args[0];
        JsonElement? p = args.Count > 1 ? ParseJson(args[1]) : null;
        string id = "cli" + Environment.ProcessId;

        await client.SubscribeAsync(new[] { "sample" }, ct: ct);
        await client.StartSamplingAsync(id, command, p, path, every, count, ct);
        using var writer = outFile != null ? new StreamWriter(outFile) : null;
        writer?.WriteLine("tick,value");
        Console.Error.WriteLine($"Sampling {command}{(path != null ? " " + path : "")} every {every} ticks - Ctrl+C to stop. Time must be running (or stepped) for samples to come.");
        int n = 0;
        try
        {
            await foreach (var ev in client.ReadEventsAsync(ct))
            {
                if (ev.Topic != "sample" || ev.Data.GetProperty("id").GetString() != id) continue;
                int tick = ev.Data.GetProperty("tick").GetInt32();
                string value = ev.Data.TryGetProperty("value", out var v) ? v.GetRawText() : "null";
                if (writer != null) writer.WriteLine($"{tick},{(value.Contains(',') ? "\"" + value.Replace("\"", "\"\"") + "\"" : value)}");
                else Console.WriteLine($"{tick}\t{value}");
                if (count.HasValue && ++n >= count.Value) break;
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            try { await client.StopSamplingAsync(id); } catch { }
        }
        if (outFile != null) Console.Error.WriteLine($"Wrote {n} sample(s) to {Path.GetFullPath(outFile)}");
        return 0;
    }

    // ---- baseline, scenario, record, replay -------------------------------------------------------

    public static async Task<int> BaselineAsync(RimBridgeClient client, List<string> args, CancellationToken ct)
    {
        var ignore = TakeList(args, "--ignore");
        string dir = TakeOption(args, "--dir") ?? "Baselines";
        double tolerance = double.TryParse(TakeOption(args, "--tolerance"), NumberStyles.Float, CultureInfo.InvariantCulture, out double tol) ? tol : 0;
        bool update = args.Remove("--update");
        if (args.Count < 2) throw new ArgumentException("baseline needs <name> <command> [json].");
        try
        {
            await BaselineAssert.MatchAsync(client, args[0], args[1], args.Count > 2 ? ParseJson(args[2]) : null, ignore, tolerance, dir, update ? true : null, ct);
            Console.WriteLine($"Baseline '{args[0]}' matches ({Path.GetFullPath(dir)}).");
            return 0;
        }
        catch (BaselineMismatchException ex)
        {
            Console.WriteLine(ex.Message);
            return 1;
        }
    }

    public static async Task<int> ScenarioAsync(RimBridgeClient client, List<string> args, CancellationToken ct)
    {
        if (args.Count > 0 && args[0] == "apply") args.RemoveAt(0);
        if (args.Count == 0) throw new ArgumentException("scenario needs a .json or .yaml file.");
        var r = await client.ApplyScenarioFileAsync(args[0], ct: ct);
        Console.WriteLine(JsonSerializer.Serialize(new { steps = r.GetProperty("steps").GetInt32(), ids = r.GetProperty("ids") }, Pretty));
        return 0;
    }

    public static async Task<int> RecordAsync(RimBridgeClient client, List<string> args, CancellationToken ct)
    {
        string sub = args.FirstOrDefault() ?? "status";
        if (args.Count > 0) args.RemoveAt(0);
        JsonElement r = sub switch
        {
            "start" => await client.StartRecordingAsync(args.FirstOrDefault(a => !a.StartsWith("--")), !args.Contains("--no-reads"), ct),
            "stop" => await client.StopRecordingAsync(ct),
            _ => await client.InvokeAsync("record.status", ct: ct)
        };
        Console.WriteLine(JsonSerializer.Serialize(r, Pretty));
        return 0;
    }

    public static async Task<int> ReplayAsync(RimBridgeClient client, List<string> args, CancellationToken ct)
    {
        bool verify = args.Remove("--verify");
        var ignore = TakeList(args, "--ignore");
        string? emit = TakeOption(args, "--emit-cs");
        string className = TakeOption(args, "--class") ?? "RecordedSessionTests";
        bool includeReads = args.Remove("--include-reads");
        bool noRestore = args.Remove("--no-restore");
        if (args.Count == 0) throw new ArgumentException("replay needs a recording (.jsonl).");
        var calls = SessionReplayer.Read(args[0]);
        string? snapshot = SessionReplayer.ReadSnapshot(args[0]);
        if (emit != null)
        {
            File.WriteAllText(emit, SessionReplayer.EmitNUnit(calls, className, includeReads: includeReads, snapshot: snapshot));
            Console.WriteLine($"Wrote {Path.GetFullPath(emit)} ({calls.Count} recorded call(s)).");
            return 0;
        }
        if (snapshot != null && !noRestore)
        {
            Console.Error.WriteLine($"Restoring the recording's starting snapshot '{snapshot}'...");
            await client.InvokeAsync("game.restore", new { name = snapshot }, 300_000, ct);
        }
        else if (snapshot == null) Console.Error.WriteLine("The recording has no starting snapshot: replaying on the current game state.");
        int problems = 0;
        var steps = await SessionReplayer.ReplayAsync(client, calls, verify, ignore, onStep: s =>
        {
            bool bad = s.Ok != s.RecordedOk || s.Differences.Count > 0;
            if (bad) problems++;
            Console.WriteLine($"#{s.Seq,-5} {(s.Ok ? "ok  " : "FAIL")} {s.Command}{(s.Ok != s.RecordedOk ? $"  (recorded {(s.RecordedOk ? "ok" : "failed")})" : "")}{(s.Error != null ? "  " + s.Error : "")}");
            foreach (var d in s.Differences.Take(5)) Console.WriteLine($"        differs {d}");
        }, ct: ct);
        Console.WriteLine($"{steps.Count} call(s) replayed, {problems} with a different outcome{(verify ? " or result" : "")}.");
        return problems == 0 ? 0 : 1;
    }

    public static async Task<int> TestsRunAsync(RimBridgeClient client, string? filter, string? category, List<string> args, CancellationToken ct)
    {
        string? junit = TakeOption(args, "--junit"), trx = TakeOption(args, "--trx");
        var results = await client.RunInGameTestsAsync(filter, category, ct: ct);
        foreach (var r in results)
            Console.WriteLine($"{r.Outcome,-8} {r.Name} ({r.Ticks} ticks, {r.DurationMs:F0} ms){(r.Message != null ? " - " + r.Message : "")}{(r.Screenshot != null ? "  [screenshot: " + r.Screenshot + "]" : "")}");
        int bad = results.Count(r => r.Outcome is "Failed" or "Error");
        Console.WriteLine($"{results.Count} run, {results.Count(r => r.Passed)} passed, {bad} failed, {results.Count(r => r.Outcome == "Skipped")} skipped");
        var cases = results.Select(TestReportWriter.FromInGame).ToList();
        if (junit != null) { TestReportWriter.WriteJUnit(junit, cases, "rimbridge tests"); Console.Error.WriteLine($"JUnit report: {Path.GetFullPath(junit)}"); }
        if (trx != null) { TestReportWriter.WriteTrx(trx, cases, "rimbridge tests"); Console.Error.WriteLine($"TRX report: {Path.GetFullPath(trx)}"); }
        return bad > 0 ? 1 : 0;
    }

    private static string Shorten(string s, int max)
    {
        s = s.Replace('\n', ' ');
        return s.Length <= max ? s : s[..(max - 1)] + "…";
    }
}
