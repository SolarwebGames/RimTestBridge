using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using SolarWeb.RimTestBridge.Core;
using static SolarWeb.RimTestBridge.Core.BridgeParam;

namespace SolarWeb.RimTestBridge.Commands;

/// <summary>
/// <c>scenario.apply</c>: builds a test setup from a declarative spec in one call, by running the
/// existing commands in a fixed order. See docs/SCENARIOS.md.
/// </summary>
internal static class ScenarioCommands
{
    /// <summary>Sections in the order they run, with the command each entry becomes.</summary>
    private static readonly (string section, string command)[] Sections =
    {
        ("seed", "game.seed"),
        ("isolation", "game.isolation"),
        ("weather", "weather.set"),
        ("conditions", "condition.start"),
        ("research", "research.unlock"),
        ("clear", "map.clearRect"),
        ("terrain", "map.setTerrain"),
        ("roof", "map.setRoof"),
        ("rooms", "map.buildRoom"),
        ("things", "spawn.thing"),
        ("pawns", "spawn.pawn"),
        ("commands", "")
    };

    public static void Register(BridgeCommandRegistry registry)
    {
        registry.Register("scenario.apply", "Builds a scenario from a spec: seed, isolation, weather, conditions, research, clear/terrain/roof rects, rooms, things, pawns (with skills, needs, hediffs) and extra commands, in that order. Entries with an \"id\" can be referenced later as ${id} (thingId) or ${id.path}. Stops at the first failing entry. Returns ids by name.", ctx =>
        {
            if (!ctx.TryGetProperty("spec", out var spec) || spec.ValueKind != JsonValueKind.Object)
                throw new BridgeCommandException("MISSING_PARAM", "spec (object) is required.");
            int? mapIndex = ctx.GetInt("mapIndex") ?? (spec.TryGetProperty("mapIndex", out var mi) && mi.TryGetInt32(out int m) ? m : null);

            var template = new ScenarioTemplate();
            var steps = new List<object>();
            int stepIndex = 0;

            JsonElement Run(string section, string command, JsonElement rawParams, string? id)
            {
                stepIndex++;
                JsonElement p = template.Substitute(rawParams);
                if (mapIndex.HasValue && p.ValueKind == JsonValueKind.Object && !p.TryGetProperty("mapIndex", out _))
                {
                    var obj = (JsonObject)JsonNode.Parse(p.GetRawText())!;
                    obj["mapIndex"] = mapIndex.Value;
                    p = JsonSerializer.SerializeToElement(obj);
                }
                JsonElement result;
                try
                {
                    result = ctx.InvokeCommand(command, p);
                }
                catch (BridgeCommandException ex)
                {
                    throw new BridgeCommandException("SCENARIO_STEP_FAILED",
                        $"Step {stepIndex} ({section}{(id != null ? " '" + id + "'" : "")}: {command}) failed: [{ex.Code}] {ex.Message}");
                }
                if (id != null) template.Record(id, result);
                steps.Add(new { step = stepIndex, section, command, id });
                return result;
            }

            foreach (var (section, command) in Sections)
            {
                if (!spec.TryGetProperty(section, out var value) || value.ValueKind == JsonValueKind.Null) continue;
                switch (section)
                {
                    case "seed":
                        Run(section, command, JsonSerializer.SerializeToElement(new { seed = value.GetInt32() }), null);
                        break;
                    case "isolation":
                        Run(section, command, value.ValueKind == JsonValueKind.True ? JsonSerializer.SerializeToElement(new { all = false }) : value, null);
                        break;
                    case "weather":
                        Run(section, command, value.ValueKind == JsonValueKind.String ? JsonSerializer.SerializeToElement(new { weather = value.GetString() }) : value, null);
                        break;
                    case "research":
                        Run(section, command, value.ValueKind switch
                        {
                            JsonValueKind.String when value.GetString() == "all" => JsonSerializer.SerializeToElement(new { all = true }),
                            JsonValueKind.Array => JsonSerializer.SerializeToElement(new { defNames = value.EnumerateArray().Select(e => e.GetString()).ToList() }),
                            _ => value
                        }, null);
                        break;
                    case "commands":
                        foreach (var entry in Entries(value, section))
                        {
                            string cmd = entry.TryGetProperty("command", out var c) ? c.GetString()! : throw new BridgeCommandException("INVALID_PARAM", "commands entries need 'command'.");
                            var p = entry.TryGetProperty("params", out var pp) ? pp : JsonSerializer.SerializeToElement(new { });
                            Run(section, cmd, p, IdOf(entry));
                        }
                        break;
                    case "pawns":
                        foreach (var entry in Entries(value, section))
                        {
                            string? id = IdOf(entry);
                            var pawn = Run(section, command, Without(entry, "id", "skills", "needs", "hediffs"), id);
                            int pawnId = pawn.GetProperty("thingId").GetInt32();
                            if (entry.TryGetProperty("skills", out var skills))
                                foreach (var s in skills.EnumerateObject())
                                    Run(section, "pawn.setSkill", JsonSerializer.SerializeToElement(new { pawnId, skill = s.Name, level = s.Value.GetInt32() }), null);
                            if (entry.TryGetProperty("needs", out var needs))
                                foreach (var n in needs.EnumerateObject())
                                    Run(section, "pawn.setNeed", JsonSerializer.SerializeToElement(new { pawnId, need = n.Name, level = n.Value.GetDouble() }), null);
                            if (entry.TryGetProperty("hediffs", out var hediffs))
                                foreach (var h in hediffs.EnumerateArray())
                                    Run(section, "pawn.addHediff", h.ValueKind == JsonValueKind.String
                                        ? JsonSerializer.SerializeToElement(new { pawnId, hediff = h.GetString() })
                                        : Merge(h, pawnId), null);
                        }
                        break;
                    default:
                        foreach (var entry in Entries(value, section))
                            Run(section, command, Without(entry, "id"), IdOf(entry));
                        break;
                }
            }

            var ids = template.Results.Keys.ToDictionary(k => k, k => (object?)template.IdOf(k));
            return new { ok = true, steps = steps.Count, ids, results = template.Results, log = steps };
        }, Obj("spec", "The scenario spec (see docs/SCENARIOS.md).", true), MapIndex);
    }

    private static IEnumerable<JsonElement> Entries(JsonElement value, string section)
    {
        if (value.ValueKind == JsonValueKind.Array) return value.EnumerateArray().ToList();
        if (value.ValueKind == JsonValueKind.Object) return new[] { value };
        throw new BridgeCommandException("INVALID_PARAM", $"'{section}' must be an object or an array of objects.");
    }

    private static string? IdOf(JsonElement entry) =>
        entry.ValueKind == JsonValueKind.Object && entry.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String ? id.GetString() : null;

    private static JsonElement Without(JsonElement entry, params string[] keys)
    {
        var obj = (JsonObject)JsonNode.Parse(entry.GetRawText())!;
        foreach (string k in keys) obj.Remove(k);
        return JsonSerializer.SerializeToElement(obj);
    }

    private static JsonElement Merge(JsonElement entry, int pawnId)
    {
        var obj = (JsonObject)JsonNode.Parse(entry.GetRawText())!;
        obj["pawnId"] = pawnId;
        return JsonSerializer.SerializeToElement(obj);
    }
}
