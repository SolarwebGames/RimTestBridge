using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using HarmonyLib;
using SolarWeb.RimTestBridge.Core;
using Verse;
using static SolarWeb.RimTestBridge.Core.BridgeParam;

namespace SolarWeb.RimTestBridge.Commands;

/// <summary>
/// <c>sample.*</c>: run a query command every N game ticks and stream the value on the
/// <c>sample</c> topic, e.g. a room's temperature or a pawn's need while a test or the game runs.
/// Sampling hooks TickManager.DoSingleTick, so it sees every tick however fast time is stepped.
/// </summary>
internal static class SampleCommands
{
    private sealed class Sampler
    {
        public required string Id { get; init; }
        public required string Command { get; init; }
        public JsonElement? Params { get; init; }
        public string? Path { get; init; }
        public required int Every { get; init; }
        public int? StopAfter { get; init; }
        public int Count;
        public int Errors;
        public string? LastError;
    }

    private static readonly Dictionary<string, Sampler> samplers = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Harmony harmony = new("com.solarweb.rimtestbridge.sample");
    private static bool patched;
    private static bool inSample;

    public static void Register(BridgeCommandRegistry registry)
    {
        registry.Register("sample.start", "Every 'every' ticks, runs a sync query command and publishes {id, tick, value} on the 'sample' topic (value = the JSON at path, or the whole result). Subscribe to 'sample' to receive them. Replaces a sampler with the same id.", ctx =>
        {
            string id = ctx.GetString("id") ?? Guid.NewGuid().ToString("N")[..8];
            string command = ctx.RequireString("command");
            if (!ctx.Registry.TryGet(command, out var d) || d.IsAsync)
                throw new BridgeCommandException("INVALID_PARAM", $"'{command}' must be an existing synchronous command.");
            int every = Math.Max(1, ctx.GetInt("every", 60)!.Value);
            var sampler = new Sampler
            {
                Id = id,
                Command = command,
                Params = ctx.TryGetProperty("params", out var p) ? p.Clone() : null,
                Path = ctx.GetString("path"),
                Every = every,
                StopAfter = ctx.GetInt("count")
            };
            EnsurePatched();
            lock (samplers) samplers[id] = sampler;
            return new { id, command, every, path = sampler.Path, topic = BridgeEventHub.TopicSample, subscribed = BridgeEvents.HasSubscribers(BridgeEventHub.TopicSample) };
        }, Str("id", "Sampler id (default: random)."), Str("command", "Sync query command.", true), Obj("params", "Its params."),
           Str("path", "JSON path into the result (default: whole result)."), Int("every", "Ticks between samples (default 60)."),
           Int("count", "Stop after this many samples."));

        registry.Register("sample.stop", "Stops a sampler (id), or all samplers when id is omitted.", ctx =>
        {
            string? id = ctx.GetString("id");
            int stopped;
            lock (samplers)
            {
                if (id == null) { stopped = samplers.Count; samplers.Clear(); }
                else stopped = samplers.Remove(id) ? 1 : 0;
            }
            return new { stopped };
        }, Str("id", "Sampler to stop (default: all)."));

        registry.Register("sample.list", "Active samplers with their sample and error counts.", _ =>
        {
            lock (samplers)
                return new
                {
                    samplers = samplers.Values.Select(s => new { s.Id, s.Command, s.Path, s.Every, samples = s.Count, errors = s.Errors, lastError = s.LastError }).ToList()
                };
        });
    }

    private static void EnsurePatched()
    {
        if (patched) return;
        patched = true;
        harmony.Patch(AccessTools.Method(typeof(TickManager), nameof(TickManager.DoSingleTick)),
            postfix: new HarmonyMethod(typeof(SampleCommands), nameof(AfterTick)));
    }

    private static void AfterTick()
    {
        if (inSample || samplers.Count == 0) return;
        int tick = Find.TickManager.TicksGame;
        List<Sampler> due;
        lock (samplers) due = samplers.Values.Where(s => tick % s.Every == 0).ToList();
        if (due.Count == 0) return;
        inSample = true;
        try
        {
            foreach (var s in due)
            {
                object? value;
                try
                {
                    var ctx = new CommandContext(s.Command, s.Params, BridgeBootstrap.LogBuffer, BridgeBootstrap.Registry);
                    JsonElement result = ctx.InvokeCommand(s.Command, s.Params);
                    value = s.Path == null ? result : JsonPathPredicate.Select(result, s.Path);
                }
                catch (Exception ex)
                {
                    s.Errors++;
                    s.LastError = ex.Message;
                    value = null;
                }
                s.Count++;
                BridgeEvents.Publish(BridgeEventHub.TopicSample, new { id = s.Id, tick, n = s.Count, value, error = value == null ? s.LastError : null });
                if (s.StopAfter is int max && s.Count >= max)
                    lock (samplers) samplers.Remove(s.Id);
            }
        }
        finally { inSample = false; }
    }
}
