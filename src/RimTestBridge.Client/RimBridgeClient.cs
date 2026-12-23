using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace SolarWeb.RimTestBridge.Client;

/// <summary>
/// WebSocket client for RimTestBridge. Connects lazily on first use and reconnects automatically
/// (after a game restart or load), re-applying event subscriptions. Thread-safe: many requests can
/// be in flight at once. Token: the constructor argument, else the RIMBRIDGE_TOKEN environment variable.
/// </summary>
public sealed class RimBridgeClient : IDisposable, IAsyncDisposable
{
    public const int SupportedProtocolMajor = 3;

    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly SemaphoreSlim connectGate = new(1, 1);
    private readonly SemaphoreSlim sendGate = new(1, 1);
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> pending = new();
    private readonly ConcurrentDictionary<string, SubscribeOptions> subscriptions = new(StringComparer.OrdinalIgnoreCase);
    private readonly Channel<BridgeEvent> eventChannel = Channel.CreateBounded<BridgeEvent>(
        new BoundedChannelOptions(20_000) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = false });
    private ClientWebSocket? socket;
    private CancellationTokenSource? receiveCts;
    private long nextId;
    private bool disposed;

    public Uri BaseUri { get; }
    public string? Token { get; }

    /// <summary>Extra time allowed beyond a command's own timeoutMs before the client gives up.</summary>
    public TimeSpan ResponseGrace { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>Raised on the receive thread for every event (in addition to <see cref="ReadEventsAsync"/>).</summary>
    public event Action<BridgeEvent>? EventReceived;

    /// <summary>Events dropped by the server because this client fell behind.</summary>
    public long DroppedEvents { get; private set; }

    /// <summary>The bridge's <c>hello</c> reply from the latest connection.</summary>
    public JsonElement? Hello { get; private set; }

    public bool IsConnected => socket?.State == WebSocketState.Open;

    public RimBridgeClient(int port = 8765, string? token = null)
        : this(new Uri($"ws://127.0.0.1:{port}/"), token)
    {
    }

    public RimBridgeClient(Uri baseUri, string? token = null)
    {
        if (baseUri.Scheme is "http" or "https")
            baseUri = new UriBuilder(baseUri) { Scheme = baseUri.Scheme == "https" ? "wss" : "ws" }.Uri;
        BaseUri = baseUri;
        Token = token ?? Environment.GetEnvironmentVariable("RIMBRIDGE_TOKEN");
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        try { receiveCts?.Cancel(); } catch { }
        try { socket?.Abort(); } catch { }
        socket?.Dispose();
        FailPending(new ObjectDisposedException(nameof(RimBridgeClient)));
        eventChannel.Writer.TryComplete();
    }

    public async ValueTask DisposeAsync()
    {
        if (disposed) return;
        if (socket?.State == WebSocketState.Open)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", cts.Token).ConfigureAwait(false);
            }
            catch { }
        }
        Dispose();
    }

    // ---- connection --------------------------------------------------------------------------------

    /// <summary>Connects (if not already connected), performs the hello handshake and restores subscriptions.</summary>
    public async Task ConnectAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (IsConnected) return;
        await connectGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (IsConnected) return;
            socket?.Dispose();
            var ws = new ClientWebSocket();
            ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(15);
            if (!string.IsNullOrEmpty(Token)) ws.Options.SetRequestHeader("Authorization", "Bearer " + Token);
            try
            {
                await ws.ConnectAsync(BaseUri, ct).ConfigureAwait(false);
            }
            catch (WebSocketException ex)
            {
                ws.Dispose();
                throw new RimBridgeException("CONNECT_FAILED",
                    $"Could not connect to RimTestBridge at {BaseUri}: {ex.Message}. Is RimWorld running with the RimTestBridge mod enabled and the bridge on (-testbridge or mod settings)?");
            }
            socket = ws;
            receiveCts = new CancellationTokenSource();
            _ = Task.Run(() => ReceiveLoopAsync(ws, receiveCts.Token));

            var hello = await SendRequestAsync(new { type = "hello" }, TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
            if (hello.TryGetProperty("result", out var result))
            {
                Hello = result.Clone();
                int major = result.TryGetProperty("protocolVersion", out var pv) ? pv.GetInt32() : 0;
                if (major != SupportedProtocolMajor)
                    throw new RimBridgeException("PROTOCOL_MISMATCH", $"Bridge speaks protocol {major}; this client supports {SupportedProtocolMajor}. Update the client or the mod.");
            }

            if (!subscriptions.IsEmpty)
            {
                foreach (var group in subscriptions.GroupBy(kv => kv.Value))
                    await SendSubscribeAsync(group.Select(kv => kv.Key).ToArray(), group.Key, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            connectGate.Release();
        }
    }

    private async Task ReceiveLoopAsync(ClientWebSocket ws, CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];
        using var message = new MemoryStream();
        Exception? failure = null;
        try
        {
            while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                message.SetLength(0);
                WebSocketReceiveResult r;
                do
                {
                    r = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct).ConfigureAwait(false);
                    if (r.MessageType == WebSocketMessageType.Close) return;
                    message.Write(buffer, 0, r.Count);
                } while (!r.EndOfMessage);
                Dispatch(message.GetBuffer().AsMemory(0, (int)message.Length));
            }
        }
        catch (Exception ex) { failure = ex; }
        finally
        {
            FailPending(new RimBridgeException("DISCONNECTED", $"Connection to {BaseUri} closed{(failure != null ? ": " + failure.Message : "")}."));
            if (!disposed && !ct.IsCancellationRequested && AutoReconnectSubscriptions && !subscriptions.IsEmpty)
            {
                PublishLocal("connection", new { state = "disconnected", reason = failure?.Message });
                _ = Task.Run(ReconnectLoopAsync);
            }
        }
    }

    /// <summary>
    /// With active subscriptions, reconnect by itself after the game closes or restarts (default true),
    /// so a long-running event reader keeps receiving. Local <c>connection</c> events report the drop
    /// and the reconnect.
    /// </summary>
    public bool AutoReconnectSubscriptions { get; set; } = true;

    private int reconnecting;

    private async Task ReconnectLoopAsync()
    {
        if (Interlocked.Exchange(ref reconnecting, 1) == 1) return;
        try
        {
            while (!disposed && !subscriptions.IsEmpty && !IsConnected)
            {
                try
                {
                    await ConnectAsync().ConfigureAwait(false);
                    PublishLocal("connection", new { state = "reconnected" });
                    return;
                }
                catch (ObjectDisposedException) { return; }
                catch { await Task.Delay(1000).ConfigureAwait(false); }
            }
        }
        finally { Interlocked.Exchange(ref reconnecting, 0); }
    }

    private void PublishLocal(string topic, object data)
    {
        var evt = new BridgeEvent { Topic = topic, Seq = 0, Data = JsonSerializer.SerializeToElement(data) };
        eventChannel.Writer.TryWrite(evt);
        try { EventReceived?.Invoke(evt); } catch { }
    }

    private void Dispatch(ReadOnlyMemory<byte> utf8)
    {
        using var doc = JsonDocument.Parse(utf8);
        var root = doc.RootElement;
        string type = root.TryGetProperty("type", out var t) ? t.GetString() ?? "" : "";
        switch (type)
        {
            case "event":
                var evt = new BridgeEvent
                {
                    Topic = root.GetProperty("topic").GetString() ?? "",
                    Seq = root.TryGetProperty("seq", out var s) ? s.GetInt64() : 0,
                    TicksGame = root.TryGetProperty("ticksGame", out var tg) && tg.ValueKind == JsonValueKind.Number ? tg.GetInt32() : null,
                    Data = root.TryGetProperty("data", out var d) ? d.Clone() : default
                };
                eventChannel.Writer.TryWrite(evt);
                try { EventReceived?.Invoke(evt); } catch { }
                return;
            case "dropped":
                DroppedEvents += root.TryGetProperty("count", out var c) ? c.GetInt64() : 0;
                return;
        }

        if (root.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.Number && pending.TryRemove(idEl.GetInt64(), out var tcs))
            tcs.TrySetResult(root.Clone());
    }

    private void FailPending(Exception ex)
    {
        foreach (var key in pending.Keys.ToList())
            if (pending.TryRemove(key, out var tcs)) tcs.TrySetException(ex);
    }

    /// <summary>Sends a message carrying a fresh id and waits for the message with the same id.</summary>
    private async Task<JsonElement> SendRequestAsync(object messageWithoutId, TimeSpan timeout, CancellationToken ct)
    {
        long id = Interlocked.Increment(ref nextId);
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        pending[id] = tcs;

        var node = JsonSerializer.SerializeToNode(messageWithoutId, JsonOptions)!.AsObject();
        node["id"] = id;
        byte[] bytes = Encoding.UTF8.GetBytes(node.ToJsonString());

        try
        {
            await SendBytesAsync(bytes, ct).ConfigureAwait(false);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeout);
            using (timeoutCts.Token.Register(() => tcs.TrySetCanceled()))
            {
                try
                {
                    return await tcs.Task.ConfigureAwait(false);
                }
                catch (TaskCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new TimeoutException($"No response from RimTestBridge within {timeout.TotalSeconds:F0}s (request {id}).");
                }
                catch (TaskCanceledException) when (ct.IsCancellationRequested)
                {
                    // Tell the server to stop working on it; ignore failures.
                    try { await SendBytesAsync(Encoding.UTF8.GetBytes($"{{\"type\":\"cancel\",\"id\":{id}}}"), CancellationToken.None).ConfigureAwait(false); } catch { }
                    throw new OperationCanceledException(ct);
                }
            }
        }
        finally
        {
            pending.TryRemove(id, out _);
        }
    }

    private async Task SendBytesAsync(byte[] bytes, CancellationToken ct)
    {
        await sendGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var ws = socket ?? throw new RimBridgeException("DISCONNECTED", "Not connected.");
            await ws.SendAsync(bytes, WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
        }
        finally
        {
            sendGate.Release();
        }
    }

    // ---- health ------------------------------------------------------------------------------------

    public async Task<BridgeHealth?> TryGetHealthAsync(CancellationToken ct = default)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(5));
            await ConnectAsync(cts.Token).ConfigureAwait(false);
            var msg = await SendRequestAsync(new { type = "rpc", command = "bridge.health" }, TimeSpan.FromSeconds(5), cts.Token).ConfigureAwait(false);
            return msg.TryGetProperty("result", out var r) ? r.Deserialize<BridgeHealth>(JsonOptions) : null;
        }
        catch (RimBridgeException ex) when (ex.Code == "PROTOCOL_MISMATCH")
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    public async Task<BridgeHealth> WaitUntilReadyAsync(TimeSpan? timeout = null, CancellationToken ct = default)
    {
        TimeSpan maxWait = timeout ?? TimeSpan.FromSeconds(60);
        var deadline = DateTime.UtcNow + maxWait;

        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            var health = await TryGetHealthAsync(ct).ConfigureAwait(false);
            if (health != null && health.Status == "ok")
                return health;
            await Task.Delay(50, ct).ConfigureAwait(false);
        }

        throw new TimeoutException($"RimTestBridge at {BaseUri} did not become ready within {maxWait.TotalSeconds:F1}s. " +
                                   "Check that the RimTestBridge mod is enabled in the mod list and RimWorld was started with -testbridge.");
    }

    /// <summary>
    /// Waits until a game is fully loaded: ProgramState is Playing, a map exists and no long event
    /// (map generation, loading) is running. Use after launching with -quicktest or loading a save.
    /// </summary>
    public async Task<BridgeHealth> WaitUntilPlayingAsync(TimeSpan? timeout = null, CancellationToken ct = default)
    {
        TimeSpan maxWait = timeout ?? TimeSpan.FromMinutes(5);
        var deadline = DateTime.UtcNow + maxWait;
        BridgeHealth? last = null;
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            last = await TryGetHealthAsync(ct).ConfigureAwait(false) ?? last;
            if (last is { Status: "ok", ProgramState: "Playing", InLongEvent: false, MapCount: > 0 })
                return last;
            await Task.Delay(50, ct).ConfigureAwait(false);
        }
        string detail = "";
        if (last?.InLongEvent == true)
        {
            // Say what the game is stuck on; best effort, since a wedged game may not answer.
            try { detail = $" Long events: {(await InvokeAsync("sys.longEvents", timeoutMs: 10_000, ct: ct).ConfigureAwait(false)).GetRawText()}"; }
            catch (Exception ex) when (ex is not OperationCanceledException) { detail = $" (sys.longEvents failed: {ex.Message})"; }
        }
        throw new TimeoutException($"The game did not reach Playing within {maxWait.TotalSeconds:F0}s (last state: {last?.ProgramState ?? "unreachable"}, long event: {last?.InLongEvent}).{detail}");
    }

    // ---- RPC ---------------------------------------------------------------------------------------

    public async Task<BridgeRpcEnvelope> InvokeRawAsync(
        string command,
        object? parameters = null,
        int? timeoutMs = null,
        bool includeLogs = true,
        CancellationToken ct = default,
        IReadOnlyList<string>? select = null)
    {
        await ConnectAsync(ct).ConfigureAwait(false);
        var timeout = TimeSpan.FromMilliseconds(timeoutMs ?? 30_000) + ResponseGrace;
        var msg = await SendRequestAsync(new { type = "rpc", command, @params = parameters, timeoutMs, includeLogs, select }, timeout, ct).ConfigureAwait(false);

        var envelope = msg.Deserialize<BridgeRpcEnvelope>(JsonOptions)
            ?? throw new RimBridgeException("INVALID_RESPONSE", $"Failed to parse bridge response: {msg.GetRawText()}");

        if (!envelope.Ok)
        {
            var err = envelope.Error ?? new BridgeRpcError { Code = "UNKNOWN", Message = "Unknown RPC error." };
            throw new RimBridgeException(err.Code, err.Message, err.StackTrace);
        }

        return envelope;
    }

    public async Task<JsonElement> InvokeAsync(
        string command,
        object? parameters = null,
        int? timeoutMs = null,
        CancellationToken ct = default)
    {
        var envelope = await InvokeRawAsync(command, parameters, timeoutMs, includeLogs: true, ct).ConfigureAwait(false);
        return envelope.Result ?? default;
    }

    public async Task<T> InvokeAsync<T>(
        string command,
        object? parameters = null,
        int? timeoutMs = null,
        CancellationToken ct = default)
    {
        var el = await InvokeAsync(command, parameters, timeoutMs, ct).ConfigureAwait(false);
        return el.Deserialize<T>(JsonOptions)!;
    }

    public async Task<JsonElement> BatchRawAsync(
        IEnumerable<BridgeBatchItem> items,
        bool stopOnError = true,
        string? returnMode = null,
        int? timeoutMs = null,
        CancellationToken ct = default)
    {
        await ConnectAsync(ct).ConfigureAwait(false);
        var list = items.Select(i => new
        {
            command = i.Command,
            @params = i.Params,
            id = i.Id,
            silent = i.Silent ? (bool?)true : null,
            select = i.Select
        }).ToList();
        var timeout = TimeSpan.FromMilliseconds(timeoutMs ?? 120_000) + ResponseGrace;
        var msg = await SendRequestAsync(new { type = "batch", items = list, stopOnError, @return = returnMode, timeoutMs = timeoutMs ?? 120_000 }, timeout, ct).ConfigureAwait(false);
        var envelope = msg.Deserialize<BridgeRpcEnvelope>(JsonOptions)!;
        if (!envelope.Ok)
            throw new RimBridgeException(envelope.Error?.Code ?? "UNKNOWN", envelope.Error?.Message ?? "Batch failed.", envelope.Error?.StackTrace);
        return envelope.Result!.Value;
    }

    /// <summary>
    /// Runs commands back to back on the game's main thread as one request (one round trip). With
    /// <paramref name="throwOnFailure"/>, a failed item throws its error after the batch completes.
    /// </summary>
    public async Task<BridgeBatchResult> BatchAsync(
        IEnumerable<BridgeBatchItem> items,
        bool stopOnError = true,
        int? timeoutMs = null,
        bool throwOnFailure = true,
        CancellationToken ct = default,
        string? returnMode = null)
    {
        var raw = await BatchRawAsync(items, stopOnError, returnMode, timeoutMs, ct).ConfigureAwait(false);
        var result = raw.Deserialize<BridgeBatchResult>(JsonOptions)!;
        if (throwOnFailure && result.Failed)
        {
            var first = result.Results.Select((r, i) => (r, i)).FirstOrDefault(x => !x.r.Ok && !x.r.Skipped);
            if (first.r != null)
                throw new RimBridgeException(first.r.Error?.Code ?? "BATCH_ITEM_FAILED",
                    $"Batch item {first.i} ({first.r.Command}) failed: {first.r.Error?.Message}", first.r.Error?.StackTrace);
            throw new RimBridgeException(result.Error?.Code ?? "BATCH_ITEM_FAILED",
                result.Error?.Message ?? "Batch failed.", result.Error?.StackTrace);
        }
        return result;
    }

    // ---- events ------------------------------------------------------------------------------------

    /// <summary>Subscribes to topics (logs, watch, state, tick, tests, frame, or a mod's own topic; "*" for all).</summary>
    public async Task SubscribeAsync(IEnumerable<string> topics, SubscribeOptions? options = null, CancellationToken ct = default)
    {
        var arr = topics.ToArray();
        options ??= new SubscribeOptions();
        foreach (var t in arr) subscriptions[t] = options;
        await ConnectAsync(ct).ConfigureAwait(false);
        await SendSubscribeAsync(arr, options, ct).ConfigureAwait(false);
    }

    private Task<JsonElement> SendSubscribeAsync(string[] topics, SubscribeOptions o, CancellationToken ct) =>
        SendRequestAsync(new { type = "subscribe", topics, logLevel = o.LogLevel, tickInterval = o.TickInterval, frameFps = o.FrameFps }, TimeSpan.FromSeconds(10), ct);

    public async Task UnsubscribeAsync(IEnumerable<string>? topics = null, CancellationToken ct = default)
    {
        var arr = topics?.ToArray() ?? Array.Empty<string>();
        if (arr.Length == 0) subscriptions.Clear();
        foreach (var t in arr) subscriptions.TryRemove(t, out _);
        if (!IsConnected) return;
        await SendRequestAsync(new { type = "unsubscribe", topics = arr }, TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
    }

    /// <summary>All received events, in order. Several readers share the stream (each event goes to one reader).</summary>
    public async IAsyncEnumerable<BridgeEvent> ReadEventsAsync([EnumeratorCancellation] CancellationToken ct = default)
    {
        while (await eventChannel.Reader.WaitToReadAsync(ct).ConfigureAwait(false))
            while (eventChannel.Reader.TryRead(out var e))
                yield return e;
    }

    /// <summary>Discards events received so far (e.g. before starting a step you want to observe).</summary>
    public void DrainEvents()
    {
        while (eventChannel.Reader.TryRead(out _)) { }
    }

    // ---- typed helpers -----------------------------------------------------------------------------

    public Task<JsonElement> QuickTestAsync(int? mapSize = null, string? seed = null, bool pauseOnLoad = true, int timeoutMs = 120_000, CancellationToken ct = default) =>
        InvokeAsync("game.quickTest", new { mapSize, seed, pauseOnLoad }, timeoutMs, ct);

    /// <summary>Default max ticks per rendered frame for <see cref="StepTicksAsync"/> when not overridden (reads RIMBRIDGE_MAX_TICKS_PER_FRAME).</summary>
    public static int? DefaultMaxTicksPerFrame { get; set; }

    /// <summary>Default millisecond budget per frame for <see cref="StepTicksAsync"/> (reads RIMBRIDGE_MAX_FRAME_MS; 0 disables).</summary>
    public static int? DefaultMaxFrameMs { get; set; }

    /// <summary>
    /// Steps N ticks. Throws <see cref="RimBridgeWatchException"/> as soon as an event chosen with
    /// <see cref="ConfigureWatchAsync"/> occurs (e.g. a colonist dies), so a long scripted run fails
    /// at the moment it goes wrong, with the cause, instead of being diagnosed afterwards.
    /// </summary>
    public async Task<JsonElement> StepTicksAsync(int count, bool stopOnError = true, int maxTicksPerFrame = 60, int timeoutMs = 60_000, CancellationToken ct = default, int? maxFrameMs = null)
    {
        int effectiveMaxTicks = maxTicksPerFrame != 60
            ? maxTicksPerFrame
            : DefaultMaxTicksPerFrame
              ?? (int.TryParse(Environment.GetEnvironmentVariable("RIMBRIDGE_MAX_TICKS_PER_FRAME"), out int envTicks) && envTicks > 0 ? envTicks : 60);
        int effectiveMaxFrameMs = maxFrameMs
            ?? DefaultMaxFrameMs
            ?? (int.TryParse(Environment.GetEnvironmentVariable("RIMBRIDGE_MAX_FRAME_MS"), out int envMs) && envMs >= 0 ? envMs : 0);
        var result = await InvokeAsync("time.stepTicks", new { count, stopOnError, maxTicksPerFrame = effectiveMaxTicks, maxFrameMs = effectiveMaxFrameMs }, timeoutMs, ct).ConfigureAwait(false);
        ThrowIfWatchStopped(result);
        return result;
    }

    /// <summary>
    /// Steps ticks until <paramref name="path"/> of <paramref name="command"/>'s result satisfies
    /// <paramref name="op"/> <paramref name="value"/>. Returns the stepUntil result (check "satisfied").
    /// </summary>
    public async Task<JsonElement> StepUntilAsync(string command, object? parameters, string path, string op, object? value,
        int maxTicks, int checkEvery = 1, bool failOnTimeout = false, int timeoutMs = 300_000, CancellationToken ct = default)
    {
        var result = await InvokeAsync("time.stepUntil", new { command, @params = parameters, path, op, value, maxTicks, checkEvery, failOnTimeout }, timeoutMs, ct).ConfigureAwait(false);
        ThrowIfWatchStopped(result);
        return result;
    }

    private static void ThrowIfWatchStopped(JsonElement result)
    {
        if (result.ValueKind == JsonValueKind.Object
            && result.TryGetProperty("abortedOnWatch", out var aborted) && aborted.ValueKind == JsonValueKind.True
            && result.TryGetProperty("watchEvent", out var ev) && ev.ValueKind == JsonValueKind.Object)
        {
            throw new RimBridgeWatchException(
                ev.GetProperty("kind").GetString() ?? "",
                ev.GetProperty("tick").GetInt32(),
                ev.GetProperty("message").GetString() ?? "");
        }
    }

    /// <summary>
    /// Chooses which watched events abort stepping: "colonistDied", "colonistDowned", "fire",
    /// "fire:indoors", "letter", "letter:ThreatBig", "incident", "incident:RaidEnemy", "mentalBreak",
    /// "message:NegativeEvent". Empty = never stop.
    /// </summary>
    public Task<JsonElement> ConfigureWatchAsync(IEnumerable<string> stopOn, bool clearEvents = true, CancellationToken ct = default) =>
        InvokeAsync("watch.configure", new { stopOn = stopOn.ToArray(), clear = clearEvents }, ct: ct);

    /// <summary>Watched events recorded after <paramref name="sinceSeq"/>.</summary>
    public Task<JsonElement> GetWatchEventsAsync(long sinceSeq = 0, CancellationToken ct = default) =>
        InvokeAsync("watch.events", new { sinceSeq }, ct: ct);

    /// <summary>Turns off storyteller/incidents/raids/disease/weather/wildlife for test isolation (null = unchanged).</summary>
    public Task<JsonElement> SetIsolationAsync(bool? storyteller = null, bool? incidents = null, bool? raids = null, bool? disease = null,
        bool? weather = null, bool? wildlife = null, CancellationToken ct = default) =>
        InvokeAsync("game.isolation", new { storyteller, incidents, raids, disease, weather, wildlife }, ct: ct);

    public Task<JsonElement> SpawnThingAsync(string defName, int x, int z, string? stuff = null, int stackCount = 1, string? rot = null, CancellationToken ct = default) =>
        InvokeAsync("spawn.thing", new { defName, x, z, stuff, stackCount, rot }, ct: ct);

    public Task<JsonElement> SpawnPawnAsync(string kindDef, int x, int z, string? faction = null, string? name = null, CancellationToken ct = default) =>
        InvokeAsync("spawn.pawn", new { kindDef, x, z, faction, name }, ct: ct);

    /// <summary>
    /// Spawns an adult player colonist able to do every one of <paramref name="workTypes"/> (generation re-rolls
    /// past backstories, traits or genes that disable one) and gives it exactly those, at priority 1, unless
    /// <paramref name="exclusive"/> is false. <paramref name="skills"/> (SkillDef name to level 0-20) are set
    /// directly after generation; only a colonist with one of them totally disabled is re-rolled.
    /// Returns the pawn's thing ID.
    /// </summary>
    public async Task<int> SpawnColonistCapableOfAsync(int x, int z, IReadOnlyList<string> workTypes,
        IReadOnlyDictionary<string, int>? skills = null, bool exclusive = true,
        float age = 30f, string kindDef = "Colonist", string? name = null, CancellationToken ct = default)
    {
        var pawn = await InvokeAsync("spawn.pawn", new { kindDef, x, z, faction = "player", age, name, capableOf = workTypes, skills }, ct: ct).ConfigureAwait(false);
        int pawnId = pawn.GetProperty("thingId").GetInt32();
        if (workTypes.Count > 0)
            await InvokeAsync("pawn.setWork", new { pawnId, workTypes, exclusive }, ct: ct).ConfigureAwait(false);
        return pawnId;
    }

    /// <inheritdoc cref="SpawnColonistCapableOfAsync(int, int, IReadOnlyList{string}, IReadOnlyDictionary{string, int}?, bool, float, string, string?, CancellationToken)"/>
    public Task<int> SpawnColonistCapableOfAsync(int x, int z, params string[] workTypes) =>
        SpawnColonistCapableOfAsync(x, z, (IReadOnlyList<string>)workTypes);

    public Task<JsonElement> BuildRoomAsync(int x, int z, int width, int height, string? doorSide = "south", string? wallDef = null, string? stuff = null, CancellationToken ct = default) =>
        InvokeAsync("map.buildRoom", new { x, z, width, height, doorSide, wallDef, stuff }, ct: ct);

    public Task<JsonElement> MoveCameraAsync(int x, int z, float? rootSize = null, CancellationToken ct = default) =>
        InvokeAsync("map.moveCamera", new { x, z, rootSize }, ct: ct);

    public Task<JsonElement> InvokeDebugActionAsync(string path, int? x = null, int? z = null, int? pawnId = null, int? tileId = null, CancellationToken ct = default) =>
        InvokeAsync("debug.invokeAction", new { path, x, z, pawnId, tileId }, ct: ct);

    public Task<JsonElement> SetDebugSettingAsync(string name, bool value, string? scope = null, CancellationToken ct = default) =>
        InvokeAsync("debug.setSetting", new { name, value, scope }, ct: ct);

    public Task<JsonElement> QueryCellAsync(int x, int z, int? mapIndex = null, CancellationToken ct = default) =>
        InvokeAsync("query.cell", new { x, z, mapIndex }, ct: ct);

    public Task<JsonElement> PawnInspectAsync(int pawnId, CancellationToken ct = default) =>
        InvokeAsync("pawn.inspect", new { pawnId }, ct: ct);

    public Task<JsonElement> PawnGotoAsync(int pawnId, int x, int z, bool draft = true, CancellationToken ct = default) =>
        InvokeAsync("pawn.goto", new { pawnId, x, z, draft }, ct: ct);

    public Task<JsonElement> PawnDraftAsync(int pawnId, bool drafted = true, CancellationToken ct = default) =>
        InvokeAsync("pawn.draft", new { pawnId, drafted }, ct: ct);

    public Task<JsonElement> ListWindowsAsync(CancellationToken ct = default) => InvokeAsync("ui.windows.list", ct: ct);

    public Task<JsonElement> CloseWindowsAsync(bool all = true, CancellationToken ct = default) => InvokeAsync("ui.windows.close", new { all }, ct: ct);

    public Task<JsonElement> InvokeGizmoAsync(int thingId, string label, int? target = null, CancellationToken ct = default) =>
        InvokeAsync("ui.gizmo.invoke", new { thingId, label, target }, ct: ct);

    public Task<JsonElement> ChooseFloatMenuAsync(int pawnId, int x, int z, string label, CancellationToken ct = default) =>
        InvokeAsync("ui.floatMenu.choose", new { pawnId, x, z, label }, ct: ct);

    public Task<JsonElement> OverviewAsync(int? mapIndex = null, CancellationToken ct = default) =>
        InvokeAsync("game.overview", mapIndex.HasValue ? new { mapIndex } : null, ct: ct);

    /// <summary>Captures the game window and returns PNG bytes.</summary>
    public async Task<byte[]> ScreenshotAsync(CancellationToken ct = default) =>
        await ScreenshotAsync(maxWidth: null, ct).ConfigureAwait(false);

    public async Task<byte[]> ScreenshotAsync(int? maxWidth, CancellationToken ct = default)
    {
        var r = await InvokeAsync("ui.screenshot", new { includeData = true, maxWidth }, 30_000, ct).ConfigureAwait(false);
        return Convert.FromBase64String(r.GetProperty("base64").GetString()!);
    }

    /// <summary>Runs in-game tests and returns each result.</summary>
    public async Task<List<InGameTestResult>> RunInGameTestsAsync(string? filter = null, string? category = null, string? name = null,
        int timeoutMs = 600_000, CancellationToken ct = default)
    {
        var r = await InvokeAsync("tests.run", new { filter, category, name }, timeoutMs, ct).ConfigureAwait(false);
        return r.GetProperty("results").Deserialize<List<InGameTestResult>>(JsonOptions)!;
    }

    public async Task<long> GetLatestLogSeqAsync(CancellationToken ct = default)
    {
        var counts = await InvokeAsync("logs.counts", new { afterSeq = 0 }, ct: ct).ConfigureAwait(false);
        return counts.GetProperty("latestSeq").GetInt64();
    }

    public async Task AssertNoNewErrorsAsync(long afterSeq, CancellationToken ct = default)
    {
        var logs = await InvokeAsync("logs.get", new { afterSeq, level = "Error", limit = 20 }, ct: ct).ConfigureAwait(false);
        int count = logs.GetProperty("count").GetInt32();
        if (count > 0)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"RimWorld emitted {count} error log(s) since seq {afterSeq}:");
            foreach (var entry in logs.GetProperty("entries").EnumerateArray())
                sb.AppendLine("  - " + entry.GetProperty("message").GetString());
            throw new RimBridgeException("RIMWORLD_LOG_ERRORS", sb.ToString());
        }
    }

    public Task<JsonElement> ShutdownAsync(CancellationToken ct = default) =>
        InvokeAsync("sys.shutdown", ct: ct);
}
