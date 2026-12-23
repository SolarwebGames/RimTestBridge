using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SolarWeb.RimTestBridge.Client;

/// <summary>A watched game event (see RimBridgeClient.ConfigureWatchAsync) halted stepping.</summary>
public sealed class RimBridgeWatchException : Exception
{
    public string Kind { get; }
    public int Tick { get; }

    public RimBridgeWatchException(string kind, int tick, string message)
        : base($"[watch:{kind}] tick {tick} (day {tick / 60000.0:F2}): {message}")
    {
        Kind = kind;
        Tick = tick;
    }
}

public sealed class RimBridgeException : Exception
{
    public string Code { get; }
    public string? RemoteStackTrace { get; }

    public RimBridgeException(string code, string message, string? remoteStackTrace = null)
        : base($"[{code}] {message}")
    {
        Code = code;
        RemoteStackTrace = remoteStackTrace;
    }
}

public sealed class BridgeHealth
{
    [JsonPropertyName("status")] public string Status { get; set; } = "";
    [JsonPropertyName("protocolVersion")] public int ProtocolVersion { get; set; }
    [JsonPropertyName("bridgeVersion")] public string BridgeVersion { get; set; } = "";
    [JsonPropertyName("port")] public int Port { get; set; }
    [JsonPropertyName("pid")] public int Pid { get; set; }
    [JsonPropertyName("scene")] public string Scene { get; set; } = "";
    [JsonPropertyName("programState")] public string ProgramState { get; set; } = "";
    [JsonPropertyName("inLongEvent")] public bool InLongEvent { get; set; }
    [JsonPropertyName("ticksGame")] public int? TicksGame { get; set; }
    [JsonPropertyName("paused")] public bool? Paused { get; set; }
    [JsonPropertyName("mapCount")] public int MapCount { get; set; }
    [JsonPropertyName("latestLogSeq")] public long LatestLogSeq { get; set; }
    [JsonPropertyName("clients")] public int Clients { get; set; }
}

public sealed class BridgeLogEntry
{
    [JsonPropertyName("seq")] public long Seq { get; set; }
    [JsonPropertyName("timestamp")] public DateTimeOffset Timestamp { get; set; }
    [JsonPropertyName("level")] public string Level { get; set; } = "";
    [JsonPropertyName("message")] public string Message { get; set; } = "";
    [JsonPropertyName("stackTrace")] public string? StackTrace { get; set; }
}

public sealed class BridgeRpcError
{
    [JsonPropertyName("code")] public string Code { get; set; } = "";
    [JsonPropertyName("message")] public string Message { get; set; } = "";
    [JsonPropertyName("stackTrace")] public string? StackTrace { get; set; }
}

public sealed class BridgeRpcEnvelope
{
    [JsonPropertyName("type")] public string? Type { get; set; }
    [JsonPropertyName("id")] public JsonElement? Id { get; set; }
    [JsonPropertyName("ok")] public bool Ok { get; set; }
    [JsonPropertyName("result")] public JsonElement? Result { get; set; }
    [JsonPropertyName("error")] public BridgeRpcError? Error { get; set; }
    [JsonPropertyName("logs")] public List<BridgeLogEntry>? Logs { get; set; }
    [JsonPropertyName("durationMs")] public double DurationMs { get; set; }
    [JsonPropertyName("ticksGame")] public int? TicksGame { get; set; }
}

/// <summary>An event pushed by the bridge for a subscribed topic.</summary>
public sealed class BridgeEvent
{
    [JsonPropertyName("topic")] public string Topic { get; set; } = "";
    [JsonPropertyName("seq")] public long Seq { get; set; }
    [JsonPropertyName("ticksGame")] public int? TicksGame { get; set; }
    [JsonPropertyName("data")] public JsonElement Data { get; set; }

    public override string ToString() => $"[{Topic} #{Seq} t={TicksGame}] {Data.GetRawText()}";
}

/// <summary>One command in a batch.</summary>
public sealed record BridgeBatchItem(string Command, object? Params = null, string? Id = null, bool Silent = false, IReadOnlyList<string>? Select = null);

public sealed class BridgeBatchItemResult
{
    [JsonPropertyName("command")] public string? Command { get; set; }
    [JsonPropertyName("ok")] public bool Ok { get; set; }
    [JsonPropertyName("result")] public JsonElement? Result { get; set; }
    [JsonPropertyName("error")] public BridgeRpcError? Error { get; set; }
    [JsonPropertyName("skipped")] public bool Skipped { get; set; }
}

public sealed class BridgeBatchResult
{
    [JsonPropertyName("count")] public int Count { get; set; }
    [JsonPropertyName("okCount")] public int OkCount { get; set; }
    [JsonPropertyName("failed")] public bool Failed { get; set; }
    [JsonPropertyName("ids")] public Dictionary<string, JsonElement>? Ids { get; set; }
    [JsonPropertyName("last")] public JsonElement? Last { get; set; }
    [JsonPropertyName("named")] public Dictionary<string, JsonElement>? Named { get; set; }
    [JsonPropertyName("error")] public BridgeRpcError? Error { get; set; }
    [JsonPropertyName("results")] public List<BridgeBatchItemResult> Results { get; set; } = new();
}

/// <summary>Options for <see cref="RimBridgeClient.SubscribeAsync"/>.</summary>
public sealed class SubscribeOptions
{
    /// <summary>logs: minimum level (Message, Warning, Error).</summary>
    public string? LogLevel { get; set; }

    /// <summary>tick: game ticks between tick events (default 60).</summary>
    public int? TickInterval { get; set; }

    /// <summary>frame: frames per second (capped by the bridge setting).</summary>
    public float? FrameFps { get; set; }
}

/// <summary>Result of one in-game test (tests.run).</summary>
public sealed class InGameTestResult
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("category")] public string? Category { get; set; }
    [JsonPropertyName("outcome")] public string Outcome { get; set; } = "";
    [JsonPropertyName("message")] public string? Message { get; set; }
    [JsonPropertyName("stackTrace")] public string? StackTrace { get; set; }
    [JsonPropertyName("durationMs")] public double DurationMs { get; set; }
    [JsonPropertyName("ticks")] public int Ticks { get; set; }
    [JsonPropertyName("log")] public List<string>? Log { get; set; }
    [JsonPropertyName("errors")] public List<string>? Errors { get; set; }
    /// <summary>Path of the screenshot taken when the test failed (in the game's data folder).</summary>
    [JsonPropertyName("screenshot")] public string? Screenshot { get; set; }

    public bool Passed => Outcome == "Passed";
}
