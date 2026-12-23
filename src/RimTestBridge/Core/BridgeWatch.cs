using System;
using System.Collections.Generic;
using System.Linq;

namespace SolarWeb.RimTestBridge.Core;

/// <summary>
/// Records notable game events as they happen — a colonist dying or going down, a letter, a fire —
/// so a long scripted run can stop the moment one occurs instead of being read after the fact.
///
/// Events are always recorded (BridgeWatchPatches). Which of them HALT <c>time.stepTicks</c> is opt-in
/// via <c>watch.configure</c>: kinds such as "colonistDied", "colonistDowned", "fire", "letter", or a
/// narrowed "letter:ThreatBig" (letter def name). Nothing stops by default, so existing scripts behave
/// exactly as before.
/// </summary>
public static class BridgeWatch
{
    public sealed record WatchEvent(long Seq, int Tick, string Kind, string Detail, string Message);

    private const int MaxEvents = 500;
    private static readonly object Gate = new();
    private static readonly List<WatchEvent> Events = new();
    private static readonly HashSet<string> StopKinds = new(StringComparer.OrdinalIgnoreCase);
    private static volatile int stopKindCount;
    private static long seq;

    public static bool HasStopKinds => stopKindCount > 0;
    public static long LatestSeq { get { lock (Gate) return seq; } }

    public static void Record(string kind, string detail, string message)
    {
        int tick = Verse.Find.TickManager?.TicksGame ?? 0;
        WatchEvent evt;
        lock (Gate)
        {
            evt = new WatchEvent(++seq, tick, kind, detail, message);
            Events.Add(evt);
            if (Events.Count > MaxEvents) Events.RemoveAt(0);
        }
        BridgeEvents.Hub?.Publish(BridgeEventHub.TopicWatch,
            new { seq = evt.Seq, tick = evt.Tick, kind = evt.Kind, detail = evt.Detail, message = evt.Message }, ticksGame: tick);
    }

    public static void Configure(IEnumerable<string> stopOn, bool clearEvents)
    {
        lock (Gate)
        {
            StopKinds.Clear();
            foreach (string k in stopOn) if (!string.IsNullOrWhiteSpace(k)) StopKinds.Add(k.Trim());
            stopKindCount = StopKinds.Count;
            if (clearEvents) Events.Clear();
        }
    }

    public static IReadOnlyCollection<string> StopOn { get { lock (Gate) return StopKinds.ToList(); } }

    public static List<WatchEvent> Since(long afterSeq)
    {
        lock (Gate) return Events.Where(e => e.Seq > afterSeq).ToList();
    }

    /// <summary>First recorded event after <paramref name="afterSeq"/> that a configured stop kind matches.</summary>
    public static WatchEvent? FirstStopEventSince(long afterSeq)
    {
        if (stopKindCount == 0) return null;
        lock (Gate)
        {
            if (StopKinds.Count == 0) return null;
            foreach (var e in Events)
                if (e.Seq > afterSeq && (StopKinds.Contains(e.Kind) || StopKinds.Contains(e.Kind + ":" + e.Detail)))
                    return e;
            return null;
        }
    }
}
