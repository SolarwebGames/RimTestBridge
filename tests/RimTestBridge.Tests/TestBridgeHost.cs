using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SolarWeb.RimTestBridge.Client;
using SolarWeb.RimTestBridge.Core;

namespace SolarWeb.RimTestBridge.Tests;

/// <summary>
/// An in-process bridge server on an ephemeral port with a background "main thread" pump, so the
/// protocol can be tested without RimWorld. Register test commands on <see cref="Registry"/>.
/// </summary>
public sealed class TestBridgeHost : IAsyncDisposable
{
    public BridgeCommandRegistry Registry { get; } = new();
    public LogCaptureBuffer Logs { get; } = new(capacity: 200);
    public MainThreadDispatcher Dispatcher { get; }
    public BridgeEventHub Events { get; } = new();
    public BridgeServer Server { get; }
    public int Port => Server.Port;
    public int TicksGame { get; set; } = 4242;

    private readonly CancellationTokenSource pumpCts = new();
    private readonly Task pumpTask;

    public TestBridgeHost(string? token = null)
    {
        Dispatcher = new MainThreadDispatcher(Registry, Logs, () => TicksGame);
        Server = new BridgeServer(0, Registry, Dispatcher, () => new HealthSnapshot
        {
            Status = "ok",
            Pid = Environment.ProcessId,
            Scene = "Play",
            ProgramState = "Playing",
            TicksGame = TicksGame,
            MapCount = 1
        }, Events) { Token = token };
        Server.Start();

        pumpTask = Task.Run(async () =>
        {
            while (!pumpCts.IsCancellationRequested)
            {
                Dispatcher.PumpMainThread();
                try { await Task.Delay(5, pumpCts.Token); } catch (OperationCanceledException) { }
            }
        });
    }

    public RimBridgeClient CreateClient(string? token = null) => new(Port, token ?? "");

    /// <summary>Sends a raw HTTP request and returns the status line + headers + body.</summary>
    public async Task<string> RawRequestAsync(string request)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, Port);
        var stream = tcp.GetStream();
        byte[] bytes = Encoding.ASCII.GetBytes(request);
        await stream.WriteAsync(bytes);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var sb = new StringBuilder();
        var buffer = new char[4096];
        try
        {
            int n;
            while ((n = await reader.ReadAsync(buffer.AsMemory(), cts.Token)) > 0)
            {
                sb.Append(buffer, 0, n);
                if (sb.ToString().Contains("\r\n\r\n") && sb.ToString().StartsWith("HTTP/1.1 101")) break;
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        return sb.ToString();
    }

    public static string Upgrade(int port, string? extraHeaders = null, string target = "/", string? host = null) =>
        $"GET {target} HTTP/1.1\r\n" +
        $"Host: {host ?? "127.0.0.1:" + port}\r\n" +
        "Upgrade: websocket\r\n" +
        "Connection: Upgrade\r\n" +
        "Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n" +
        "Sec-WebSocket-Version: 13\r\n" +
        (extraHeaders ?? "") +
        "\r\n";

    public async ValueTask DisposeAsync()
    {
        pumpCts.Cancel();
        try { await pumpTask; } catch { }
        Server.Stop();
    }
}

/// <summary>Completes after <c>target</c> main-thread pumps.</summary>
public sealed class StepCounterContinuation : IFrameContinuation
{
    private readonly int target;
    private readonly Func<object?> resultFactory;
    private int count;

    public StepCounterContinuation(int target, Func<object?> resultFactory)
    {
        this.target = target;
        this.resultFactory = resultFactory;
    }

    public bool Step(out object? result)
    {
        count++;
        if (count >= target)
        {
            result = resultFactory();
            return true;
        }
        result = null;
        return false;
    }
}

/// <summary>Never finishes until cancelled; records cancellation.</summary>
public sealed class ForeverContinuation : ICancellableContinuation
{
    public static int CancelledCount;
    public bool Step(out object? result) { result = null; return false; }
    public void OnCancelled() => Interlocked.Increment(ref CancelledCount);
}
