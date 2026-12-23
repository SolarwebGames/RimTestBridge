using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using HarmonyLib;
using SolarWeb.RimTestBridge.Core;
using Verse;
using static SolarWeb.RimTestBridge.Core.BridgeParam;

namespace SolarWeb.RimTestBridge.Commands;

/// <summary>
/// Reflection escape hatch (<c>reflect.*</c>): read, write and call any member reached from a static
/// type, a def, a thing, or one of a thing's comps. Off unless "Allow reflection commands" is enabled
/// in the bridge settings (or -testbridge-reflection is passed): it can corrupt a save.
/// </summary>
internal static class ReflectCommands
{
    private const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.FlattenHierarchy;

    private static readonly BridgeParam[] RootParams =
    {
        Str("path", "Member path from the root, e.g. 'Verse.Find.TickManager.TicksGame' (type prefix) or 'def.statBases[0].value'. Indexers: [n] or [\"key\"].", true),
        Str("type", "Static root type (full name); alternatively start path with it."),
        Int("thingId", "Root at a thing on the map."),
        Str("comp", "With thingId: root at the first comp of this type name."),
        Str("def", "Root at a def: 'ThingDef:Steel'."),
        MapIndex
    };

    public static void Register(BridgeCommandRegistry registry)
    {
        registry.Register("reflect.get", "Reads a field/property/indexer path. Returns a JSON-safe rendering (defs as defName, things as id, collections up to maxItems).", ctx =>
        {
            RequireEnabled();
            var (obj, type, rest) = ResolveRoot(ctx);
            object? value = Walk(obj, type, rest, out _);
            return new { path = ctx.GetString("path"), type = value?.GetType().FullName, value = Render(value, ctx.GetInt("depth", 2)!.Value, ctx.GetInt("maxItems", 50)!.Value) };
        }, RootParams.Concat(new[] { Int("depth", "Render depth for objects (default 2)."), Int("maxItems", "Max collection items (default 50).") }).ToArray());

        registry.Register("reflect.set", "Writes a field or property at the end of a path. value is converted to the member type (numbers, bools, strings, enums, defs by defName, IntVec3 {x,z}, things by id).", ctx =>
        {
            RequireEnabled();
            var (obj, type, rest) = ResolveRoot(ctx);
            int lastDot = LastMemberSplit(rest);
            string parentPath = lastDot < 0 ? "" : rest[..lastDot];
            string member = lastDot < 0 ? rest : rest[(lastDot + 1)..];
            object? parent = Walk(obj, type, parentPath, out Type parentType);
            if (!ctx.TryGetProperty("value", out var valueEl)) throw new BridgeCommandException("MISSING_PARAM", "value required.");

            Type t = parent?.GetType() ?? parentType;
            MemberInfo m = FindMember(t, member) ?? throw new BridgeCommandException("MEMBER_NOT_FOUND", $"{t.FullName} has no field/property '{member}'.");
            object? before = GetMember(m, parent);
            object? converted = ConvertTo(valueEl, MemberType(m));
            switch (m)
            {
                case FieldInfo f: f.SetValue(parent, converted); break;
                case PropertyInfo p:
                    var setter = p.GetSetMethod(true) ?? throw new BridgeCommandException("READ_ONLY", $"{t.Name}.{p.Name} has no setter.");
                    setter.Invoke(parent, new[] { converted });
                    break;
            }
            return new { path = ctx.GetString("path"), before = Render(before, 1, 20), after = Render(GetMember(m, parent), 1, 20) };
        }, RootParams.Concat(new[] { Any("value", "New value.", true) }).ToArray());

        registry.Register("reflect.call", "Calls a method at the end of a path with args (array). Overloads are matched by argument count, then by convertibility.", ctx =>
        {
            RequireEnabled();
            var (obj, type, rest) = ResolveRoot(ctx);
            int lastDot = LastMemberSplit(rest);
            string parentPath = lastDot < 0 ? "" : rest[..lastDot];
            string method = lastDot < 0 ? rest : rest[(lastDot + 1)..];
            object? target = Walk(obj, type, parentPath, out Type targetType);
            Type t = target?.GetType() ?? targetType;

            var args = ctx.TryGetProperty("args", out var argsEl) && argsEl.ValueKind == JsonValueKind.Array
                ? argsEl.EnumerateArray().ToList()
                : new List<JsonElement>();
            var candidates = t.GetMethods(All).Where(mi => mi.Name == method && mi.GetParameters().Length >= args.Count
                                                          && mi.GetParameters().Skip(args.Count).All(p => p.HasDefaultValue)).ToList();
            if (candidates.Count == 0) throw new BridgeCommandException("METHOD_NOT_FOUND", $"{t.FullName} has no method '{method}' taking {args.Count} argument(s).");

            Exception? last = null;
            foreach (var mi in candidates.OrderBy(c => c.GetParameters().Length))
            {
                object?[] converted;
                try
                {
                    var ps = mi.GetParameters();
                    converted = ps.Select((p, i) => i < args.Count ? ConvertTo(args[i], p.ParameterType) : p.DefaultValue).ToArray();
                }
                catch (Exception ex) { last = ex; continue; }
                object? ret = mi.Invoke(mi.IsStatic ? null : target, converted);
                return new { method = mi.DeclaringType?.FullName + "." + mi.Name, returnType = mi.ReturnType.Name, result = Render(ret, ctx.GetInt("depth", 2)!.Value, 50) };
            }
            throw new BridgeCommandException("ARGS_NOT_CONVERTIBLE", $"No overload of {method} accepts the given args: {last?.Message}");
        }, RootParams.Concat(new[] { Arr("args", "Arguments."), Int("depth", "Render depth (default 2).") }).ToArray());
    }

    private static void RequireEnabled()
    {
        if (!BridgeBootstrap.Settings.allowReflection)
            throw new BridgeCommandException("REFLECTION_DISABLED",
                "reflect.* is off. Enable 'Allow reflection commands' in the RimTestBridge mod settings, or launch with -testbridge-reflection.");
    }

    private static (object? obj, Type type, string rest) ResolveRoot(CommandContext ctx)
    {
        string path = ctx.GetString("path", "")!.Trim();
        if (ctx.Has("thingId"))
        {
            Map map = ctx.RequireMap();
            Thing thing = ctx.RequireThing(map);
            if (ctx.GetString("comp") is { Length: > 0 } compName)
            {
                var comp = (thing as ThingWithComps)?.AllComps.FirstOrDefault(c => c.GetType().Name == compName || c.GetType().FullName == compName)
                           ?? throw new BridgeCommandException("COMP_NOT_FOUND", $"Thing #{thing.thingIDNumber} has no comp '{compName}'.");
                return (comp, comp.GetType(), path);
            }
            return (thing, thing.GetType(), path);
        }
        if (ctx.GetString("def") is { Length: > 0 } defSpec)
        {
            int colon = defSpec.IndexOf(':');
            if (colon < 0) throw new BridgeCommandException("INVALID_PARAM", "def must be 'DefType:defName'.");
            Type defType = GenTypes.GetTypeInAnyAssembly(defSpec[..colon]) ?? GenTypes.GetTypeInAnyAssembly("RimWorld." + defSpec[..colon]) ?? GenTypes.GetTypeInAnyAssembly("Verse." + defSpec[..colon])
                           ?? throw new BridgeCommandException("TYPE_NOT_FOUND", $"No def type '{defSpec[..colon]}'.");
            Def def = GenDefDatabase.GetDef(defType, defSpec[(colon + 1)..], errorOnFail: false)
                      ?? throw new BridgeCommandException("UNKNOWN_DEF", $"{defType.Name} '{defSpec[(colon + 1)..]}' not found.");
            return (def, def.GetType(), path);
        }
        if (ctx.GetString("type") is { Length: > 0 } typeName)
        {
            Type t = GenTypes.GetTypeInAnyAssembly(typeName) ?? AccessTools.TypeByName(typeName) ?? throw new BridgeCommandException("TYPE_NOT_FOUND", $"Type '{typeName}' not found.");
            return (null, t, path);
        }

        // Longest dotted prefix of the path that names a type.
        var parts = path.Split('.');
        for (int n = parts.Length - 1; n >= 1; n--)
        {
            string candidate = string.Join(".", parts.Take(n));
            if (candidate.Contains('[')) continue;
            Type? t = GenTypes.GetTypeInAnyAssembly(candidate) ?? AccessTools.TypeByName(candidate);
            if (t != null) return (null, t, string.Join(".", parts.Skip(n)));
        }
        throw new BridgeCommandException("ROOT_NOT_FOUND", "Give thingId, def, type, or a path that starts with a full type name.");
    }

    private static int LastMemberSplit(string path)
    {
        int depth = 0;
        for (int i = path.Length - 1; i >= 0; i--)
        {
            if (path[i] == ']') depth++;
            else if (path[i] == '[') depth--;
            else if (path[i] == '.' && depth == 0) return i;
        }
        return -1;
    }

    private static object? Walk(object? obj, Type type, string path, out Type finalType)
    {
        finalType = type;
        if (string.IsNullOrEmpty(path)) return obj;
        int i = 0;
        while (i < path.Length)
        {
            if (path[i] == '.') { i++; continue; }
            if (path[i] == '[')
            {
                int close = path.IndexOf(']', i);
                string key = path[(i + 1)..close].Trim();
                i = close + 1;
                obj = Index(obj, key);
                finalType = obj?.GetType() ?? typeof(object);
                continue;
            }
            int end = i;
            while (end < path.Length && path[end] != '.' && path[end] != '[') end++;
            string name = path[i..end];
            i = end;
            Type t = obj?.GetType() ?? finalType;
            MemberInfo m = FindMember(t, name) ?? throw new BridgeCommandException("MEMBER_NOT_FOUND", $"{t.FullName} has no field/property '{name}'.");
            obj = GetMember(m, obj);
            finalType = obj?.GetType() ?? MemberType(m);
            if (obj == null && i < path.Length) throw new BridgeCommandException("NULL_IN_PATH", $"'{name}' is null.");
        }
        return obj;
    }

    private static object? Index(object? obj, string key)
    {
        if (obj == null) throw new BridgeCommandException("NULL_IN_PATH", "Cannot index null.");
        bool quoted = key.Length >= 2 && (key[0] == '"' || key[0] == '\'');
        string raw = quoted ? key[1..^1] : key;
        if (obj is IDictionary dict)
        {
            foreach (DictionaryEntry e in dict)
                if (string.Equals(RenderKey(e.Key), raw, StringComparison.OrdinalIgnoreCase)) return e.Value;
            throw new BridgeCommandException("KEY_NOT_FOUND", $"Key '{raw}' not found.");
        }
        if (!quoted && int.TryParse(raw, out int n))
        {
            if (obj is IList list) return n >= 0 && n < list.Count ? list[n] : throw new BridgeCommandException("INDEX_OUT_OF_RANGE", $"[{n}] of {list.Count}.");
            if (obj is IEnumerable en) return en.Cast<object?>().ElementAtOrDefault(n);
        }
        throw new BridgeCommandException("NOT_INDEXABLE", $"{obj.GetType().Name} cannot be indexed with [{key}].");
    }

    private static string RenderKey(object? key) => key switch
    {
        Def d => d.defName,
        null => "null",
        _ => key.ToString() ?? ""
    };

    private static MemberInfo? FindMember(Type t, string name) =>
        (MemberInfo?)AccessTools.Field(t, name) ?? AccessTools.Property(t, name);

    private static Type MemberType(MemberInfo m) => m is FieldInfo f ? f.FieldType : ((PropertyInfo)m).PropertyType;

    private static object? GetMember(MemberInfo m, object? obj) => m switch
    {
        FieldInfo f => f.GetValue(f.IsStatic ? null : obj),
        PropertyInfo p => p.GetGetMethod(true) is { } g ? g.Invoke(g.IsStatic ? null : obj, null) : throw new BridgeCommandException("WRITE_ONLY", $"{p.Name} has no getter."),
        _ => null
    };

    internal static object? ConvertTo(JsonElement el, Type type)
    {
        Type? nullable = Nullable.GetUnderlyingType(type);
        if (el.ValueKind == JsonValueKind.Null)
        {
            if (type.IsValueType && nullable == null) throw new BridgeCommandException("INVALID_VALUE", $"null is not a valid {type.Name}.");
            return null;
        }
        type = nullable ?? type;

        if (type == typeof(string)) return el.ValueKind == JsonValueKind.String ? el.GetString() : el.GetRawText();
        if (type == typeof(bool)) return el.ValueKind == JsonValueKind.String ? bool.Parse(el.GetString()!) : el.GetBoolean();
        if (type.IsEnum) return Enum.Parse(type, el.ValueKind == JsonValueKind.String ? el.GetString()! : el.GetRawText(), ignoreCase: true);
        if (type.IsPrimitive || type == typeof(decimal))
            return Convert.ChangeType(el.ValueKind == JsonValueKind.String ? el.GetString() : el.GetRawText(), type, CultureInfo.InvariantCulture);
        if (typeof(Def).IsAssignableFrom(type))
            return GenDefDatabase.GetDef(type, el.GetString()!, errorOnFail: false) ?? throw new BridgeCommandException("UNKNOWN_DEF", $"{type.Name} '{el.GetString()}' not found.");
        if (type == typeof(IntVec3))
            return new IntVec3(el.GetProperty("x").GetInt32(), el.TryGetProperty("y", out var y) ? y.GetInt32() : 0, el.GetProperty("z").GetInt32());
        if (typeof(Thing).IsAssignableFrom(type) && el.ValueKind == JsonValueKind.Number)
            return RimWorldCommandContextExtensions.FindThingAnywhere(el.GetInt32()) ?? throw new BridgeCommandException("THING_NOT_FOUND", $"Thing #{el.GetInt32()} not found.");
        if (type == typeof(object))
            return el.ValueKind switch
            {
                JsonValueKind.String => el.GetString(),
                JsonValueKind.Number => el.TryGetInt32(out int i) ? i : el.GetDouble(),
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => el.GetRawText()
            };
        return JsonSerializer.Deserialize(el.GetRawText(), type, BridgeJson.Options);
    }

    /// <summary>Turns any game object into something System.Text.Json can write without walking the world graph.</summary>
    internal static object? Render(object? value, int depth, int maxItems)
    {
        switch (value)
        {
            case null: return null;
            case string or bool or char: return value;
            case Enum e: return e.ToString();
            case float f: return float.IsFinite(f) ? f : f.ToString(CultureInfo.InvariantCulture);
            case double d: return double.IsFinite(d) ? d : d.ToString(CultureInfo.InvariantCulture);
            case IConvertible when value.GetType().IsPrimitive || value is decimal: return value;
            case Def def: return new { def = def.GetType().Name, defName = def.defName };
            case Thing t: return new { thingId = t.thingIDNumber, def = t.def?.defName, label = t.LabelShort, spawned = t.Spawned };
            case IntVec3 c: return new { x = c.x, y = c.y, z = c.z };
            case UnityEngine.Vector3 v: return new { x = v.x, y = v.y, z = v.z };
            case UnityEngine.Color col: return new { r = col.r, g = col.g, b = col.b, a = col.a };
            case Type type: return type.FullName;
            case IDictionary dict:
                if (depth <= 0) return $"{value.GetType().Name} (count {dict.Count})";
                var map = new Dictionary<string, object?>();
                foreach (DictionaryEntry e in dict)
                {
                    if (map.Count >= maxItems) break;
                    map[RenderKey(e.Key)] = Render(e.Value, depth - 1, maxItems);
                }
                return new { count = dict.Count, items = map };
            case IEnumerable en:
                if (depth <= 0) return value.GetType().Name;
                var items = new List<object?>();
                int total = 0;
                foreach (var item in en)
                {
                    if (items.Count < maxItems) items.Add(Render(item, depth - 1, maxItems));
                    total++;
                    if (total > 100_000) break;
                }
                return new { count = total, items };
        }

        if (depth <= 0) return value.ToString();
        var fields = new Dictionary<string, object?>();
        foreach (var f in value.GetType().GetFields(BindingFlags.Public | BindingFlags.Instance).Take(60))
        {
            try { fields[f.Name] = Render(f.GetValue(value), depth - 1, maxItems); } catch { }
        }
        return new { type = value.GetType().FullName, toString = value.ToString(), fields };
    }
}
