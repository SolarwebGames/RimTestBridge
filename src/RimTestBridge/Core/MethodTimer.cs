using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using HarmonyLib;

namespace SolarWeb.RimTestBridge.Core;

/// <summary>
/// Times a set of methods with transient Harmony patches. Each call is measured inclusively and
/// "self" (minus time spent in other timed methods it calls), using a per-thread call stack. A
/// finalizer closes the measurement, so a method that throws still leaves the stack balanced.
/// Only one timer can be attached at a time; the patches are removed by <see cref="Detach"/>.
/// </summary>
public sealed class MethodTimer
{
    public sealed class Stat
    {
        public long InclusiveTicks;
        public long SelfTicks;
        public long InclusiveBytes;
        public long SelfBytes;
        public long Calls;
        public long MaxInclusiveTicks;
        public double MaxInclusiveMs => MaxInclusiveTicks * 1000.0 / Stopwatch.Frequency;
        public double InclusiveMs => InclusiveTicks * 1000.0 / Stopwatch.Frequency;
        public double SelfMs => SelfTicks * 1000.0 / Stopwatch.Frequency;
    }

    private struct Frame
    {
        public long Start;
        public long ChildTicks;
        public long StartBytes;
        public long ChildBytes;
    }

    private static MethodTimer? active;
    private static readonly object ActiveLock = new();

    [ThreadStatic] private static Stack<Frame>? frames;

    private readonly string harmonyId;
    private readonly Harmony harmony;
    private readonly Dictionary<MethodBase, Stat> stats = new();
    private readonly List<MethodBase> wrapped = new();
    private readonly int mainThreadId;
    private bool attached;

    public int WrappedCount => wrapped.Count;
    public int FailedCount { get; private set; }
    public IReadOnlyList<string> Failures => failures;
    private readonly List<string> failures = new();

    /// <summary>Stats per original method (the method that was wrapped).</summary>
    public IReadOnlyDictionary<MethodBase, Stat> Stats => stats;

    public MethodTimer(string feature)
    {
        harmonyId = "com.solarweb.rimtestbridge." + feature;
        harmony = new Harmony(harmonyId);
        mainThreadId = Environment.CurrentManagedThreadId;
    }

    /// <summary>Wraps each target. Abstract, generic-definition and body-less methods are skipped.</summary>
    public void Attach(IEnumerable<MethodBase> targets)
    {
        lock (ActiveLock)
        {
            if (active != null)
                throw new BridgeCommandException("BUSY", "Another measurement (perf.* or pawn.thinkTrace) is running.");
            active = this;
        }

        var prefix = new HarmonyMethod(typeof(MethodTimer), nameof(TimingPrefix)) { priority = Priority.First };
        var finalizer = new HarmonyMethod(typeof(MethodTimer), nameof(TimingFinalizer)) { priority = Priority.Last };
        try
        {
            foreach (var method in targets.Distinct())
            {
                if (method.IsAbstract || method.ContainsGenericParameters || method.GetMethodBody() == null) continue;
                try
                {
                    harmony.Patch(method, prefix: prefix, finalizer: finalizer);
                    wrapped.Add(method);
                    stats[method] = new Stat();
                }
                catch (Exception ex)
                {
                    FailedCount++;
                    if (failures.Count < 10) failures.Add($"{method.DeclaringType?.FullName}.{method.Name}: {ex.GetType().Name}");
                }
            }
            attached = true;
        }
        catch
        {
            Detach();
            throw;
        }
    }

    /// <summary>Removes every patch this timer added. Safe to call more than once.</summary>
    public void Detach()
    {
        if (attached)
        {
            attached = false;
            foreach (var m in wrapped)
            {
                try { harmony.Unpatch(m, HarmonyPatchType.All, harmonyId); } catch { }
            }
        }
        lock (ActiveLock)
        {
            if (active == this) active = null;
        }
        frames?.Clear();
    }

    private static void TimingPrefix()
    {
        var timer = active;
        if (timer == null || Environment.CurrentManagedThreadId != timer.mainThreadId) return;
        var stack = frames ??= new Stack<Frame>(16);
        stack.Push(new Frame
        {
            Start = Stopwatch.GetTimestamp(),
            StartBytes = GC.GetAllocatedBytesForCurrentThread()
        });
    }

    private static void TimingFinalizer(MethodBase __originalMethod)
    {
        var timer = active;
        if (timer == null || Environment.CurrentManagedThreadId != timer.mainThreadId || frames == null || frames.Count == 0) return;
        long endTicks = Stopwatch.GetTimestamp();
        long endBytes = GC.GetAllocatedBytesForCurrentThread();
        var frame = frames.Pop();
        long elapsed = Math.Max(0L, endTicks - frame.Start);
        long allocBytes = Math.Max(0L, endBytes - frame.StartBytes);
        if (frames.Count > 0)
        {
            var parent = frames.Pop();
            parent.ChildTicks += elapsed;
            parent.ChildBytes += allocBytes;
            frames.Push(parent);
        }
        if (timer.stats.TryGetValue(__originalMethod, out var stat))
        {
            stat.InclusiveTicks += elapsed;
            stat.SelfTicks += Math.Max(0L, elapsed - frame.ChildTicks);
            stat.InclusiveBytes += allocBytes;
            stat.SelfBytes += Math.Max(0L, allocBytes - frame.ChildBytes);
            stat.Calls++;
            if (elapsed > stat.MaxInclusiveTicks) stat.MaxInclusiveTicks = elapsed;
        }
    }

    public static string Describe(MethodBase m) => (m.DeclaringType?.FullName ?? "?") + "." + m.Name;
}
