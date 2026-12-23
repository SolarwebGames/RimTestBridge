using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SolarWeb.RimTestBridge.Client;

namespace SolarWeb.RimTestBridge.Cli;

/// <summary>
/// One long-lived client for the MCP server, plus a ring buffer of received events so a tool call
/// can ask "what happened since seq N" without holding a stream open.
/// </summary>
public sealed class BridgeSession : IAsyncDisposable
{
    private const int BufferSize = 5000;
    private readonly object gate = new();
    private readonly LinkedList<BridgeEvent> buffer = new();
    private readonly HashSet<string> subscribed = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim arrived = new(0);

    public BridgeSession(int port, string? token)
    {
        Port = port;
        Token = token;
        Client = new RimBridgeClient(port, token);
        Client.EventReceived += OnEvent;
    }

    public int Port { get; }
    public string? Token { get; }
    public RimBridgeClient Client { get; }
    public RimWorldProcessHarness? Harness { get; set; }

    private void OnEvent(BridgeEvent e)
    {
        lock (gate)
        {
            buffer.AddLast(e);
            if (buffer.Count > BufferSize) buffer.RemoveFirst();
        }
        arrived.Release();
    }

    public async Task EnsureSubscribedAsync(IEnumerable<string> topics, SubscribeOptions? options, CancellationToken ct)
    {
        var missing = topics.Where(t => !subscribed.Contains(t)).ToArray();
        if (missing.Length == 0) return;
        await Client.SubscribeAsync(missing, options, ct).ConfigureAwait(false);
        foreach (var t in missing) subscribed.Add(t);
    }

    /// <summary>Buffered events after <paramref name="sinceSeq"/> for the topics, waiting up to <paramref name="waitMs"/> for the first.</summary>
    public async Task<List<BridgeEvent>> EventsSinceAsync(IReadOnlyCollection<string> topics, long sinceSeq, int waitMs, int max, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(waitMs);
        while (true)
        {
            List<BridgeEvent> found;
            lock (gate)
            {
                found = buffer.Where(e => e.Seq > sinceSeq && (topics.Count == 0 || topics.Contains(e.Topic, StringComparer.OrdinalIgnoreCase)))
                    .Take(max).ToList();
            }
            var remaining = deadline - DateTime.UtcNow;
            if (found.Count > 0 || remaining <= TimeSpan.Zero) return found;
            await arrived.WaitAsync(remaining, ct).ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Harness != null) await Harness.DisposeAsync().ConfigureAwait(false);
        await Client.DisposeAsync().ConfigureAwait(false);
    }
}
