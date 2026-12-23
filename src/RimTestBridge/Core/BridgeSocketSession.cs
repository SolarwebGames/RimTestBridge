using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SolarWeb.RimTestBridge.Core;

/// <summary>
/// One WebSocket client. A receive loop parses messages and dispatches them; a single send loop owns
/// the socket's write side. Responses are never dropped; events go through a bounded queue that drops
/// its oldest entries (and reports how many) when the client falls behind, so the game never blocks.
/// </summary>
internal sealed class BridgeSocketSession : IBridgeEventSink, IDisposable
{
    public const int MaxMessageBytes = 32 * 1024 * 1024;
    public const int EventQueueCapacity = 4096;

    private sealed class Subscription
    {
        public SubscriptionOptions Options { get; set; } = new();
        public int LastTickSent = int.MinValue;
        public long LastFrameMs = long.MinValue;
    }

    private readonly BridgeServer server;
    private readonly WebSocket socket;
    private readonly CancellationTokenSource cts;
    private readonly ConcurrentQueue<string> responses = new();
    private readonly ConcurrentQueue<string> events = new();
    private readonly SemaphoreSlim signal = new(0);
    private readonly ConcurrentDictionary<string, Subscription> subscriptions = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> pending = new();
    private readonly System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();
    private int eventCount;
    private long dropped;
    private int disposed;

    public BridgeSocketSession(BridgeServer server, WebSocket socket, CancellationToken serverToken)
    {
        this.server = server;
        this.socket = socket;
        cts = CancellationTokenSource.CreateLinkedTokenSource(serverToken);
    }

    public async Task RunAsync()
    {
        var sendTask = Task.Run(SendLoopAsync);
        try
        {
            await ReceiveLoopAsync().ConfigureAwait(false);
        }
        finally
        {
            try { cts.Cancel(); } catch { }
            signal.Release();
            try { await sendTask.ConfigureAwait(false); } catch { }
        }
    }

    public void CloseGoingAway()
    {
        try
        {
            if (socket.State == WebSocketState.Open)
                socket.CloseOutputAsync(WebSocketCloseStatus.EndpointUnavailable, "RimTestBridge stopping", CancellationToken.None)
                    .Wait(TimeSpan.FromMilliseconds(500));
        }
        catch { }
        try { cts.Cancel(); } catch { }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) == 1) return;
        foreach (var p in pending.Values) { try { p.Cancel(); } catch { } }
        pending.Clear();
        try { cts.Cancel(); } catch { }
        try { socket.Dispose(); } catch { }
    }

    // ---- receive ---------------------------------------------------------------------------------

    private async Task ReceiveLoopAsync()
    {
        var buffer = new byte[64 * 1024];
        using var message = new MemoryStream();
        while (!cts.IsCancellationRequested && socket.State == WebSocketState.Open)
        {
            message.SetLength(0);
            WebSocketReceiveResult result;
            do
            {
                result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), cts.Token).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    try { await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None).ConfigureAwait(false); } catch { }
                    return;
                }
                message.Write(buffer, 0, result.Count);
                if (message.Length > MaxMessageBytes)
                {
                    await socket.CloseOutputAsync(WebSocketCloseStatus.MessageTooBig, $"message exceeds {MaxMessageBytes} bytes", CancellationToken.None).ConfigureAwait(false);
                    return;
                }
            }
            while (!result.EndOfMessage);

            if (result.MessageType != WebSocketMessageType.Text)
            {
                SendError(null, "BINARY_NOT_SUPPORTED", "Send JSON text frames.");
                continue;
            }

            string text = Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
            HandleMessage(text);
        }
    }

    internal void HandleMessage(string text)
    {
        JsonElement root;
        try
        {
            using var doc = JsonDocument.Parse(text);
            root = doc.RootElement.Clone();
        }
        catch (JsonException ex)
        {
            SendError(null, "INVALID_JSON", ex.Message);
            return;
        }

        if (root.ValueKind != JsonValueKind.Object)
        {
            SendError(null, "INVALID_MESSAGE", "Each message must be a JSON object.");
            return;
        }

        JsonElement? id = root.TryGetProperty("id", out var idEl) ? idEl : null;
        string type = root.TryGetProperty("type", out var typeEl) && typeEl.ValueKind == JsonValueKind.String
            ? typeEl.GetString()!
            : (root.TryGetProperty("command", out _) ? "rpc" : "");

        try
        {
            switch (type)
            {
                case "rpc": HandleRpc(root, id); break;
                case "batch": HandleBatch(root, id); break;
                case "subscribe": HandleSubscribe(root, id, subscribe: true); break;
                case "unsubscribe": HandleSubscribe(root, id, subscribe: false); break;
                case "cancel": HandleCancel(root, id); break;
                case "hello": SendResponse(id, Hello()); break;
                case "ping": SendRaw(JsonSerializer.Serialize(new { type = "pong", id }, BridgeJson.Options)); break;
                default: SendError(id, "UNKNOWN_TYPE", $"Unknown message type '{type}'. Expected rpc, batch, subscribe, unsubscribe, cancel, hello or ping."); break;
            }
        }
        catch (BridgeCommandException ex)
        {
            SendError(id, ex.Code, ex.Message);
        }
        catch (Exception ex)
        {
            SendError(id, "SERVER_ERROR", ex.Message);
        }
    }

    private object Hello()
    {
        var health = server.Health();
        return new
        {
            protocolVersion = BridgeInfo.ProtocolVersion,
            bridgeVersion = BridgeInfo.AssemblyVersion,
            pid = health.Pid,
            commandCount = server.Registry.ListAll().Count,
            topics = BridgeEventHub.BuiltInTopics,
            health,
            extras = server.HelloExtras?.Invoke()
        };
    }

    private static RpcRequest ParseRequest(JsonElement el, JsonElement? id)
    {
        var req = new RpcRequest { Id = id };
        if (el.TryGetProperty("command", out var c) && c.ValueKind == JsonValueKind.String) req.Command = c.GetString();
        if (el.TryGetProperty("params", out var p) && p.ValueKind != JsonValueKind.Null) req.Params = p;
        if (el.TryGetProperty("timeoutMs", out var t) && t.ValueKind == JsonValueKind.Number && t.TryGetInt32(out int ti)) req.TimeoutMs = ti;
        if (el.TryGetProperty("includeLogs", out var l) && (l.ValueKind == JsonValueKind.True || l.ValueKind == JsonValueKind.False)) req.IncludeLogs = l.GetBoolean();
        if (el.TryGetProperty("id", out var itemId) && itemId.ValueKind == JsonValueKind.String) req.ItemId = itemId.GetString();
        if (el.TryGetProperty("silent", out var s) && s.ValueKind == JsonValueKind.True) req.Silent = true;
        if (el.TryGetProperty("select", out var sel))
        {
            if (sel.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(sel.GetString()))
                req.Select = new List<string> { sel.GetString()! };
            else if (sel.ValueKind == JsonValueKind.Array)
                req.Select = sel.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(x.GetString())).Select(x => x.GetString()!).ToList();
        }
        return req;
    }

    private void HandleRpc(JsonElement root, JsonElement? id)
    {
        var req = ParseRequest(root, id);

        // Connection-level commands answer on the socket thread, so they work while the game is loading.
        switch (req.Command?.ToLowerInvariant())
        {
            case "bridge.health":
                SendResponse(id, server.Health());
                return;
            case "bridge.hello":
                SendResponse(id, Hello());
                return;
            case "bridge.commands":
                string? filter = req.Params is { ValueKind: JsonValueKind.Object } pr && pr.TryGetProperty("filter", out var f) && f.ValueKind == JsonValueKind.String ? f.GetString() : null;
                string? detail = req.Params is { ValueKind: JsonValueKind.Object } pr2 && pr2.TryGetProperty("detail", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null;
                SendResponse(id, server.Registry.Describe(filter, detail));
                return;
        }

        Dispatch(req);
    }

    private void HandleBatch(JsonElement root, JsonElement? id)
    {
        if (!root.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
            throw new BridgeCommandException("INVALID_MESSAGE", "batch requires an 'items' array of {command, params}.");

        var req = new RpcRequest
        {
            Id = id,
            BatchItems = items.EnumerateArray().Select(i => ParseRequest(i, null)).ToList(),
            StopOnError = !root.TryGetProperty("stopOnError", out var s) || s.ValueKind != JsonValueKind.False,
            IncludeLogs = root.TryGetProperty("includeLogs", out var l) && l.ValueKind == JsonValueKind.True,
            TimeoutMs = root.TryGetProperty("timeoutMs", out var t) && t.TryGetInt32(out int ti) ? ti : null,
            BatchReturnMode = root.TryGetProperty("return", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() : null
        };
        Dispatch(req);
    }

    private void Dispatch(RpcRequest req)
    {
        string key = req.Id?.GetRawText() ?? Guid.NewGuid().ToString("N");
        var requestCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
        if (!pending.TryAdd(key, requestCts))
        {
            requestCts.Dispose();
            throw new BridgeCommandException("DUPLICATE_ID", $"A request with id {key} is already in flight.");
        }

        var task = server.Dispatcher.EnqueueAsync(req, requestCts.Token);
        task.ContinueWith(t =>
        {
            pending.TryRemove(key, out _);
            requestCts.Dispose();
            if (t.Status == TaskStatus.RanToCompletion)
            {
                SendRaw(JsonSerializer.Serialize(t.Result, BridgeJson.Options));
            }
            else if (!cts.IsCancellationRequested)
            {
                SendRaw(JsonSerializer.Serialize(new RpcResponse
                {
                    Type = req.BatchItems != null ? "batchResult" : "rpcResult",
                    Id = req.Id,
                    Ok = false,
                    Error = new RpcError { Code = "CANCELLED", Message = "The request was cancelled." }
                }, BridgeJson.Options));
            }
        }, TaskScheduler.Default);
    }

    private void HandleCancel(JsonElement root, JsonElement? id)
    {
        JsonElement? target = root.TryGetProperty("target", out var t) ? t : id;
        if (target == null) throw new BridgeCommandException("INVALID_MESSAGE", "cancel requires 'target' (the id of the request to cancel).");
        bool found = pending.TryGetValue(target.Value.GetRawText(), out var requestCts);
        if (found) { try { requestCts!.Cancel(); } catch { } }
        if (root.TryGetProperty("target", out _))
            SendResponse(id, new { cancelled = found });
    }

    private void HandleSubscribe(JsonElement root, JsonElement? id, bool subscribe)
    {
        var topics = new List<string>();
        if (root.TryGetProperty("topics", out var tEl))
        {
            if (tEl.ValueKind == JsonValueKind.Array)
                topics.AddRange(tEl.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!));
            else if (tEl.ValueKind == JsonValueKind.String)
                topics.AddRange(tEl.GetString()!.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        }

        if (subscribe)
        {
            if (topics.Count == 0) throw new BridgeCommandException("INVALID_MESSAGE", "subscribe requires 'topics'.");
            var options = new SubscriptionOptions();
            if (root.TryGetProperty("logLevel", out var ll) && ll.ValueKind == JsonValueKind.String) options.LogLevel = ll.GetString();
            if (root.TryGetProperty("tickInterval", out var ti) && ti.TryGetInt32(out int tick)) options.TickInterval = Math.Max(1, tick);
            if (root.TryGetProperty("frameFps", out var ff) && ff.TryGetSingle(out float fps)) options.FrameFps = Math.Clamp(fps, 0.05f, 30f);
            if (root.TryGetProperty("frameScale", out var fs) && fs.TryGetSingle(out float scale)) options.FrameScale = Math.Clamp(scale, 0.1f, 1f);
            foreach (var topic in topics)
                subscriptions[topic] = new Subscription { Options = options };
        }
        else
        {
            if (topics.Count == 0) subscriptions.Clear();
            foreach (var topic in topics) subscriptions.TryRemove(topic, out _);
        }

        SendResponse(id, new { topics = subscriptions.Keys.OrderBy(k => k).ToList() }, subscribe ? "subscribed" : "unsubscribed");
    }

    // ---- events ----------------------------------------------------------------------------------

    public bool IsSubscribed(string topic) => subscriptions.ContainsKey(topic) || subscriptions.ContainsKey("*");

    public float RequestedFrameFps =>
        subscriptions.TryGetValue(BridgeEventHub.TopicFrame, out var s) ? s.Options.FrameFps : 0f;

    public void Offer(BridgeEvent evt, Lazy<string> json)
    {
        if (!subscriptions.TryGetValue(evt.Topic, out var sub) && !subscriptions.TryGetValue("*", out sub))
            return;

        switch (evt.Topic)
        {
            case BridgeEventHub.TopicLogs:
                if (SubscriptionOptions.LevelRank(evt.Level) < SubscriptionOptions.LevelRank(sub.Options.LogLevel)) return;
                break;
            case BridgeEventHub.TopicTick:
                int tick = evt.TicksGame ?? 0;
                if (tick < sub.LastTickSent) sub.LastTickSent = int.MinValue; // new game / load
                if (sub.LastTickSent != int.MinValue && tick - sub.LastTickSent < sub.Options.TickInterval) return;
                sub.LastTickSent = tick;
                break;
            case BridgeEventHub.TopicFrame:
                long now = clock.ElapsedMilliseconds;
                long minGap = (long)(1000f / Math.Max(0.05f, sub.Options.FrameFps));
                if (sub.LastFrameMs != long.MinValue && now - sub.LastFrameMs < minGap) return;
                sub.LastFrameMs = now;
                break;
        }

        events.Enqueue(json.Value);
        if (Interlocked.Increment(ref eventCount) > EventQueueCapacity)
        {
            if (events.TryDequeue(out _))
            {
                Interlocked.Decrement(ref eventCount);
                Interlocked.Increment(ref dropped);
            }
        }
        signal.Release();
    }

    // ---- send ------------------------------------------------------------------------------------

    private void SendResponse(JsonElement? id, object? result, string type = "rpcResult") =>
        SendRaw(JsonSerializer.Serialize(new RpcResponse { Type = type, Id = id, Ok = true, Result = result }, BridgeJson.Options));

    private void SendError(JsonElement? id, string code, string message) =>
        SendRaw(JsonSerializer.Serialize(new { type = "error", id, ok = false, error = new RpcError { Code = code, Message = message } }, BridgeJson.Options));

    private void SendRaw(string json)
    {
        if (cts.IsCancellationRequested) return;
        responses.Enqueue(json);
        try { signal.Release(); } catch (ObjectDisposedException) { }
    }

    private async Task SendLoopAsync()
    {
        try
        {
            while (!cts.IsCancellationRequested)
            {
                await signal.WaitAsync(cts.Token).ConfigureAwait(false);
                // Responses first: a flood of events must never delay an RPC result.
                while (responses.TryDequeue(out var r))
                    await SendTextAsync(r).ConfigureAwait(false);

                long lost = Interlocked.Exchange(ref dropped, 0);
                if (lost > 0)
                    await SendTextAsync(JsonSerializer.Serialize(new { type = "dropped", count = lost }, BridgeJson.Options)).ConfigureAwait(false);

                while (events.TryDequeue(out var e))
                {
                    Interlocked.Decrement(ref eventCount);
                    await SendTextAsync(e).ConfigureAwait(false);
                    if (!responses.IsEmpty) break; // let pending responses jump ahead
                }
                if (!responses.IsEmpty || !events.IsEmpty) signal.Release();
            }
        }
        catch (OperationCanceledException) { }
        catch (WebSocketException) { }
        catch (ObjectDisposedException) { }
    }

    private Task SendTextAsync(string text)
    {
        if (socket.State != WebSocketState.Open) return Task.CompletedTask;
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        return socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, cts.Token);
    }
}
