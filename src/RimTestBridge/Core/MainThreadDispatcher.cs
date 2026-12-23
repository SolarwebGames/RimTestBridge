using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SolarWeb.RimTestBridge.Core;

/// <summary>
/// Runs commands on RimWorld's main thread. Socket threads enqueue requests; <see cref="PumpMainThread"/>
/// (called once per frame from Root.Update) starts them and steps multi-frame continuations.
/// </summary>
public sealed class MainThreadDispatcher
{
    private sealed class QueuedCommand
    {
        public required RpcRequest Request { get; init; }
        public required TaskCompletionSource<RpcResponse> Completion { get; init; }
        public required Stopwatch Stopwatch { get; init; }
        public required int TimeoutMs { get; init; }
        public CancellationToken Cancellation { get; init; }
        public long StartLogSeq { get; set; }
        public IFrameContinuation? Continuation { get; set; }
    }

    public const int DefaultTimeoutMs = 30_000;

    private readonly BridgeCommandRegistry registry;
    private readonly LogCaptureBuffer logBuffer;
    private readonly Func<int?>? ticksProvider;
    private readonly ConcurrentQueue<QueuedCommand> incoming = new();
    private readonly List<QueuedCommand> activeContinuations = new();

    public MainThreadDispatcher(BridgeCommandRegistry registry, LogCaptureBuffer logBuffer, Func<int?>? ticksProvider = null)
    {
        this.registry = registry;
        this.logBuffer = logBuffer;
        this.ticksProvider = ticksProvider;
    }

    public BridgeCommandRegistry Registry => registry;

    /// <summary>Number of commands queued or in flight (for diagnostics).</summary>
    public int Pending => incoming.Count + activeContinuations.Count;

    /// <summary>
    /// Queues a command (or a batch, when <see cref="RpcRequest.BatchItems"/> is set). The task
    /// completes with the response; it is cancelled if <paramref name="ct"/> fires first.
    /// </summary>
    public Task<RpcResponse> EnqueueAsync(RpcRequest request, CancellationToken ct)
    {
        int timeoutMs = request.TimeoutMs is > 0 ? request.TimeoutMs.Value : DefaultTimeoutMs;
        var tcs = new TaskCompletionSource<RpcResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var item = new QueuedCommand
        {
            Request = request,
            Completion = tcs,
            Stopwatch = Stopwatch.StartNew(),
            TimeoutMs = timeoutMs,
            Cancellation = ct
        };

        if (ct.CanBeCanceled)
            ct.Register(() => tcs.TrySetCanceled(ct));

        incoming.Enqueue(item);
        return tcs.Task;
    }

    /// <summary>True when this frame's pump will start or step a command.</summary>
    public bool HasWork => activeContinuations.Count > 0 || !incoming.IsEmpty;

    public void PumpMainThread()
    {
        for (int i = activeContinuations.Count - 1; i >= 0; i--)
        {
            var item = activeContinuations[i];
            if (item.Completion.Task.IsCompleted)
            {
                activeContinuations.RemoveAt(i);
                NotifyCancelled(item);
                continue;
            }

            if (item.Stopwatch.ElapsedMilliseconds > item.TimeoutMs)
            {
                activeContinuations.RemoveAt(i);
                NotifyCancelled(item);
                CompleteError(item, "TIMEOUT", $"Command '{Describe(item)}' timed out after {item.TimeoutMs}ms.", null);
                continue;
            }

            try
            {
                if (item.Continuation!.Step(out object? result))
                {
                    activeContinuations.RemoveAt(i);
                    CompleteSuccess(item, result);
                }
            }
            catch (BridgeCommandException ex)
            {
                activeContinuations.RemoveAt(i);
                CompleteError(item, ex.Code, ex.Message, ex.StackTrace);
            }
            catch (Exception ex)
            {
                activeContinuations.RemoveAt(i);
                CompleteError(item, "UNHANDLED_EXCEPTION", ex.Message, ex.ToString());
            }
        }

        // New commands start after the active ones are stepped, so a multi-frame command takes exactly
        // one step per frame (its first step happens here, when it starts).
        while (incoming.TryDequeue(out var item))
        {
            if (item.Completion.Task.IsCompleted) continue;
            StartCommand(item);
        }
    }

    public void CancelAll()
    {
        while (incoming.TryDequeue(out var item))
            item.Completion.TrySetCanceled();

        foreach (var item in activeContinuations)
        {
            NotifyCancelled(item);
            item.Completion.TrySetCanceled();
        }
        activeContinuations.Clear();
    }

    private static void NotifyCancelled(QueuedCommand item)
    {
        if (item.Continuation is ICancellableContinuation c)
        {
            try { c.OnCancelled(); } catch { }
        }
    }

    private static string Describe(QueuedCommand item) =>
        item.Request.BatchItems != null ? $"batch[{item.Request.BatchItems.Count}]" : item.Request.Command ?? "?";

    private void StartCommand(QueuedCommand item)
    {
        item.StartLogSeq = logBuffer.LatestSeq;
        try
        {
            IFrameContinuation continuation;
            if (item.Request.BatchItems != null)
            {
                continuation = new BatchContinuation(this, item.Request.BatchItems, item.Request.StopOnError, item.Request.BatchReturnMode);
            }
            else
            {
                string? name = item.Request.Command;
                if (string.IsNullOrWhiteSpace(name))
                {
                    CompleteError(item, "MISSING_COMMAND", "Request is missing 'command'.", null);
                    return;
                }
                continuation = StartNamed(name, item.Request.Params);
            }

            if (continuation.Step(out object? immediateResult))
            {
                CompleteSuccess(item, immediateResult);
            }
            else
            {
                item.Continuation = continuation;
                activeContinuations.Add(item);
            }
        }
        catch (BridgeCommandException ex)
        {
            CompleteError(item, ex.Code, ex.Message, ex.StackTrace);
        }
        catch (Exception ex)
        {
            CompleteError(item, "UNHANDLED_EXCEPTION", ex.Message, ex.ToString());
        }
    }

    private IFrameContinuation StartNamed(string name, JsonElement? parameters)
    {
        if (!registry.TryGet(name, out var descriptor))
        {
            var suggestions = CommandFormatting.ClosestMatches(name, registry.ListAll().Select(c => c.Name), max: 4);
            string hint = suggestions.Count > 0
                ? " Did you mean: " + string.Join("; ", suggestions.Select(s => registry.TryGet(s, out var d) ? CommandFormatting.FormatSignature(d) : s))
                : " Send 'bridge.commands' to list available commands.";
            throw new BridgeCommandException("UNKNOWN_COMMAND", $"Unknown command '{name}'.{hint}");
        }
        try
        {
            return descriptor.Start(new CommandContext(descriptor.Name, parameters, logBuffer, registry));
        }
        catch (BridgeCommandException ex) when (ex.Code is "MISSING_PARAM" or "INVALID_PARAM" && !ex.Message.Contains("Usage:", StringComparison.Ordinal))
        {
            throw new BridgeCommandException(ex.Code, $"{ex.Message} Usage: {CommandFormatting.FormatSignature(descriptor)}", ex);
        }
    }

    internal static object? ProjectResult(object? result, List<string>? selectPaths)
    {
        if (selectPaths == null || selectPaths.Count == 0 || result == null) return result;
        JsonElement root = result is JsonElement el ? el : BridgeJson.ToElement(result);
        if (selectPaths.Count == 1)
        {
            var val = JsonPathPredicate.Select(root, selectPaths[0]);
            return val.HasValue ? val.Value : null;
        }
        var dict = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (string path in selectPaths)
        {
            var val = JsonPathPredicate.Select(root, path);
            dict[path] = val.HasValue ? val.Value : null;
        }
        return dict;
    }

    private void CompleteSuccess(QueuedCommand item, object? result)
    {
        item.Stopwatch.Stop();
        object? finalResult = item.Request.BatchItems == null ? ProjectResult(result, item.Request.Select) : result;
        Finish(item, new RpcResponse
        {
            Type = item.Request.BatchItems != null ? "batchResult" : "rpcResult",
            Id = item.Request.Id,
            Ok = true,
            Result = finalResult,
            Logs = item.Request.IncludeLogs ? logBuffer.GetSince(item.StartLogSeq) : null,
            DurationMs = Math.Round(item.Stopwatch.Elapsed.TotalMilliseconds, 3),
            TicksGame = TryGetTicksGame()
        });
    }

    private void CompleteError(QueuedCommand item, string code, string message, string? stackTrace)
    {
        item.Stopwatch.Stop();
        Finish(item, new RpcResponse
        {
            Type = item.Request.BatchItems != null ? "batchResult" : "rpcResult",
            Id = item.Request.Id,
            Ok = false,
            Error = new RpcError { Code = code, Message = message, StackTrace = stackTrace },
            Logs = item.Request.IncludeLogs ? logBuffer.GetSince(item.StartLogSeq) : null,
            DurationMs = Math.Round(item.Stopwatch.Elapsed.TotalMilliseconds, 3),
            TicksGame = TryGetTicksGame()
        });
    }

    private static void Finish(QueuedCommand item, RpcResponse response)
    {
        try { BridgeRecorder.OnCompleted(item.Request, response); } catch { }
        item.Completion.TrySetResult(response);
    }

    private int? TryGetTicksGame()
    {
        if (ticksProvider == null) return null;
        try { return ticksProvider(); }
        catch { return null; }
    }

    /// <summary>
    /// Runs batch items in order. Sync items run back to back in the same frame; an async item
    /// (e.g. time.stepTicks) is stepped across frames before the next item starts.
    /// </summary>
    private sealed class BatchContinuation : ICancellableContinuation
    {
        private readonly MainThreadDispatcher owner;
        private readonly List<RpcRequest> items;
        private readonly bool stopOnError;
        private readonly string returnMode;
        private readonly ScenarioTemplate template = new();
        private readonly List<string> namedIds = new();
        private readonly Dictionary<string, object?> namedResults = new(StringComparer.Ordinal);
        private readonly List<BatchItemResult> results = new();
        private IFrameContinuation? current;
        private int index;
        private bool failed;

        public BatchContinuation(MainThreadDispatcher owner, List<RpcRequest> items, bool stopOnError, string? returnMode)
        {
            this.owner = owner;
            this.items = items;
            this.stopOnError = stopOnError;
            this.returnMode = returnMode?.Trim().ToLowerInvariant() ?? "all";
        }

        public bool Step(out object? result)
        {
            while (index < items.Count)
            {
                var req = items[index];
                if (failed && stopOnError)
                {
                    results.Add(new BatchItemResult { Command = req.Command, Ok = false, Skipped = true });
                    index++;
                    continue;
                }

                try
                {
                    if (current == null)
                    {
                        if (string.IsNullOrWhiteSpace(req.Command))
                            throw new BridgeCommandException("MISSING_COMMAND", $"Batch item {index} is missing 'command'.");
                        JsonElement? substituted = req.Params.HasValue ? template.Substitute(req.Params.Value) : null;
                        current = owner.StartNamed(req.Command!, substituted);
                    }

                    if (!current.Step(out object? itemResult))
                    {
                        result = null;
                        return false;
                    }

                    JsonElement rawEl = itemResult is JsonElement je ? je : BridgeJson.ToElement(itemResult);
                    template.Record(index.ToString(), rawEl);
                    if (!string.IsNullOrWhiteSpace(req.ItemId))
                    {
                        template.Record(req.ItemId!, rawEl);
                        if (!namedIds.Contains(req.ItemId!)) namedIds.Add(req.ItemId!);
                    }

                    object? projected = ProjectResult(rawEl, req.Select);
                    if (!string.IsNullOrWhiteSpace(req.ItemId) && !req.Silent)
                        namedResults[req.ItemId!] = projected;

                    results.Add(new BatchItemResult { Command = req.Command, Ok = true, Result = req.Silent ? null : projected });
                }
                catch (BridgeCommandException ex)
                {
                    failed = true;
                    results.Add(new BatchItemResult { Command = req.Command, Ok = false, Error = new RpcError { Code = ex.Code, Message = ex.Message } });
                }
                catch (Exception ex)
                {
                    failed = true;
                    results.Add(new BatchItemResult { Command = req.Command, Ok = false, Error = new RpcError { Code = "UNHANDLED_EXCEPTION", Message = ex.Message, StackTrace = ex.ToString() } });
                }
                current = null;
                index++;
            }

            int okCount = 0;
            BatchItemResult? firstError = null;
            foreach (var r in results)
            {
                if (r.Ok) okCount++;
                else if (firstError == null && !r.Skipped) firstError = r;
            }

            Dictionary<string, object?>? ids = namedIds.Count > 0
                ? namedIds.ToDictionary(k => k, k => (object?)template.IdOf(k))
                : null;

            result = returnMode switch
            {
                "summary" => (object)new { count = results.Count, okCount, failed, ids, error = firstError?.Error },
                "last" => new
                {
                    count = results.Count,
                    okCount,
                    failed,
                    ids,
                    last = results.Count > 0 && results[^1].Ok ? results[^1].Result : null,
                    error = firstError?.Error
                },
                "named" => new { count = results.Count, okCount, failed, ids, named = namedResults, error = firstError?.Error },
                _ => new { count = results.Count, okCount, failed, ids, results }
            };
            return true;
        }

        public void OnCancelled()
        {
            if (current is ICancellableContinuation c) c.OnCancelled();
        }
    }
}
