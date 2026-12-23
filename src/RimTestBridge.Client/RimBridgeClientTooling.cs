using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using YamlDotNet.Serialization;

namespace SolarWeb.RimTestBridge.Client;

/// <summary>Typed helpers for the testing tools: scenarios, rect captures, recording, audits.</summary>
public static class RimBridgeClientTooling
{
    // ---- scenarios -------------------------------------------------------------------------------

    /// <summary>Applies a scenario spec (object, JsonElement or JSON text). Returns the result with ids by name.</summary>
    public static Task<JsonElement> ApplyScenarioAsync(this RimBridgeClient client, object spec, int? mapIndex = null, CancellationToken ct = default)
    {
        object payload = spec is string text ? JsonDocument.Parse(text).RootElement.Clone() : spec;
        return client.InvokeAsync("scenario.apply", new { spec = payload, mapIndex }, 120_000, ct);
    }

    /// <summary>Applies a scenario from a .json, .yaml or .yml file.</summary>
    public static Task<JsonElement> ApplyScenarioFileAsync(this RimBridgeClient client, string path, int? mapIndex = null, CancellationToken ct = default) =>
        client.ApplyScenarioAsync(LoadSpecFile(path), mapIndex, ct);

    /// <summary>Reads a JSON or YAML spec file into JSON.</summary>
    public static JsonElement LoadSpecFile(string path)
    {
        string text = File.ReadAllText(path);
        bool yaml = path.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".yml", StringComparison.OrdinalIgnoreCase);
        return yaml ? YamlToJson(text) : JsonDocument.Parse(text).RootElement.Clone();
    }

    /// <summary>Converts YAML to JSON: unquoted numbers and booleans become JSON numbers and booleans.</summary>
    public static JsonElement YamlToJson(string yaml)
    {
        var deserializer = new DeserializerBuilder().WithAttemptingUnquotedStringTypeDeserialization().Build();
        object? graph = deserializer.Deserialize<object?>(yaml);
        return JsonSerializer.SerializeToElement(Normalize(graph));
    }

    private static object? Normalize(object? node) => node switch
    {
        IDictionary<object, object?> map => map.ToDictionary(kv => Convert.ToString(kv.Key, System.Globalization.CultureInfo.InvariantCulture)!, kv => Normalize(kv.Value)),
        IList<object?> list => list.Select(Normalize).ToList(),
        _ => node
    };

    // ---- screenshots -----------------------------------------------------------------------

    /// <summary>Captures a cell rect as PNG bytes (UI hidden, camera restored afterwards).</summary>
    public static async Task<byte[]> CaptureRectAsync(this RimBridgeClient client, int x1, int z1, int x2, int z2, bool hideUi = true, CancellationToken ct = default)
    {
        var r = await client.InvokeAsync("ui.captureRect", new { x1, z1, x2, z2, hideUi }, 60_000, ct).ConfigureAwait(false);
        return Convert.FromBase64String(r.GetProperty("base64").GetString()!);
    }

    // ---- recording, audits, sampling -------------------------------------------------------------

    public static Task<JsonElement> StartRecordingAsync(this RimBridgeClient client, string? path = null, bool includeReads = true, CancellationToken ct = default) =>
        client.InvokeAsync("record.start", new { path, includeReads }, ct: ct);

    public static Task<JsonElement> StopRecordingAsync(this RimBridgeClient client, CancellationToken ct = default) =>
        client.InvokeAsync("record.stop", ct: ct);

    public static Task<JsonElement> AuditLoadAsync(this RimBridgeClient client, IEnumerable<string>? mods = null, bool includeOfficial = false, bool includeWarnings = true, CancellationToken ct = default) =>
        client.InvokeAsync("audit.load", new { mods = mods?.ToList(), includeOfficial, includeWarnings }, 120_000, ct);

    public static Task<JsonElement> StartSamplingAsync(this RimBridgeClient client, string id, string command, object? parameters = null, string? path = null, int every = 60, int? count = null, CancellationToken ct = default) =>
        client.InvokeAsync("sample.start", new { id, command, @params = parameters, path, every, count }, ct: ct);

    public static Task<JsonElement> StopSamplingAsync(this RimBridgeClient client, string? id = null, CancellationToken ct = default) =>
        client.InvokeAsync("sample.stop", new { id }, ct: ct);

    // ---- failure artifacts -----------------------------------------------------------------------

    /// <summary>
    /// Saves a screenshot and the game's log lines since <paramref name="sinceLogSeq"/> into
    /// <paramref name="directory"/>, and passes each file to <paramref name="attach"/> (for NUnit:
    /// <c>(path, desc) =&gt; TestContext.AddTestAttachment(path, desc)</c>). Call from a TearDown when the
    /// test failed. Never throws: a dead game must not hide the test's own failure.
    /// </summary>
    public static async Task<IReadOnlyList<string>> CaptureFailureArtifactsAsync(this RimBridgeClient client, string testName, string directory,
        long sinceLogSeq = 0, Action<string, string?>? attach = null, CancellationToken ct = default)
    {
        var files = new List<string>();
        string safe = string.Concat(testName.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
        try
        {
            Directory.CreateDirectory(directory);
            string png = Path.Combine(directory, safe + ".png");
            await File.WriteAllBytesAsync(png, await client.ScreenshotAsync(ct).ConfigureAwait(false), ct).ConfigureAwait(false);
            files.Add(png);
            attach?.Invoke(png, "Game screenshot at failure");
        }
        catch { }
        try
        {
            var logs = await client.InvokeAsync("logs.get", new { afterSeq = sinceLogSeq, limit = 500 }, ct: ct).ConfigureAwait(false);
            string txt = Path.Combine(directory, safe + ".log.txt");
            var lines = logs.GetProperty("entries").EnumerateArray().Select(e =>
                $"[{e.GetProperty("level").GetString()}] {e.GetProperty("message").GetString()}" +
                (e.TryGetProperty("stackTrace", out var st) && st.ValueKind == JsonValueKind.String ? "\n" + st.GetString() : ""));
            await File.WriteAllLinesAsync(txt, lines, ct).ConfigureAwait(false);
            files.Add(txt);
            attach?.Invoke(txt, "Game log during the test");
        }
        catch { }
        return files;
    }
}
