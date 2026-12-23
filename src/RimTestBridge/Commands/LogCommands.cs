using System;
using System.Linq;
using SolarWeb.RimTestBridge.Core;
using Verse;
using static SolarWeb.RimTestBridge.Core.BridgeParam;

namespace SolarWeb.RimTestBridge.Commands;

internal static class LogCommands
{
    public static void Register(BridgeCommandRegistry registry)
    {
        registry.Register("logs.get", "Returns captured RimWorld log messages since afterSeq (stack traces omitted by default).", ctx =>
        {
            long afterSeq = ctx.GetLong("afterSeq", 0)!.Value;
            string? level = ctx.GetString("level");
            string? search = ctx.GetString("search");
            int limit = Math.Max(1, ctx.GetInt("limit", 50)!.Value);
            bool includeStackTraces = ctx.GetBool("includeStackTraces", false);

            var all = ctx.LogBuffer.GetSince(afterSeq, level, null);
            if (!string.IsNullOrWhiteSpace(search))
                all = all.Where(e => e.Message.Contains(search, StringComparison.OrdinalIgnoreCase)).ToList();

            var slice = all.Take(limit).Select(e => new
            {
                seq = e.Seq,
                level = e.Level,
                phase = e.Phase,
                message = e.Message,
                stackTrace = includeStackTraces ? e.StackTrace : null
            }).ToList();

            return new
            {
                latestSeq = ctx.LogBuffer.LatestSeq,
                count = slice.Count,
                totalCount = all.Count,
                truncated = all.Count > slice.Count ? true : (bool?)null,
                entries = slice
            };
        }, Int("afterSeq", "Return entries with seq > afterSeq (default 0)."),
           Str("level", "Minimum level: Message, Warning, Error."),
           Str("search", "Substring filter on message."),
           Int("limit", "Max entries to return (default 50)."),
           Bool("includeStackTraces", "Include stack traces (default false)."));

        registry.Register("logs.counts", "Returns counts of captured messages, warnings, and errors since afterSeq.", ctx =>
        {
            long afterSeq = ctx.GetLong("afterSeq", 0)!.Value;
            var (total, messages, warnings, errors, latestSeq) = ctx.LogBuffer.GetCounts(afterSeq);
            return new { total, messages, warnings, errors, latestSeq };
        }, Int("afterSeq", "Count entries with seq > afterSeq (default 0)."));

        registry.Register("logs.clear", "Clears the bridge log buffer (and optionally Verse.Log).", ctx =>
        {
            ctx.LogBuffer.Clear();
            if (ctx.GetBool("clearVerseLog", false))
                Log.Clear();
            return new { cleared = true, latestSeq = ctx.LogBuffer.LatestSeq };
        }, Bool("clearVerseLog", "Also clear RimWorld's Verse.Log (default false)."));
    }
}
