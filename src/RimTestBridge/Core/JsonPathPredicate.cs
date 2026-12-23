using System;
using System.Globalization;
using System.Text.Json;

namespace SolarWeb.RimTestBridge.Core;

/// <summary>
/// Minimal JSON path + comparison used by <c>time.stepUntil</c> and in-game tests.
/// Paths: <c>a.b[2].c</c> (a leading <c>$</c> or <c>$.</c> is optional; <c>length</c> on an array
/// gives its count). Ops: == != &lt; &lt;= &gt; &gt;= exists notExists contains truthy falsy.
/// </summary>
public static class JsonPathPredicate
{
    public static JsonElement? Select(JsonElement root, string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || path == "$") return root;
        string p = path.StartsWith("$.") ? path[2..] : path.StartsWith("$") ? path[1..] : path;
        JsonElement cur = root;
        int i = 0;
        while (i < p.Length)
        {
            if (p[i] == '.') { i++; continue; }
            if (p[i] == '[')
            {
                int close = p.IndexOf(']', i);
                if (close < 0) throw new BridgeCommandException("INVALID_PATH", $"Unclosed '[' in path '{path}'.");
                string idx = p[(i + 1)..close].Trim('\'', '"');
                i = close + 1;
                if (cur.ValueKind == JsonValueKind.Array && int.TryParse(idx, out int n))
                {
                    if (n < 0) n += cur.GetArrayLength();
                    if (n < 0 || n >= cur.GetArrayLength()) return null;
                    cur = cur[n];
                }
                else if (cur.ValueKind == JsonValueKind.Object && TryProp(cur, idx, out var v)) cur = v;
                else return null;
                continue;
            }

            int end = i;
            while (end < p.Length && p[end] != '.' && p[end] != '[') end++;
            string name = p[i..end];
            i = end;
            if (cur.ValueKind == JsonValueKind.Array && (name == "length" || name == "count"))
            {
                cur = JsonSerializer.SerializeToElement(cur.GetArrayLength());
                continue;
            }
            if (cur.ValueKind != JsonValueKind.Object || !TryProp(cur, name, out var next)) return null;
            cur = next;
        }
        return cur;
    }

    private static bool TryProp(JsonElement obj, string name, out JsonElement value)
    {
        if (obj.TryGetProperty(name, out value)) return true;
        foreach (var prop in obj.EnumerateObject())
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase)) { value = prop.Value; return true; }
        return false;
    }

    public static bool Evaluate(JsonElement? actual, string op, JsonElement? expected)
    {
        switch (op.Trim().ToLowerInvariant())
        {
            case "exists": return actual.HasValue && actual.Value.ValueKind != JsonValueKind.Null;
            case "notexists": return !actual.HasValue || actual.Value.ValueKind == JsonValueKind.Null;
            case "truthy": return actual.HasValue && Truthy(actual.Value);
            case "falsy": return !actual.HasValue || !Truthy(actual.Value);
        }

        if (!actual.HasValue) return false;
        var a = actual.Value;
        if (expected == null) throw new BridgeCommandException("MISSING_PARAM", $"Operator '{op}' needs a 'value'.");
        var e = expected.Value;

        switch (op.Trim())
        {
            case "==": case "eq": return EqualsLoose(a, e);
            case "!=": case "ne": return !EqualsLoose(a, e);
            case "contains":
                if (a.ValueKind == JsonValueKind.String) return a.GetString()!.Contains(AsString(e), StringComparison.OrdinalIgnoreCase);
                if (a.ValueKind == JsonValueKind.Array) { foreach (var item in a.EnumerateArray()) if (EqualsLoose(item, e)) return true; }
                return false;
        }

        if (!TryNumber(a, out double x) || !TryNumber(e, out double y))
            throw new BridgeCommandException("INVALID_COMPARISON", $"Operator '{op}' needs numbers; got {a.GetRawText()} and {e.GetRawText()}.");
        return op.Trim() switch
        {
            "<" or "lt" => x < y,
            "<=" or "le" => x <= y,
            ">" or "gt" => x > y,
            ">=" or "ge" => x >= y,
            _ => throw new BridgeCommandException("INVALID_OPERATOR", $"Unknown operator '{op}'.")
        };
    }

    private static bool Truthy(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.Number => v.GetDouble() != 0,
        JsonValueKind.String => !string.IsNullOrEmpty(v.GetString()),
        JsonValueKind.Array => v.GetArrayLength() > 0,
        JsonValueKind.Object => true,
        _ => false
    };

    private static bool EqualsLoose(JsonElement a, JsonElement b)
    {
        if (TryNumber(a, out double x) && TryNumber(b, out double y)) return Math.Abs(x - y) < 1e-9;
        if (a.ValueKind is JsonValueKind.True or JsonValueKind.False && b.ValueKind is JsonValueKind.True or JsonValueKind.False)
            return a.GetBoolean() == b.GetBoolean();
        return string.Equals(AsString(a), AsString(b), StringComparison.OrdinalIgnoreCase);
    }

    private static string AsString(JsonElement v) => v.ValueKind == JsonValueKind.String ? v.GetString()! : v.GetRawText();

    private static bool TryNumber(JsonElement v, out double d)
    {
        if (v.ValueKind == JsonValueKind.Number) { d = v.GetDouble(); return true; }
        if (v.ValueKind == JsonValueKind.String && double.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out d)) return true;
        d = 0;
        return false;
    }
}
