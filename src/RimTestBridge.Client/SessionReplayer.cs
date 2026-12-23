using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace SolarWeb.RimTestBridge.Client;

/// <summary>
/// Maps ids from a recorded session to the ids the same objects get on replay. Thing ids differ
/// between runs, so when a recorded result said <c>thingId: 512</c> and the replayed one says 731,
/// later params with id-named fields (<c>thingId</c>, <c>pawnId</c>, <c>*Id</c>, <c>*Ids</c>) holding
/// 512 are rewritten to 731.
/// </summary>
public sealed class ReplayIdMap
{
    private readonly Dictionary<long, long> map = new();

    public IReadOnlyDictionary<long, long> Map => map;

    public static bool IsIdName(string name) =>
        name == "id" || name.EndsWith("Id", StringComparison.Ordinal) || name.EndsWith("Ids", StringComparison.Ordinal) || name == "ids";

    /// <summary>Walks a recorded and a replayed result side by side and remembers differing ids.</summary>
    public void Learn(JsonElement recorded, JsonElement replayed) => Walk(recorded, replayed, null);

    private void Walk(JsonElement a, JsonElement b, string? name)
    {
        if (a.ValueKind == JsonValueKind.Object && b.ValueKind == JsonValueKind.Object)
        {
            foreach (var p in a.EnumerateObject())
                if (b.TryGetProperty(p.Name, out var bv)) Walk(p.Value, bv, p.Name);
        }
        else if (a.ValueKind == JsonValueKind.Array && b.ValueKind == JsonValueKind.Array)
        {
            int n = Math.Min(a.GetArrayLength(), b.GetArrayLength());
            for (int i = 0; i < n; i++) Walk(a[i], b[i], name);
        }
        else if (name != null && IsIdName(name) && a.ValueKind == JsonValueKind.Number && b.ValueKind == JsonValueKind.Number
                 && a.TryGetInt64(out long x) && b.TryGetInt64(out long y) && x != y)
        {
            map[x] = y;
        }
    }

    /// <summary>Returns <paramref name="parameters"/> with known ids replaced in id-named fields.</summary>
    public JsonElement Rewrite(JsonElement parameters)
    {
        if (map.Count == 0 || parameters.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) return parameters;
        var node = JsonNode.Parse(parameters.GetRawText());
        node = RewriteNode(node, null);
        return JsonSerializer.SerializeToElement(node);
    }

    private JsonNode? RewriteNode(JsonNode? node, string? name)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var key in obj.Select(kv => kv.Key).ToList())
                    obj[key] = RewriteNode(obj[key]?.DeepClone(), key);
                return obj;
            case JsonArray arr:
                for (int i = 0; i < arr.Count; i++) arr[i] = RewriteNode(arr[i]?.DeepClone(), name);
                return arr;
            case JsonValue v when name != null && IsIdName(name) && v.TryGetValue(out long id) && map.TryGetValue(id, out long mapped):
                return JsonValue.Create(mapped);
            case JsonValue v when name != null && IsIdName(name) && v.TryGetValue(out string? s) && long.TryParse(s, out long sid) && map.TryGetValue(sid, out long smapped):
                return JsonValue.Create(smapped.ToString(CultureInfo.InvariantCulture));
            default:
                return node;
        }
    }
}

/// <summary>One recorded command, as written by the bridge's <c>record.*</c> commands.</summary>
public sealed record RecordedCall(long Seq, string Type, string? Command, JsonElement? Params, IReadOnlyList<(string command, JsonElement? @params)>? Items, bool Ok, JsonElement? Result, string? ErrorCode);

/// <summary>A replayed call's outcome.</summary>
public sealed record ReplayStep(long Seq, string Command, bool RecordedOk, bool Ok, string? Error, IReadOnlyList<JsonDiff.Difference> Differences);

/// <summary>Replays a recorded session against a running game; see <c>rimbridge replay</c>.</summary>
public sealed class SessionReplayer
{
    /// <summary>Result fields that legitimately change between runs and are never compared.</summary>
    public static readonly string[] DefaultIgnore = { "durationMs", "timestamp", "ticksGame", "startTick", "endTick", "base64", "bytes", "path", "meanMs", "p50Ms", "p95Ms", "p99Ms", "maxMs", "totalMs", "tickManagerMeanTickTimeMs", "seq", "latestSeq", "pid", "loadId", "warningCount" };

    /// <summary>The snapshot named in a recording's header (saved by record.start), or null.</summary>
    public static string? ReadSnapshot(string path)
    {
        foreach (string line in File.ReadLines(path))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            using var doc = JsonDocument.Parse(line);
            var e = doc.RootElement;
            return e.TryGetProperty("type", out var t) && t.GetString() == "header" && e.TryGetProperty("snapshot", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : null;
        }
        return null;
    }

    public static List<RecordedCall> Read(string path)
    {
        var calls = new List<RecordedCall>();
        foreach (string line in File.ReadLines(path))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            using var doc = JsonDocument.Parse(line);
            var e = doc.RootElement;
            string type = e.TryGetProperty("type", out var t) ? t.GetString() ?? "" : "";
            if (type is not ("rpc" or "batch")) continue;
            JsonElement? Opt(string name) => e.TryGetProperty(name, out var v) && v.ValueKind != JsonValueKind.Null ? v.Clone() : null;
            List<(string, JsonElement?)>? items = null;
            if (type == "batch" && e.TryGetProperty("items", out var its) && its.ValueKind == JsonValueKind.Array)
                items = its.EnumerateArray().Select(i => (i.GetProperty("command").GetString()!, i.TryGetProperty("params", out var p) && p.ValueKind != JsonValueKind.Null ? p.Clone() : (JsonElement?)null)).ToList();
            calls.Add(new RecordedCall(
                e.TryGetProperty("seq", out var s) ? s.GetInt64() : calls.Count + 1,
                type,
                e.TryGetProperty("command", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null,
                Opt("params"), items,
                e.TryGetProperty("ok", out var ok) && ok.GetBoolean(),
                Opt("result"),
                e.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.Object && err.TryGetProperty("code", out var code) ? code.GetString() : null));
        }
        return calls;
    }

    public static async Task<List<ReplayStep>> ReplayAsync(RimBridgeClient client, IReadOnlyList<RecordedCall> calls, bool verify, IEnumerable<string>? ignore = null,
        double tolerance = 1e-4, Action<ReplayStep>? onStep = null, CancellationToken ct = default)
    {
        var ids = new ReplayIdMap();
        var ignoreList = DefaultIgnore.Concat(ignore ?? Array.Empty<string>()).ToList();
        var steps = new List<ReplayStep>();
        foreach (var call in calls)
        {
            ReplayStep step;
            if (call.Type == "batch" && call.Items != null)
            {
                var items = call.Items.Select(i => new BridgeBatchItem(i.command, i.@params.HasValue ? ids.Rewrite(i.@params.Value) : null)).ToList();
                var r = await client.BatchAsync(items, throwOnFailure: false, ct: ct).ConfigureAwait(false);
                var diffs = new List<JsonDiff.Difference>();
                if (call.Result is { } rec && rec.TryGetProperty("results", out var recItems))
                {
                    for (int i = 0; i < Math.Min(recItems.GetArrayLength(), r.Results.Count); i++)
                    {
                        if (recItems[i].TryGetProperty("result", out var rr) && r.Results[i].Result is { } ar)
                        {
                            ids.Learn(rr, ar);
                            if (verify) diffs.AddRange(JsonDiff.Diff(rr, ar, tolerance, ignoreList, 20).Select(d => d with { Path = $"[{i}]{d.Path[1..]}" }));
                        }
                    }
                }
                step = new ReplayStep(call.Seq, $"batch[{items.Count}]", call.Ok, !r.Failed, r.Failed ? "a batch item failed" : null, diffs);
            }
            else
            {
                string command = call.Command!;
                object? p = call.Params.HasValue ? ids.Rewrite(call.Params.Value) : null;
                bool ok;
                string? error = null;
                JsonElement? result = null;
                try
                {
                    var env = await client.InvokeRawAsync(command, p, 300_000, includeLogs: false, ct).ConfigureAwait(false);
                    ok = env.Ok;
                    result = env.Result;
                }
                catch (RimBridgeException ex) when (ex.Code is not ("CONNECT_FAILED" or "DISCONNECTED"))
                {
                    ok = false;
                    error = ex.Message;
                }
                var diffs = new List<JsonDiff.Difference>();
                if (result is { } actual && call.Result is { } recorded)
                {
                    ids.Learn(recorded, actual);
                    if (verify) diffs = JsonDiff.Diff(recorded, actual, tolerance, ignoreList, 50);
                }
                step = new ReplayStep(call.Seq, command, call.Ok, ok, error, diffs);
            }
            steps.Add(step);
            onStep?.Invoke(step);
        }
        return steps;
    }

    /// <summary>Writes an NUnit test that replays the session through <see cref="RimBridgeClient"/>.</summary>
    public static string EmitNUnit(IReadOnlyList<RecordedCall> calls, string className, string ns = "RecordedSessions", bool includeReads = false, string? snapshot = null)
    {
        static string Lit(JsonElement? e) => e is { } v ? "\"\"\"" + "\n" + v.GetRawText() + "\n" + "\"\"\"" : "null";
        var sb = new StringBuilder();
        sb.AppendLine("// Generated by `rimbridge replay --emit-cs` from a recorded session. Ids are remapped at run time.");
        sb.AppendLine("using System.Text.Json;");
        sb.AppendLine("using System.Threading.Tasks;");
        sb.AppendLine("using NUnit.Framework;");
        sb.AppendLine("using SolarWeb.RimTestBridge.Client;");
        sb.AppendLine();
        sb.AppendLine($"namespace {ns};");
        sb.AppendLine();
        sb.AppendLine("[TestFixture, Category(\"LiveRimWorld\")]");
        sb.AppendLine($"public sealed class {className}");
        sb.AppendLine("{");
        sb.AppendLine("    private static JsonElement J(string json) => JsonDocument.Parse(json).RootElement.Clone();");
        sb.AppendLine();
        sb.AppendLine("    [Test]");
        sb.AppendLine("    public async Task Replay()");
        sb.AppendLine("    {");
        sb.AppendLine("        using var client = new RimBridgeClient();");
        sb.AppendLine("        await client.WaitUntilReadyAsync();");
        if (snapshot != null)
        {
            sb.AppendLine($"        // Starting state saved by record.start (in the game's SaveData/RimTestBridge/Snapshots).");
            sb.AppendLine($"        await client.InvokeAsync(\"game.restore\", new {{ name = \"{snapshot}\" }}, 300_000);");
        }
        sb.AppendLine("        long logSeq = await client.GetLatestLogSeqAsync();");
        sb.AppendLine("        var ids = new ReplayIdMap();");
        sb.AppendLine("        JsonElement r;");
        foreach (var call in calls.Where(c => c.Type == "rpc" && c.Command != null && c.Ok))
        {
            bool read = call.Command!.StartsWith("query.", StringComparison.Ordinal) || call.Command.EndsWith(".inspect", StringComparison.Ordinal) || call.Command.EndsWith(".status", StringComparison.Ordinal);
            if (read && !includeReads) continue;
            sb.AppendLine();
            sb.AppendLine($"        // #{call.Seq} {call.Command}");
            string p = call.Params.HasValue ? $"ids.Rewrite(J({Lit(call.Params)}))" : "null";
            sb.AppendLine($"        r = await client.InvokeAsync(\"{call.Command}\", {p}, 300_000);");
            if (call.Result is { } res && res.ValueKind == JsonValueKind.Object && res.GetRawText().Contains("Id\"", StringComparison.Ordinal))
                sb.AppendLine($"        ids.Learn(J({Lit(call.Result)}), r);");
        }
        sb.AppendLine();
        sb.AppendLine("        await client.AssertNoNewErrorsAsync(logSeq);");
        sb.AppendLine("    }");
        sb.AppendLine("}");
        return sb.ToString();
    }
}
