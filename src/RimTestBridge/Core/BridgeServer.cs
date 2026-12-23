using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SolarWeb.RimTestBridge.Core;

/// <summary>
/// Loopback-only WebSocket server. Every connection must be a WebSocket upgrade; any other HTTP
/// request gets 426. The handshake rejects non-local Host headers (DNS rebinding), any browser
/// Origin, and - when a token is configured - a missing or wrong token.
/// </summary>
public sealed class BridgeServer : IDisposable
{
    private const string WebSocketGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";
    private const int MaxHeaderBytes = 64 * 1024;

    private readonly int requestedPort;
    private readonly BridgeCommandRegistry registry;
    private readonly MainThreadDispatcher dispatcher;
    private readonly Func<HealthSnapshot> healthProvider;
    private readonly ConcurrentDictionary<BridgeSocketSession, byte> sessions = new();
    private TcpListener? listener;
    private CancellationTokenSource? cts;

    public int Port { get; private set; }
    public bool IsRunning => listener != null && cts != null && !cts.IsCancellationRequested;
    public BridgeEventHub Events { get; }
    public int ClientCount => sessions.Count;

    /// <summary>Shared secret required on the upgrade when non-empty.</summary>
    public string? Token { get; set; }

    /// <summary>Extra fields merged into the <c>hello</c> reply (game version, mods...).</summary>
    public Func<object?>? HelloExtras { get; set; }

    /// <summary>Called on the socket thread when a client connects or disconnects.</summary>
    public Action<string>? Trace { get; set; }

    public BridgeServer(
        int port,
        BridgeCommandRegistry registry,
        MainThreadDispatcher dispatcher,
        Func<HealthSnapshot> healthProvider,
        BridgeEventHub? events = null)
    {
        requestedPort = port;
        this.registry = registry;
        this.dispatcher = dispatcher;
        this.healthProvider = healthProvider;
        Events = events ?? new BridgeEventHub();
    }

    internal BridgeCommandRegistry Registry => registry;
    internal MainThreadDispatcher Dispatcher => dispatcher;
    internal HealthSnapshot Health() => healthProvider() with { Clients = sessions.Count };

    public void Start()
    {
        if (IsRunning) return;
        cts = new CancellationTokenSource();
        listener = new TcpListener(IPAddress.Loopback, requestedPort);
        listener.Start();
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        _ = Task.Run(() => AcceptLoopAsync(cts.Token));
    }

    public void Stop()
    {
        if (cts == null) return;
        try { cts.Cancel(); } catch { }
        try { listener?.Stop(); } catch { }
        foreach (var s in sessions.Keys)
            s.CloseGoingAway();
        sessions.Clear();
        dispatcher.CancelAll();
        listener = null;
        cts.Dispose();
        cts = null;
    }

    public void Dispose() => Stop();

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener!.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException)
            {
                if (ct.IsCancellationRequested) break;
                continue;
            }
            catch (NullReferenceException) { break; }

            _ = Task.Run(() => HandleClientAsync(client, ct), ct);
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        client.NoDelay = true;
        NetworkStream stream = client.GetStream();
        BridgeSocketSession? session = null;
        try
        {
            HttpRequestHead? head;
            using (var headerTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                headerTimeout.CancelAfter(TimeSpan.FromSeconds(10));
                head = await ReadRequestHeadAsync(stream, headerTimeout.Token).ConfigureAwait(false);
            }
            if (head == null) return;

            var rejection = ValidateHandshake(head, Port, Token);
            if (rejection != null)
            {
                await WriteRejectionAsync(stream, rejection.Value.status, rejection.Value.text, rejection.Value.message, ct).ConfigureAwait(false);
                return;
            }

            string accept = ComputeAcceptKey(head.Header("Sec-WebSocket-Key")!);
            string response =
                "HTTP/1.1 101 Switching Protocols\r\n" +
                "Upgrade: websocket\r\n" +
                "Connection: Upgrade\r\n" +
                $"Sec-WebSocket-Accept: {accept}\r\n\r\n";
            byte[] bytes = Encoding.ASCII.GetBytes(response);
            await stream.WriteAsync(bytes, ct).ConfigureAwait(false);

            var ws = WebSocket.CreateFromStream(stream, new WebSocketCreationOptions
            {
                IsServer = true,
                KeepAliveInterval = TimeSpan.FromSeconds(15)
            });

            session = new BridgeSocketSession(this, ws, ct);
            sessions.TryAdd(session, 0);
            Events.Add(session);
            Trace?.Invoke($"client connected ({sessions.Count} total)");
            await session.RunAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        catch (WebSocketException) { }
        catch (Exception ex)
        {
            Trace?.Invoke("session error: " + ex.Message);
        }
        finally
        {
            if (session != null)
            {
                Events.Remove(session);
                sessions.TryRemove(session, out _);
                session.Dispose();
                Trace?.Invoke($"client disconnected ({sessions.Count} left)");
            }
            try { stream.Dispose(); } catch { }
            try { client.Dispose(); } catch { }
        }
    }

    // ---- handshake -------------------------------------------------------------------------------

    internal sealed class HttpRequestHead
    {
        public string Method { get; init; } = "";
        public string Target { get; init; } = "/";
        public Dictionary<string, string> Headers { get; } = new(StringComparer.OrdinalIgnoreCase);

        public string? Header(string name) => Headers.TryGetValue(name, out var v) ? v : null;

        public string? Query(string key)
        {
            int q = Target.IndexOf('?');
            if (q < 0) return null;
            foreach (var part in Target[(q + 1)..].Split('&'))
            {
                int eq = part.IndexOf('=');
                string k = eq < 0 ? part : part[..eq];
                if (string.Equals(Uri.UnescapeDataString(k), key, StringComparison.OrdinalIgnoreCase))
                    return eq < 0 ? "" : Uri.UnescapeDataString(part[(eq + 1)..]);
            }
            return null;
        }
    }

    /// <summary>Returns null if the upgrade is acceptable, otherwise the HTTP status to send.</summary>
    internal static (int status, string text, string message)? ValidateHandshake(HttpRequestHead head, int port, string? token)
    {
        bool isUpgrade = string.Equals(head.Header("Upgrade"), "websocket", StringComparison.OrdinalIgnoreCase)
                         && (head.Header("Connection") ?? "").Contains("upgrade", StringComparison.OrdinalIgnoreCase);
        if (!isUpgrade || head.Method != "GET")
            return (426, "Upgrade Required", "RimTestBridge only speaks WebSocket. Connect to ws://127.0.0.1:" + port + "/ (see docs/PROTOCOL.md).");

        if (!IsLocalHost(head.Header("Host"), port))
            return (403, "Forbidden", "Host header must be 127.0.0.1, localhost or [::1].");

        if (head.Header("Origin") != null)
            return (403, "Forbidden", "Browser origins are not allowed to connect to RimTestBridge.");

        if (head.Header("Sec-WebSocket-Version") != "13" || string.IsNullOrWhiteSpace(head.Header("Sec-WebSocket-Key")))
            return (400, "Bad Request", "Missing or unsupported Sec-WebSocket-Key / Sec-WebSocket-Version (13 required).");

        if (!string.IsNullOrEmpty(token))
        {
            string? supplied = null;
            string? auth = head.Header("Authorization");
            if (auth != null && auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                supplied = auth[7..].Trim();
            supplied ??= head.Query("token");
            if (supplied == null || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(supplied), Encoding.UTF8.GetBytes(token)))
                return (401, "Unauthorized", "A valid bridge token is required (Authorization: Bearer <token> or ?token=).");
        }

        return null;
    }

    internal static bool IsLocalHost(string? host, int port)
    {
        if (string.IsNullOrWhiteSpace(host)) return false;
        host = host.Trim();
        string name = host;
        string? hostPort = null;
        if (host.StartsWith("["))
        {
            int close = host.IndexOf(']');
            if (close < 0) return false;
            name = host[..(close + 1)];
            if (close + 1 < host.Length && host[close + 1] == ':') hostPort = host[(close + 2)..];
        }
        else
        {
            int colon = host.LastIndexOf(':');
            if (colon >= 0) { name = host[..colon]; hostPort = host[(colon + 1)..]; }
        }

        bool localName = name.Equals("127.0.0.1") || name.Equals("localhost", StringComparison.OrdinalIgnoreCase) || name.Equals("[::1]");
        if (!localName) return false;
        return hostPort == null || hostPort == port.ToString();
    }

    public static string ComputeAcceptKey(string key)
    {
        byte[] hash = SHA1.HashData(Encoding.ASCII.GetBytes(key.Trim() + WebSocketGuid));
        return Convert.ToBase64String(hash);
    }

    private static async Task<HttpRequestHead?> ReadRequestHeadAsync(NetworkStream stream, CancellationToken ct)
    {
        // Read byte-wise up to the blank line so no WebSocket frame bytes are consumed.
        var buffer = new byte[1];
        var sb = new StringBuilder();
        int matched = 0;
        while (true)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(0, 1), ct).ConfigureAwait(false);
            if (read == 0) return null;
            char c = (char)buffer[0];
            sb.Append(c);
            matched = (matched, c) switch
            {
                (0, '\r') or (2, '\r') => matched + 1,
                (1, '\n') or (3, '\n') => matched + 1,
                (_, '\r') => 1,
                _ => 0
            };
            if (matched == 4) break;
            if (sb.Length > MaxHeaderBytes) return null;
        }

        string[] lines = sb.ToString().Split("\r\n", StringSplitOptions.None);
        string[] requestLine = lines[0].Split(' ');
        if (requestLine.Length < 2) return null;

        var head = new HttpRequestHead { Method = requestLine[0].ToUpperInvariant(), Target = requestLine[1] };
        for (int i = 1; i < lines.Length; i++)
        {
            int colon = lines[i].IndexOf(':');
            if (colon <= 0) continue;
            head.Headers[lines[i][..colon].Trim()] = lines[i][(colon + 1)..].Trim();
        }
        return head;
    }

    private static async Task WriteRejectionAsync(NetworkStream stream, int status, string statusText, string message, CancellationToken ct)
    {
        string body = JsonSerializer.Serialize(new { ok = false, error = new { code = "HANDSHAKE_REJECTED", message } }, BridgeJson.Options);
        byte[] bodyBytes = Encoding.UTF8.GetBytes(body);
        string header =
            $"HTTP/1.1 {status} {statusText}\r\n" +
            "Content-Type: application/json; charset=utf-8\r\n" +
            (status == 426 ? "Upgrade: websocket\r\nConnection: Upgrade, close\r\n" : "Connection: close\r\n") +
            $"Content-Length: {bodyBytes.Length}\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(header), ct).ConfigureAwait(false);
        await stream.WriteAsync(bodyBytes, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }
}
