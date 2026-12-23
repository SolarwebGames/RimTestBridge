using System;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SolarWeb.RimTestBridge.Core;

/// <summary>
/// Records every command the dispatcher completes (from any client: tests, CLI, MCP agents) as JSON
/// lines, so a session can be replayed later with <c>rimbridge replay</c> or turned into a test.
/// </summary>
public static class BridgeRecorder
{
    private static readonly object Gate = new();
    private static StreamWriter? writer;
    private static long seq;
    private static bool includeReads = true;
    private static DateTimeOffset started;

    private static readonly Regex ReadOnly = new(
        @"^(query|logs|harmony|audit)\.|\.(inspect|list|status|selection|gizmos|designators|counts)$|^(time\.getState|sys\.(ping|status|listCommands)|tests\.list|game\.(listSaves|mods|snapshots)|ui\.windows\.list|weather\.status|condition\.list)$",
        RegexOptions.CultureInvariant);

    public static string? Path { get; private set; }
    public static bool IsRecording { get { lock (Gate) return writer != null; } }
    public static long Count { get { lock (Gate) return seq; } }

    public static string Start(string? path, bool recordReads, string? snapshot = null)
    {
        lock (Gate)
        {
            StopLocked();
            path ??= DefaultPath();
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path))!);
            writer = new StreamWriter(path, append: false) { AutoFlush = true };
            Path = path;
            seq = 0;
            includeReads = recordReads;
            started = DateTimeOffset.UtcNow;
            writer.WriteLine(JsonSerializer.Serialize(new { type = "header", version = 1, bridge = BridgeInfo.AssemblyVersion, protocol = BridgeInfo.ProtocolVersion, started, snapshot }, BridgeJson.Options));
            return path;
        }
    }

    // Separate method so unit tests (no game assemblies loaded) can record to an explicit path.
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static string DefaultPath() =>
        System.IO.Path.Combine(Verse.GenFilePaths.SaveDataFolderPath, "RimTestBridge", "Recordings", $"session_{DateTime.Now:yyyyMMdd_HHmmss}.jsonl");

    public static (string? path, long count) Stop()
    {
        lock (Gate)
        {
            var r = (Path, seq);
            StopLocked();
            return r;
        }
    }

    private static void StopLocked()
    {
        writer?.Dispose();
        writer = null;
    }

    /// <summary>Called by the dispatcher on the main thread for each finished request.</summary>
    internal static void OnCompleted(RpcRequest request, RpcResponse response)
    {
        if (writer == null) return;
        string? command = request.Command;
        if (request.BatchItems == null)
        {
            if (string.IsNullOrEmpty(command) || command.StartsWith("record.", StringComparison.Ordinal)) return;
            if (!includeReads && ReadOnly.IsMatch(command)) return;
        }
        lock (Gate)
        {
            if (writer == null) return;
            seq++;
            var line = new
            {
                type = request.BatchItems != null ? "batch" : "rpc",
                seq,
                command,
                @params = request.Params,
                items = request.BatchItems?.ConvertAll(i => new { command = i.Command, @params = i.Params }),
                stopOnError = request.BatchItems != null ? request.StopOnError : (bool?)null,
                ok = response.Ok,
                result = response.Result,
                error = response.Error == null ? null : new { code = response.Error.Code, message = response.Error.Message },
                ticksGame = response.TicksGame,
                durationMs = response.DurationMs,
                atMs = (long)(DateTimeOffset.UtcNow - started).TotalMilliseconds
            };
            try { writer.WriteLine(JsonSerializer.Serialize(line, BridgeJson.Options)); }
            catch (Exception) { }
        }
    }
}
