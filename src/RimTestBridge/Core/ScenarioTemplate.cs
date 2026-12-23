using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace SolarWeb.RimTestBridge.Core;

/// <summary>
/// Placeholder substitution for scenario specs. <c>"${heater}"</c> becomes the thingId recorded under
/// <c>heater</c>; <c>"${room.center.x}"</c> reads a path in the result recorded under <c>room</c>.
/// A string that is exactly one placeholder takes the value's JSON type (a number stays a number);
/// placeholders inside longer strings are interpolated as text.
/// </summary>
public sealed class ScenarioTemplate
{
    private static readonly Regex Placeholder = new(@"\$\{([A-Za-z0-9_\-]+)((?:\.[A-Za-z0-9_]+|\[\d+\])*)\}", RegexOptions.CultureInvariant);
    private readonly Dictionary<string, JsonElement> results = new(StringComparer.Ordinal);

    public IReadOnlyDictionary<string, JsonElement> Results => results;

    /// <summary>Records a command result under a name, for later <c>${name...}</c> references.</summary>
    public void Record(string name, JsonElement result) => results[name] = result.Clone();

    /// <summary>The id recorded for a name: the result's <c>thingId</c>, or the value itself if it is a number.</summary>
    public int? IdOf(string name)
    {
        if (!results.TryGetValue(name, out var r)) return null;
        if (r.ValueKind == JsonValueKind.Number && r.TryGetInt32(out int n)) return n;
        if (r.ValueKind == JsonValueKind.Object)
        {
            if (r.TryGetProperty("thingId", out var id) && id.TryGetInt32(out int t)) return t;
            if (r.TryGetProperty("pawnId", out var pid) && pid.TryGetInt32(out int p)) return p;
        }
        return null;
    }

    public JsonElement Substitute(JsonElement value)
    {
        JsonNode? node = JsonNode.Parse(value.GetRawText());
        node = Walk(node);
        return node == null ? JsonDocument.Parse("null").RootElement.Clone() : JsonSerializer.SerializeToElement(node);
    }

    private JsonNode? Walk(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var key in new List<string>(GetKeys(obj)))
                    obj[key] = Walk(obj[key]?.DeepClone());
                return obj;
            case JsonArray arr:
                for (int i = 0; i < arr.Count; i++)
                    arr[i] = Walk(arr[i]?.DeepClone());
                return arr;
            case JsonValue v when v.TryGetValue(out string? s) && s != null && s.Contains("${", StringComparison.Ordinal):
                return Expand(s);
            default:
                return node;
        }
    }

    private static IEnumerable<string> GetKeys(JsonObject obj)
    {
        foreach (var kv in obj) yield return kv.Key;
    }

    private JsonNode? Expand(string s)
    {
        var whole = Placeholder.Match(s);
        if (whole.Success && whole.Index == 0 && whole.Length == s.Length)
            return JsonNode.Parse(Resolve(whole).GetRawText());
        return JsonValue.Create(Placeholder.Replace(s, m =>
        {
            var v = Resolve(m);
            return v.ValueKind == JsonValueKind.String ? v.GetString()! : v.GetRawText();
        }));
    }

    private JsonElement Resolve(Match m)
    {
        string name = m.Groups[1].Value;
        string path = m.Groups[2].Value;
        if (!results.TryGetValue(name, out var root))
            throw new BridgeCommandException("UNKNOWN_REFERENCE", $"'${{{name}{path}}}' refers to '{name}', which no earlier entry defined (give it an \"id\").");
        if (path.Length == 0)
        {
            int? id = IdOf(name);
            return id.HasValue ? JsonSerializer.SerializeToElement(id.Value) : root;
        }
        var selected = JsonPathPredicate.Select(root, "$" + path)
            ?? throw new BridgeCommandException("UNKNOWN_REFERENCE", $"'${{{name}{path}}}': the result of '{name}' has no '{path.TrimStart('.')}'.");
        return selected;
    }
}
