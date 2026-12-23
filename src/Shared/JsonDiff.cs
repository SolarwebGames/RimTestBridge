// Compiled into both the in-game bridge (SolarWeb.RimTestBridge.Core) and the client
// (SolarWeb.RimTestBridge.Client): baselines, replays and game.roundTrip share one diff.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

#if RIMBRIDGE_CLIENT
namespace SolarWeb.RimTestBridge.Client;
#else
namespace SolarWeb.RimTestBridge.Core;
#endif

/// <summary>
/// Structural diff of two JSON values. Numbers compare with a relative tolerance. Ignore entries are
/// either a property name (ignored at any depth, e.g. <c>thingId</c>) or a path starting with <c>$</c>,
/// where <c>*</c> matches one property name and <c>[*]</c> any array index
/// (e.g. <c>$.pawns[*].pos</c>).
/// </summary>
public static class JsonDiff
{
    public sealed record Difference(string Path, string? Before, string? After)
    {
        public override string ToString() => $"{Path}: {Before ?? "(missing)"} -> {After ?? "(missing)"}";
    }

    public static List<Difference> Diff(JsonElement before, JsonElement after, double tolerance = 0, IEnumerable<string>? ignore = null, int maxDifferences = 1000)
    {
        var diffs = new List<Difference>();
        var matcher = new IgnoreMatcher(ignore);
        Walk(before, after, "$", tolerance, matcher, diffs, maxDifferences);
        return diffs;
    }

    /// <summary>Back-compat form used by game.roundTrip: <paramref name="ignore"/> holds property names.</summary>
    public static void Compare(JsonElement a, JsonElement b, string path, double tolerance, ISet<string> ignore, List<Difference> diffs) =>
        Walk(a, b, path, tolerance, new IgnoreMatcher(ignore), diffs, int.MaxValue);

    private static void Walk(JsonElement a, JsonElement b, string path, double tolerance, IgnoreMatcher ignore, List<Difference> diffs, int max)
    {
        if (diffs.Count >= max) return;
        if (a.ValueKind == JsonValueKind.Number && b.ValueKind == JsonValueKind.Number)
        {
            double x = a.GetDouble(), y = b.GetDouble();
            double scale = Math.Max(1.0, Math.Max(Math.Abs(x), Math.Abs(y)));
            if (Math.Abs(x - y) > tolerance * scale) diffs.Add(new Difference(path, a.GetRawText(), b.GetRawText()));
            return;
        }
        if (a.ValueKind != b.ValueKind)
        {
            diffs.Add(new Difference(path, a.GetRawText(), b.GetRawText()));
            return;
        }
        switch (a.ValueKind)
        {
            case JsonValueKind.Object:
                var bProps = new Dictionary<string, JsonElement>();
                foreach (var p in b.EnumerateObject()) bProps[p.Name] = p.Value;
                foreach (var p in a.EnumerateObject())
                {
                    string child = path + "." + p.Name;
                    bool hasB = bProps.Remove(p.Name, out var bv);
                    if (ignore.Ignores(p.Name, child)) continue;
                    if (hasB) Walk(p.Value, bv, child, tolerance, ignore, diffs, max);
                    else diffs.Add(new Difference(child, p.Value.GetRawText(), null));
                    if (diffs.Count >= max) return;
                }
                foreach (var extra in bProps)
                {
                    string child = path + "." + extra.Key;
                    if (!ignore.Ignores(extra.Key, child)) diffs.Add(new Difference(child, null, extra.Value.GetRawText()));
                }
                break;
            case JsonValueKind.Array:
                int la = a.GetArrayLength(), lb = b.GetArrayLength();
                if (la != lb) diffs.Add(new Difference(path + ".length", la.ToString(), lb.ToString()));
                for (int i = 0; i < Math.Min(la, lb); i++)
                {
                    string child = $"{path}[{i}]";
                    if (ignore.Ignores(null, child)) continue;
                    Walk(a[i], b[i], child, tolerance, ignore, diffs, max);
                }
                break;
            default:
                if (a.GetRawText() != b.GetRawText()) diffs.Add(new Difference(path, a.GetRawText(), b.GetRawText()));
                break;
        }
    }

    private sealed class IgnoreMatcher
    {
        private readonly HashSet<string> names = new(StringComparer.Ordinal);
        private readonly List<Regex> paths = new();

        public IgnoreMatcher(IEnumerable<string>? ignore)
        {
            if (ignore == null) return;
            foreach (string raw in ignore)
            {
                string entry = raw.Trim();
                if (entry.Length == 0) continue;
                if (!entry.StartsWith("$", StringComparison.Ordinal)) { names.Add(entry); continue; }
                string pattern = "^" + Regex.Escape(entry).Replace(@"\[\*]", @"\[\d+]").Replace(@"\*", @"[^.\[]+") + "$";
                paths.Add(new Regex(pattern, RegexOptions.CultureInvariant));
            }
        }

        public bool Ignores(string? name, string path) =>
            (name != null && names.Contains(name)) || paths.Any(r => r.IsMatch(path));
    }
}
