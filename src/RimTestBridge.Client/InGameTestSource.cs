using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace SolarWeb.RimTestBridge.Client;

/// <summary>Thrown when an in-game test fails; the message carries the test's own message and log.</summary>
public sealed class InGameTestFailedException : Exception
{
    public InGameTestResult Result { get; }

    public InGameTestFailedException(InGameTestResult result)
        : base(Describe(result))
    {
        Result = result;
    }

    private static string Describe(InGameTestResult r)
    {
        var sb = new StringBuilder($"In-game test {r.Name} {r.Outcome}: {r.Message}");
        if (r.Errors is { Count: > 0 }) sb.Append("\nErrors logged:\n  ").Append(string.Join("\n  ", r.Errors));
        if (r.Log is { Count: > 0 }) sb.Append("\nTest log:\n  ").Append(string.Join("\n  ", r.Log));
        if (r.StackTrace != null) sb.Append('\n').Append(r.StackTrace);
        return sb.ToString();
    }
}

/// <summary>
/// Surfaces in-game tests as individual cases in any .NET test framework without depending on one.
/// NUnit example:
/// <code>
/// static IEnumerable&lt;string&gt; InGame() =&gt; InGameTestSource.Names(category: "MyMod");
/// [TestCaseSource(nameof(InGame))]
/// public Task Run(string name) =&gt; InGameTestSource.RunAsync(name);
/// </code>
/// Uses a running game on <see cref="Port"/> (start it with the harness in a OneTimeSetUp).
/// </summary>
public static class InGameTestSource
{
    public static int Port { get; set; } = int.TryParse(Environment.GetEnvironmentVariable("RIMBRIDGE_PORT"), out int p) ? p : 8765;

    /// <summary>Names of the in-game tests matching the filter. Empty (not an error) when no game is reachable.</summary>
    public static IEnumerable<string> Names(string? filter = null, string? category = null)
    {
        try
        {
            using var client = new RimBridgeClient(Port);
            var r = client.InvokeAsync("tests.list", new { filter, category }).GetAwaiter().GetResult();
            return r.GetProperty("tests").EnumerateArray().Select(t => t.GetProperty("name").GetString()!).ToList();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[RimTestBridge] Could not list in-game tests on port {Port}: {ex.Message}");
            return Array.Empty<string>();
        }
    }

    /// <summary>Runs one test; throws <see cref="InGameTestFailedException"/> unless it passed. Skipped tests return normally.</summary>
    public static async Task<InGameTestResult> RunAsync(string name, int timeoutMs = 600_000)
    {
        await using var client = new RimBridgeClient(Port);
        var results = await client.RunInGameTestsAsync(name: name, timeoutMs: timeoutMs).ConfigureAwait(false);
        var r = results.Single();
        if (r.Outcome is "Failed" or "Error") throw new InGameTestFailedException(r);
        return r;
    }
}
