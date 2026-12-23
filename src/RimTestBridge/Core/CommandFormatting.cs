using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace SolarWeb.RimTestBridge.Core;

public static class CommandFormatting
{
    public static string ShortType(string type) => type.ToLowerInvariant() switch
    {
        "string" => "str",
        "integer" => "int",
        "number" => "num",
        "boolean" => "bool",
        "object" => "obj",
        "array" => "arr",
        _ => type
    };

    public static string FormatSignature(CommandDescriptor d)
    {
        if (d.Parameters == null || d.Parameters.Count == 0)
            return $"{d.Name}()";

        var sb = new StringBuilder(d.Name.Length + d.Parameters.Count * 16);
        sb.Append(d.Name).Append('(');
        for (int i = 0; i < d.Parameters.Count; i++)
        {
            if (i > 0) sb.Append(", ");
            var p = d.Parameters[i];
            sb.Append(p.Name);
            sb.Append(p.Required ? '*' : '?');
            sb.Append(':').Append(ShortType(p.Type));
        }
        sb.Append(')');
        return sb.ToString();
    }

    public static string FormatCompactLine(CommandDescriptor d)
    {
        string sig = FormatSignature(d);
        if (string.IsNullOrWhiteSpace(d.Description)) return sig;
        string desc = d.Description.Length <= 110 ? d.Description : d.Description[..107] + "...";
        return $"{sig} - {desc}";
    }

    public static string CategoryOf(string commandName)
    {
        int dot1 = commandName.IndexOf('.');
        if (dot1 < 0) return commandName;
        int dot2 = commandName.IndexOf('.', dot1 + 1);
        // Built-in namespaces are 1 segment (pawn.*, ui.*); mod commands use mod.area.verb -> group by mod.area.
        if (dot2 > 0 && !IsBuiltInRoot(commandName[..dot1]))
            return commandName[..dot2];
        return commandName[..dot1];
    }

    private static bool IsBuiltInRoot(string root) => root.ToLowerInvariant() switch
    {
        "audit" or "bill" or "bridge" or "build" or "condition" or "debug" or "dev" or "faction" or "game"
            or "gas" or "gravship" or "harmony" or "hotreload" or "incident" or "items" or "letters" or "logs"
            or "map" or "pawn" or "perf" or "place" or "plant" or "power" or "query" or "quest" or "recipe"
            or "record" or "reflect" or "refuelable" or "research" or "sample" or "scenario" or "shuttle"
            or "spawn" or "sys" or "tests" or "thing" or "time" or "trade" or "ui" or "watch" or "weather"
            or "world" or "zone" => true,
        _ => false
    };

    public static List<string> ClosestMatches(string query, IEnumerable<string> candidates, int max = 5)
    {
        if (string.IsNullOrWhiteSpace(query)) return new List<string>();
        string q = query.Trim().ToLowerInvariant();
        string[] qTokens = q.Split(new[] { '.', '_', '-', ' ' }, StringSplitOptions.RemoveEmptyEntries);

        var scored = new List<(string candidate, int score)>();
        foreach (string c in candidates)
        {
            if (string.IsNullOrEmpty(c)) continue;
            string cl = c.ToLowerInvariant();
            int score;
            if (cl == q) score = 0;
            else if (cl.StartsWith(q, StringComparison.Ordinal)) score = 1;
            else if (cl.Contains(q, StringComparison.Ordinal)) score = 2 + (cl.Length - q.Length) / 8;
            else if (q.Contains(cl, StringComparison.Ordinal)) score = 3 + (q.Length - cl.Length) / 8;
            else
            {
                int shared = 0;
                foreach (string tok in qTokens)
                    if (tok.Length >= 2 && cl.Contains(tok, StringComparison.Ordinal)) shared++;
                int dist = Levenshtein(q, cl);
                int maxLen = Math.Max(q.Length, cl.Length);
                if (shared == 0 && dist > Math.Max(3, maxLen / 2)) continue;
                score = 5 + dist - shared * 2;
            }
            scored.Add((c, score));
        }

        return scored
            .OrderBy(x => x.score)
            .ThenBy(x => x.candidate.Length)
            .ThenBy(x => x.candidate, StringComparer.OrdinalIgnoreCase)
            .Take(max)
            .Select(x => x.candidate)
            .ToList();
    }

    private static int Levenshtein(string a, string b)
    {
        int n = a.Length, m = b.Length;
        if (n == 0) return m;
        if (m == 0) return n;
        if (Math.Abs(n - m) > 24) return Math.Abs(n - m);

        var prev = new int[m + 1];
        var curr = new int[m + 1];
        for (int j = 0; j <= m; j++) prev[j] = j;

        for (int i = 1; i <= n; i++)
        {
            curr[0] = i;
            for (int j = 1; j <= m; j++)
            {
                int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                curr[j] = Math.Min(Math.Min(curr[j - 1] + 1, prev[j] + 1), prev[j - 1] + cost);
            }
            (prev, curr) = (curr, prev);
        }
        return prev[m];
    }
}
