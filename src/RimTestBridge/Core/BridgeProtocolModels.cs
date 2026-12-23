using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SolarWeb.RimTestBridge.Core;

/// <summary>Version information reported by <c>hello</c> and <c>bridge.health</c>.</summary>
public static class BridgeInfo
{
    /// <summary>
    /// Wire protocol version. 1 was the HTTP-only bridge; 2 is the WebSocket protocol described in
    /// docs/PROTOCOL.md. Bump the major number on any breaking change to message shapes.
    /// </summary>
    public const int ProtocolVersion = 3;

    public static string AssemblyVersion { get; } =
        typeof(BridgeInfo).Assembly.GetName().Version?.ToString() ?? "0.0.0.0";
}

public sealed class BridgeCommandException : Exception
{
    public string Code { get; }

    public BridgeCommandException(string code, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Code = code;
    }
}

/// <summary>One command invocation: a top-level <c>rpc</c> message or one item of a <c>batch</c>.</summary>
public sealed class RpcRequest
{
    [JsonPropertyName("id")]
    public JsonElement? Id { get; set; }

    [JsonPropertyName("command")]
    public string? Command { get; set; }

    [JsonPropertyName("params")]
    public JsonElement? Params { get; set; }

    [JsonPropertyName("timeoutMs")]
    public int? TimeoutMs { get; set; }

    [JsonPropertyName("includeLogs")]
    public bool IncludeLogs { get; set; } = true;

    [JsonPropertyName("select")]
    public List<string>? Select { get; set; }

    [JsonIgnore]
    public string? ItemId { get; set; }

    [JsonIgnore]
    public bool Silent { get; set; }

    /// <summary>Set for a batch: the items run back to back on the main thread as one queued unit.</summary>
    [JsonIgnore]
    public List<RpcRequest>? BatchItems { get; set; }

    [JsonIgnore]
    public bool StopOnError { get; set; } = true;

    [JsonIgnore]
    public string? BatchReturnMode { get; set; }
}

public sealed class RpcError
{
    [JsonPropertyName("code")]
    public string Code { get; set; } = "ERROR";

    [JsonPropertyName("message")]
    public string Message { get; set; } = "";

    [JsonPropertyName("stackTrace")]
    public string? StackTrace { get; set; }
}

public sealed class RpcResponse
{
    [JsonPropertyName("type")]
    public string Type { get; set; } = "rpcResult";

    [JsonPropertyName("id")]
    public JsonElement? Id { get; set; }

    [JsonPropertyName("ok")]
    public bool Ok { get; set; }

    [JsonPropertyName("result")]
    public object? Result { get; set; }

    [JsonPropertyName("error")]
    public RpcError? Error { get; set; }

    [JsonPropertyName("logs")]
    public List<CapturedLogEntry>? Logs { get; set; }

    [JsonPropertyName("durationMs")]
    public double DurationMs { get; set; }

    [JsonPropertyName("ticksGame")]
    public int? TicksGame { get; set; }
}

/// <summary>Per-item result inside a <c>batchResult</c>.</summary>
public sealed class BatchItemResult
{
    [JsonPropertyName("command")]
    public string? Command { get; set; }

    [JsonPropertyName("ok")]
    public bool Ok { get; set; }

    [JsonPropertyName("result")]
    public object? Result { get; set; }

    [JsonPropertyName("error")]
    public RpcError? Error { get; set; }

    [JsonPropertyName("skipped")]
    public bool Skipped { get; set; }
}

public sealed class CapturedLogEntry
{
    [JsonPropertyName("seq")]
    public long Seq { get; set; }

    [JsonPropertyName("timestamp")]
    public DateTimeOffset Timestamp { get; set; }

    [JsonPropertyName("level")]
    public string Level { get; set; } = "Message";

    /// <summary>"startup" while the game loads mods and defs, "play" after the main menu is up.</summary>
    [JsonPropertyName("phase")]
    public string Phase { get; set; } = "play";

    [JsonPropertyName("message")]
    public string Message { get; set; } = "";

    [JsonPropertyName("stackTrace")]
    public string? StackTrace { get; set; }
}

public sealed record HealthSnapshot
{
    [JsonPropertyName("status")]
    public string Status { get; init; } = "ok";

    [JsonPropertyName("protocolVersion")]
    public int ProtocolVersion { get; init; } = BridgeInfo.ProtocolVersion;

    [JsonPropertyName("bridgeVersion")]
    public string BridgeVersion { get; init; } = BridgeInfo.AssemblyVersion;

    [JsonPropertyName("port")]
    public int Port { get; init; }

    [JsonPropertyName("pid")]
    public int Pid { get; init; }

    [JsonPropertyName("scene")]
    public string Scene { get; init; } = "Unknown";

    [JsonPropertyName("programState")]
    public string ProgramState { get; init; } = "Unknown";

    [JsonPropertyName("inLongEvent")]
    public bool InLongEvent { get; init; }

    [JsonPropertyName("ticksGame")]
    public int? TicksGame { get; init; }

    [JsonPropertyName("paused")]
    public bool? Paused { get; init; }

    [JsonPropertyName("mapCount")]
    public int MapCount { get; init; }

    [JsonPropertyName("latestLogSeq")]
    public long LatestLogSeq { get; init; }

    [JsonPropertyName("clients")]
    public int Clients { get; init; }

    /// <summary>The fields whose change triggers a <c>state</c> event (excludes ticks and log seq).</summary>
    public bool SameStateAs(HealthSnapshot other) =>
        Scene == other.Scene && ProgramState == other.ProgramState && InLongEvent == other.InLongEvent
        && Paused == other.Paused && MapCount == other.MapCount;
}

public static class BridgeJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
        ReferenceHandler = ReferenceHandler.IgnoreCycles
    };

    /// <summary>Round-trips any command result into a JsonElement (for stepUntil predicates, diffs, tests).</summary>
    public static JsonElement ToElement(object? value) =>
        JsonSerializer.SerializeToElement(value, Options);
}
