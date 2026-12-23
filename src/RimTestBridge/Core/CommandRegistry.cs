using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SolarWeb.RimTestBridge.Core;

/// <summary>
/// Implemented by any mod that adds commands. Put the implementation in an assembly that RimWorld
/// only loads when RimTestBridge is active (LoadFolders.xml <c>IfModActive="SolarWeb.RimTestBridge"</c>),
/// so players without the bridge never load a type that references it. Name commands
/// <c>yourmodprefix.area.verb</c>; built-in names have no prefix.
/// </summary>
public interface IBridgeCommandProvider
{
    void RegisterCommands(BridgeCommandRegistry registry);
}

/// <summary>
/// A command that spans several frames. <see cref="Step"/> is called once per frame on the main
/// thread until it returns true; <paramref name="result"/> is then the command's result.
/// </summary>
public interface IFrameContinuation
{
    bool Step(out object? result);
}

/// <summary>Optional: a continuation that must undo something if it is cancelled or times out.</summary>
public interface ICancellableContinuation : IFrameContinuation
{
    void OnCancelled();
}

/// <summary>Describes one parameter of a command, for <c>bridge.commands</c> and generated clients/agents.</summary>
public sealed record BridgeParam(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("required")] bool Required,
    [property: JsonPropertyName("description")] string Description)
{
    public static BridgeParam Str(string name, string description, bool required = false) => new(name, "string", required, description);
    public static BridgeParam Int(string name, string description, bool required = false) => new(name, "integer", required, description);
    public static BridgeParam Num(string name, string description, bool required = false) => new(name, "number", required, description);
    public static BridgeParam Bool(string name, string description, bool required = false) => new(name, "boolean", required, description);
    public static BridgeParam Obj(string name, string description, bool required = false) => new(name, "object", required, description);
    public static BridgeParam Arr(string name, string description, bool required = false) => new(name, "array", required, description);
    public static BridgeParam Any(string name, string description, bool required = false) => new(name, "any", required, description);

    /// <summary>The usual optional <c>mapIndex</c> parameter (defaults to the current map).</summary>
    public static BridgeParam MapIndex => Int("mapIndex", "Map index (default: current map).");
}

public sealed class CommandDescriptor
{
    public string Name { get; }
    public string Description { get; }
    public bool IsAsync { get; }
    public IReadOnlyList<BridgeParam>? Parameters { get; }

    /// <summary>The assembly or provider that registered the command (for collision warnings).</summary>
    public string Source { get; }

    internal Func<CommandContext, object?>? SyncHandler { get; }
    internal Func<CommandContext, IFrameContinuation>? AsyncHandler { get; }

    internal CommandDescriptor(string name, string description, string source, IReadOnlyList<BridgeParam>? parameters,
        Func<CommandContext, object?>? syncHandler, Func<CommandContext, IFrameContinuation>? asyncHandler)
    {
        Name = name;
        Description = description;
        Source = source;
        Parameters = parameters;
        SyncHandler = syncHandler;
        AsyncHandler = asyncHandler;
        IsAsync = asyncHandler != null;
    }

    /// <summary>Starts the command. Sync handlers come back as an already-finished continuation.</summary>
    internal IFrameContinuation Start(CommandContext ctx)
    {
        ValidateRequired(ctx);
        var extenders = ctx.Registry.ExtendersOf(Name);
        IFrameContinuation inner = AsyncHandler != null ? AsyncHandler(ctx) : new CompletedContinuation(SyncHandler!(ctx));
        return extenders.Count == 0 ? inner : new ExtendedContinuation(inner, ctx, extenders);
    }

    /// <summary>Runs the registered result extenders once the command finishes and merges their fields into its result.</summary>
    private sealed class ExtendedContinuation : ICancellableContinuation
    {
        private readonly IFrameContinuation inner;
        private readonly CommandContext ctx;
        private readonly IReadOnlyList<BridgeCommandRegistry.ResultExtender> extenders;

        public ExtendedContinuation(IFrameContinuation inner, CommandContext ctx, IReadOnlyList<BridgeCommandRegistry.ResultExtender> extenders)
        {
            this.inner = inner;
            this.ctx = ctx;
            this.extenders = extenders;
        }

        public bool Step(out object? result)
        {
            if (!inner.Step(out object? baseResult)) { result = null; return false; }
            result = BridgeCommandRegistry.ApplyExtenders(ctx, baseResult, extenders);
            return true;
        }

        public void OnCancelled()
        {
            if (inner is ICancellableContinuation c) c.OnCancelled();
        }
    }

    private void ValidateRequired(CommandContext ctx)
    {
        if (Parameters == null) return;
        foreach (var p in Parameters)
        {
            if (p.Required && !HasParamOrAlias(ctx, p.Name))
                throw new BridgeCommandException("MISSING_PARAM",
                    $"Required parameter '{p.Name}' ({p.Type}) is missing. {p.Description} Usage: {CommandFormatting.FormatSignature(this)}");
        }
    }

    private static bool HasParamOrAlias(CommandContext ctx, string name)
    {
        if (ctx.Has(name)) return true;
        if (string.Equals(name, "pawnId", StringComparison.OrdinalIgnoreCase))
            return ctx.Has("thingId") || ctx.Has("id") || ctx.Has("pawn");
        if (string.Equals(name, "thingId", StringComparison.OrdinalIgnoreCase))
            return ctx.Has("id") || ctx.Has("pawnId");
        if (string.Equals(name, "x", StringComparison.OrdinalIgnoreCase) || string.Equals(name, "z", StringComparison.OrdinalIgnoreCase))
            return HasNestedCoord(ctx, "pos", name) || HasNestedCoord(ctx, "cell", name);
        return false;
    }

    private static bool HasNestedCoord(CommandContext ctx, string container, string axis) =>
        ctx.TryGetProperty(container, out var obj) && obj.ValueKind == JsonValueKind.Object &&
        obj.EnumerateObject().Any(p => string.Equals(p.Name, axis, StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind != JsonValueKind.Null);

    public object Describe(IReadOnlyList<string>? aliases = null) => new
    {
        name = Name,
        description = Description,
        isAsync = IsAsync,
        source = Source,
        @params = Parameters,
        aliases = aliases is { Count: > 0 } ? aliases : null
    };

    private sealed class CompletedContinuation : IFrameContinuation
    {
        private readonly object? value;
        public CompletedContinuation(object? value) { this.value = value; }
        public bool Step(out object? result) { result = value; return true; }
    }
}

public sealed class BridgeCommandRegistry
{
    private readonly ConcurrentDictionary<string, CommandDescriptor> commands = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> aliases = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Receives warnings (name collisions). The bootstrap routes it to the RimWorld log.</summary>
    public Action<string>? Warn { get; set; }

    /// <summary>Label recorded on commands registered from now on; set by the bootstrap per provider.</summary>
    public string CurrentSource { get; set; } = "RimTestBridge";

    public void Register(string name, string description, Func<CommandContext, object?> handler, params BridgeParam[] parameters) =>
        Add(new CommandDescriptor(name, description, CurrentSource, parameters.Length > 0 ? parameters : null, handler, null));

    public void RegisterAsync(string name, string description, Func<CommandContext, IFrameContinuation> handler, params BridgeParam[] parameters) =>
        Add(new CommandDescriptor(name, description, CurrentSource, parameters.Length > 0 ? parameters : null, null, handler));

    /// <summary>
    /// Makes <paramref name="alias"/> resolve to <paramref name="target"/>. Used to keep old names
    /// working for a release after a command is renamed or promoted into the bridge.
    /// </summary>
    public void RegisterAlias(string alias, string target)
    {
        if (commands.ContainsKey(alias))
            Warn?.Invoke($"Alias '{alias}' ({CurrentSource}) shadows a command of the same name; the command wins.");
        aliases[alias] = target;
    }

    /// <summary>
    /// A function that runs after a command succeeds. It gets the command's parameters and its result,
    /// may act on the game, and returns an object whose properties are added to the result (replacing
    /// any with the same name), or null to add nothing.
    /// </summary>
    public delegate object? ResultExtender(CommandContext ctx, JsonElement result);

    private readonly ConcurrentDictionary<string, List<ResultExtender>> extenders = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Adds mod-specific data or behaviour to a command another provider owns, e.g. extra quest-part
    /// state on <c>quest.status</c>. Extenders run in registration order on the main thread.
    /// </summary>
    public void Extend(string command, ResultExtender extender)
    {
        string target = aliases.TryGetValue(command, out string? t) ? t : command;
        var list = extenders.GetOrAdd(target, _ => new List<ResultExtender>());
        lock (list) list.Add(extender);
    }

    internal IReadOnlyList<ResultExtender> ExtendersOf(string command)
    {
        if (!extenders.TryGetValue(command, out var list)) return Array.Empty<ResultExtender>();
        lock (list) return list.ToArray();
    }

    internal static object? ApplyExtenders(CommandContext ctx, object? baseResult, IReadOnlyList<ResultExtender> list)
    {
        JsonElement current = BridgeJson.ToElement(baseResult);
        foreach (var extender in list)
        {
            object? extra = extender(ctx, current);
            if (extra == null) continue;
            var merged = current.ValueKind == JsonValueKind.Object
                ? (System.Text.Json.Nodes.JsonObject)System.Text.Json.Nodes.JsonNode.Parse(current.GetRawText())!
                : new System.Text.Json.Nodes.JsonObject { ["value"] = System.Text.Json.Nodes.JsonNode.Parse(current.GetRawText()) };
            JsonElement extraEl = BridgeJson.ToElement(extra);
            if (extraEl.ValueKind != JsonValueKind.Object)
                throw new BridgeCommandException("BAD_EXTENDER", $"A result extender of '{ctx.CommandName}' returned a non-object.");
            foreach (var prop in extraEl.EnumerateObject())
                merged[prop.Name] = System.Text.Json.Nodes.JsonNode.Parse(prop.Value.GetRawText());
            current = JsonSerializer.SerializeToElement(merged);
        }
        return current;
    }

    private void Add(CommandDescriptor descriptor)
    {
        if (commands.TryGetValue(descriptor.Name, out var existing))
        {
            Warn?.Invoke($"Command '{descriptor.Name}' registered by {descriptor.Source} replaces the one from {existing.Source}. " +
                         "Prefix mod commands with the mod's name (e.g. 'mymod.area.verb') to avoid collisions.");
        }
        commands[descriptor.Name] = descriptor;
    }

    public bool TryGet(string name, out CommandDescriptor descriptor)
    {
        if (commands.TryGetValue(name, out descriptor!)) return true;
        if (aliases.TryGetValue(name, out string? target) && commands.TryGetValue(target, out descriptor!)) return true;
        descriptor = null!;
        return false;
    }

    public IReadOnlyList<CommandDescriptor> ListAll() =>
        commands.Values.OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase).ToList();

    public IReadOnlyList<string> AliasesOf(string name) =>
        aliases.Where(kv => string.Equals(kv.Value, name, StringComparison.OrdinalIgnoreCase)).Select(kv => kv.Key).OrderBy(a => a).ToList();

    /// <summary>The <c>bridge.commands</c> / <c>sys.listCommands</c> payload. detail: categories | compact | full.</summary>
    public object Describe(string? filter = null, string? detail = null)
    {
        string? trimmed = string.IsNullOrWhiteSpace(filter) ? null : filter.Trim();
        string mode = detail?.Trim().ToLowerInvariant() ?? "";
        if (mode is not ("categories" or "compact" or "full"))
        {
            if (trimmed == null) mode = "categories";
            else if (TryGet(trimmed, out _)) mode = "full";
            else mode = "compact";
        }

        var all = ListAll();

        if (mode == "categories" && trimmed == null)
        {
            var groups = all
                .GroupBy(c => CommandFormatting.CategoryOf(c.Name), StringComparer.OrdinalIgnoreCase)
                .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
                .Select(g => new
                {
                    category = g.Key,
                    count = g.Count(),
                    examples = g.Take(4).Select(c => c.Name).ToList()
                })
                .ToList();
            return new { detail = "categories", count = all.Count, categories = groups };
        }

        List<CommandDescriptor> matched;
        if (trimmed != null && detail == null && TryGet(trimmed, out var exact))
        {
            matched = new List<CommandDescriptor> { exact };
        }
        else
        {
            matched = all
                .Where(c => trimmed == null || c.Name.Contains(trimmed, StringComparison.OrdinalIgnoreCase)
                            || c.Description.Contains(trimmed, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        if (mode == "compact")
        {
            return new
            {
                detail = "compact",
                count = matched.Count,
                commands = matched.Select(CommandFormatting.FormatCompactLine).ToList()
            };
        }

        return new
        {
            detail = "full",
            count = matched.Count,
            commands = matched.Select(c => c.Describe(AliasesOf(c.Name))).ToList()
        };
    }
}

public sealed class CommandContext
{
    public string CommandName { get; }
    public JsonElement? Params { get; }
    public LogCaptureBuffer LogBuffer { get; }
    public BridgeCommandRegistry Registry { get; }

    public CommandContext(string commandName, JsonElement? parameters, LogCaptureBuffer logBuffer, BridgeCommandRegistry registry)
    {
        CommandName = commandName;
        Params = parameters;
        LogBuffer = logBuffer;
        Registry = registry;
    }

    /// <summary>
    /// Runs another <b>synchronous</b> command right now (main thread) and returns its result as JSON.
    /// Used by composite commands (time.stepUntil, game.roundTrip, in-game tests).
    /// </summary>
    public JsonElement InvokeCommand(string command, object? parameters = null)
    {
        if (!Registry.TryGet(command, out var descriptor))
            throw new BridgeCommandException("UNKNOWN_COMMAND", $"Unknown command '{command}'.");
        if (descriptor.IsAsync)
            throw new BridgeCommandException("ASYNC_NOT_ALLOWED", $"Command '{command}' spans frames and cannot be invoked inline.");
        JsonElement? p = parameters switch
        {
            null => null,
            JsonElement el => el,
            _ => BridgeJson.ToElement(parameters)
        };
        var cont = descriptor.Start(new CommandContext(descriptor.Name, p, LogBuffer, Registry));
        cont.Step(out object? result);
        return BridgeJson.ToElement(result);
    }

    /// <summary>Starts any command (sync or async) as a continuation, for composite async commands.</summary>
    public IFrameContinuation StartCommand(string command, JsonElement? parameters)
    {
        if (!Registry.TryGet(command, out var descriptor))
            throw new BridgeCommandException("UNKNOWN_COMMAND", $"Unknown command '{command}'.");
        return descriptor.Start(new CommandContext(descriptor.Name, parameters, LogBuffer, Registry));
    }

    public bool Has(string name) => TryGetProperty(name, out var v) && v.ValueKind != JsonValueKind.Null;

    public bool TryGetProperty(string name, out JsonElement value)
    {
        if (Params.HasValue && Params.Value.ValueKind == JsonValueKind.Object)
        {
            if (Params.Value.TryGetProperty(name, out value))
                return true;

            foreach (var prop in Params.Value.EnumerateObject())
            {
                if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = prop.Value;
                    return true;
                }
            }
        }
        value = default;
        return false;
    }

    public string RequireString(string name)
    {
        string? val = GetString(name);
        if (string.IsNullOrWhiteSpace(val))
            throw new BridgeCommandException("MISSING_PARAM", $"Required string parameter '{name}' is missing or empty.");
        return val;
    }

    public string? GetString(string name, string? defaultValue = null)
    {
        if (!TryGetProperty(name, out var el) || el.ValueKind == JsonValueKind.Null)
            return defaultValue;
        return el.ValueKind == JsonValueKind.String ? el.GetString() : el.ToString();
    }

    public List<string> GetStringList(string name)
    {
        var list = new List<string>();
        if (!TryGetProperty(name, out var el)) return list;
        if (el.ValueKind == JsonValueKind.Array)
        {
            foreach (var e in el.EnumerateArray())
                if (e.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(e.GetString())) list.Add(e.GetString()!);
        }
        else if (el.ValueKind == JsonValueKind.String)
        {
            list.AddRange(el.GetString()!.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        }
        return list;
    }

    public int RequireInt(string name)
    {
        int? val = GetInt(name);
        if (!val.HasValue)
            throw new BridgeCommandException("MISSING_PARAM", $"Required integer parameter '{name}' is missing.");
        return val.Value;
    }

    public int? GetInt(string name, int? defaultValue = null)
    {
        if (!TryGetProperty(name, out var el) || el.ValueKind == JsonValueKind.Null)
            return defaultValue;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int i))
            return i;
        if (el.ValueKind == JsonValueKind.String && int.TryParse(el.GetString(), out int parsed))
            return parsed;
        throw new BridgeCommandException("INVALID_PARAM", $"Parameter '{name}' must be an integer.");
    }

    public long? GetLong(string name, long? defaultValue = null)
    {
        if (!TryGetProperty(name, out var el) || el.ValueKind == JsonValueKind.Null)
            return defaultValue;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out long l))
            return l;
        if (el.ValueKind == JsonValueKind.String && long.TryParse(el.GetString(), out long parsed))
            return parsed;
        throw new BridgeCommandException("INVALID_PARAM", $"Parameter '{name}' must be an integer.");
    }

    public float? GetFloat(string name, float? defaultValue = null)
    {
        if (!TryGetProperty(name, out var el) || el.ValueKind == JsonValueKind.Null)
            return defaultValue;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetSingle(out float f))
            return f;
        if (el.ValueKind == JsonValueKind.String && float.TryParse(el.GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float parsed))
            return parsed;
        throw new BridgeCommandException("INVALID_PARAM", $"Parameter '{name}' must be a number.");
    }

    public bool GetBool(string name, bool defaultValue = false)
    {
        if (!TryGetProperty(name, out var el) || el.ValueKind == JsonValueKind.Null)
            return defaultValue;
        if (el.ValueKind == JsonValueKind.True) return true;
        if (el.ValueKind == JsonValueKind.False) return false;
        if (el.ValueKind == JsonValueKind.String && bool.TryParse(el.GetString(), out bool b))
            return b;
        throw new BridgeCommandException("INVALID_PARAM", $"Parameter '{name}' must be a boolean.");
    }
}
