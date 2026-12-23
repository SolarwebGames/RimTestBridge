using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;

namespace SolarWeb.RimTestBridge.Core;

/// <summary>An event pushed to subscribed WebSocket clients.</summary>
public sealed class BridgeEvent
{
    [JsonPropertyName("type")] public string Type => "event";
    [JsonPropertyName("topic")] public string Topic { get; init; } = "";
    [JsonPropertyName("seq")] public long Seq { get; init; }
    [JsonPropertyName("ticksGame")] public int? TicksGame { get; init; }
    [JsonPropertyName("data")] public object? Data { get; init; }

    /// <summary>For <c>logs</c>: "Message" / "Warning" / "Error" (used by the per-subscriber level filter).</summary>
    [JsonIgnore] public string? Level { get; init; }
}

/// <summary>Options a client passes with <c>subscribe</c>; they apply to the topics in that message.</summary>
public sealed class SubscriptionOptions
{
    /// <summary>logs: minimum level ("Message", "Warning", "Error").</summary>
    public string? LogLevel { get; set; }

    /// <summary>tick: send at most one tick event per this many game ticks (default 60).</summary>
    public int TickInterval { get; set; } = 60;

    /// <summary>frame: requested frames per second (capped by the bridge setting).</summary>
    public float FrameFps { get; set; } = 1f;

    /// <summary>frame: reserved for downscaling; frames are currently sent at full resolution.</summary>
    public float FrameScale { get; set; } = 1f;

    internal static int LevelRank(string? level) => level?.ToLowerInvariant() switch
    {
        "error" => 2,
        "warning" => 1,
        _ => 0
    };
}

/// <summary>A consumer of events (one per WebSocket session).</summary>
public interface IBridgeEventSink
{
    /// <summary>True if this sink currently has a subscription that could accept <paramref name="topic"/>.</summary>
    bool IsSubscribed(string topic);

    /// <summary>Offers an event. The sink filters (level, throttling) and must never block.</summary>
    void Offer(BridgeEvent evt, Lazy<string> json);

    /// <summary>frame: the highest fps any of this sink's frame subscriptions asked for, or 0.</summary>
    float RequestedFrameFps { get; }
}

/// <summary>
/// Fans events out to WebSocket sessions by topic. Publishing never blocks: each session has a
/// bounded queue that drops its oldest events when a client falls behind.
/// </summary>
public sealed class BridgeEventHub
{
    public const string TopicLogs = "logs";
    public const string TopicWatch = "watch";
    public const string TopicState = "state";
    public const string TopicTick = "tick";
    public const string TopicTests = "tests";
    public const string TopicFrame = "frame";
    public const string TopicSample = "sample";

    public static readonly IReadOnlyList<string> BuiltInTopics = new[] { TopicLogs, TopicWatch, TopicState, TopicTick, TopicTests, TopicFrame, TopicSample };

    private readonly ConcurrentDictionary<IBridgeEventSink, byte> sinks = new();
    private long seq;
    private int currentTick = -1;

    /// <summary>Game tick stamped on events; updated each frame by the bootstrap (-1 = not playing).</summary>
    public int? CurrentTick
    {
        get { int t = Volatile.Read(ref currentTick); return t < 0 ? null : t; }
        set => Volatile.Write(ref currentTick, value ?? -1);
    }

    public int SinkCount => sinks.Count;

    public void Add(IBridgeEventSink sink) => sinks.TryAdd(sink, 0);
    public void Remove(IBridgeEventSink sink) => sinks.TryRemove(sink, out _);

    public bool HasSubscribers(string topic)
    {
        foreach (var s in sinks.Keys)
            if (s.IsSubscribed(topic)) return true;
        return false;
    }

    public float MaxRequestedFrameFps => sinks.Keys.Select(s => s.RequestedFrameFps).DefaultIfEmpty(0f).Max();

    public void Publish(string topic, object? data, string? level = null, int? ticksGame = null)
    {
        if (sinks.IsEmpty) return;
        BridgeEvent? evt = null;
        Lazy<string>? json = null;
        foreach (var sink in sinks.Keys)
        {
            if (!sink.IsSubscribed(topic)) continue;
            if (evt == null)
            {
                evt = new BridgeEvent
                {
                    Topic = topic,
                    Seq = Interlocked.Increment(ref seq),
                    TicksGame = ticksGame ?? CurrentTick,
                    Data = data,
                    Level = level
                };
                var captured = evt;
                json = new Lazy<string>(() => JsonSerializer.Serialize(captured, BridgeJson.Options), LazyThreadSafetyMode.ExecutionAndPublication);
            }
            try { sink.Offer(evt, json!); } catch { /* a broken sink must never break the publisher */ }
        }
    }
}

/// <summary>
/// Public entry point for any mod to push its own events to subscribed clients, e.g.
/// <c>BridgeEvents.Publish("mymod.reactor", new { temp })</c>. Cheap when nobody is subscribed.
/// </summary>
public static class BridgeEvents
{
    internal static BridgeEventHub? Hub { get; set; }

    public static bool HasSubscribers(string topic) => Hub?.HasSubscribers(topic) == true;

    public static void Publish(string topic, object? payload)
    {
        if (string.IsNullOrWhiteSpace(topic)) return;
        Hub?.Publish(topic, payload);
    }
}
