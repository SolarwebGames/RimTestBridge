using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SolarWeb.RimTestBridge.Client;

/// <summary>Thrown when a result no longer matches its approved baseline.</summary>
public sealed class BaselineMismatchException : Exception
{
    public string BaselinePath { get; }
    public string ReceivedPath { get; }
    public IReadOnlyList<JsonDiff.Difference> Differences { get; }

    public BaselineMismatchException(string message, string baselinePath, string receivedPath, IReadOnlyList<JsonDiff.Difference> differences)
        : base(message)
    {
        BaselinePath = baselinePath;
        ReceivedPath = receivedPath;
        Differences = differences;
    }
}

/// <summary>
/// Approval testing for command results. The first run stores the JSON as
/// <c>&lt;dir&gt;/&lt;name&gt;.approved.json</c> (commit it); later runs diff against it and throw
/// <see cref="BaselineMismatchException"/> with a readable diff, writing <c>&lt;name&gt;.received.json</c>.
/// Set <c>RIMBRIDGE_UPDATE_BASELINES=1</c> (or pass update) to accept the current results.
/// </summary>
public static class BaselineAssert
{
    private static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static bool UpdateRequested => Environment.GetEnvironmentVariable("RIMBRIDGE_UPDATE_BASELINES") == "1";

    /// <summary>Default folder: "Baselines" next to the calling source file, so baselines live with the tests.</summary>
    public static string DefaultDirectory([CallerFilePath] string callerFile = "") =>
        string.IsNullOrEmpty(callerFile) ? Path.Combine(AppContext.BaseDirectory, "Baselines") : Path.Combine(Path.GetDirectoryName(callerFile)!, "Baselines");

    /// <summary>Runs <paramref name="command"/> and matches its result against the baseline <paramref name="name"/>.</summary>
    public static async Task<JsonElement> MatchAsync(RimBridgeClient client, string name, string command, object? parameters = null,
        IEnumerable<string>? ignore = null, double tolerance = 0, string? directory = null, bool? update = null,
        CancellationToken ct = default, [CallerFilePath] string callerFile = "")
    {
        JsonElement result = await client.InvokeAsync(command, parameters, ct: ct).ConfigureAwait(false);
        Match(name, result, ignore, tolerance, directory ?? DefaultDirectory(callerFile), update);
        return result;
    }

    /// <summary>Matches any JSON value against the baseline <paramref name="name"/>.</summary>
    public static void Match(string name, JsonElement actual, IEnumerable<string>? ignore = null, double tolerance = 0, string? directory = null, bool? update = null,
        [CallerFilePath] string callerFile = "")
    {
        string dir = directory ?? DefaultDirectory(callerFile);
        Directory.CreateDirectory(dir);
        string safe = string.Concat(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
        string approved = Path.Combine(dir, safe + ".approved.json");
        string received = Path.Combine(dir, safe + ".received.json");
        string text = JsonSerializer.Serialize(actual, Pretty);

        if ((update ?? UpdateRequested) || !File.Exists(approved))
        {
            File.WriteAllText(approved, text + "\n");
            if (File.Exists(received)) File.Delete(received);
            return;
        }

        using var baselineDoc = JsonDocument.Parse(File.ReadAllText(approved));
        var diffs = JsonDiff.Diff(baselineDoc.RootElement, actual, tolerance, ignore, maxDifferences: 200);
        if (diffs.Count == 0)
        {
            if (File.Exists(received)) File.Delete(received);
            return;
        }
        File.WriteAllText(received, text + "\n");
        var sb = new StringBuilder();
        sb.AppendLine($"Result '{name}' differs from its baseline ({diffs.Count}{(diffs.Count >= 200 ? "+" : "")} difference(s)):");
        foreach (var d in diffs.Take(25)) sb.AppendLine("  " + d);
        if (diffs.Count > 25) sb.AppendLine($"  … {diffs.Count - 25} more");
        sb.AppendLine($"Approved: {approved}");
        sb.AppendLine($"Received: {received}");
        sb.Append("If the change is intended, rerun with RIMBRIDGE_UPDATE_BASELINES=1 or copy the received file over the approved one.");
        throw new BaselineMismatchException(sb.ToString(), approved, received, diffs);
    }
}
