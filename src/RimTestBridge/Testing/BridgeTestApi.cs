using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using SolarWeb.RimTestBridge.Core;
using Verse;

namespace SolarWeb.RimTestBridge.Testing;

/// <summary>
/// Marks an in-game test. Signature: <c>void Name(BridgeTestContext t)</c>, or a coroutine
/// <c>IEnumerator Name(BridgeTestContext t)</c> that yields waits (<c>t.Ticks(250)</c>,
/// <c>t.Frames(1)</c>, <c>t.Until(() =&gt; cond, maxTicks)</c>, or <c>null</c> for one frame).
/// Static, or instance on a class with a parameterless constructor (a fresh instance per test).
/// Put tests in an assembly gated by LoadFolders <c>IfModActive="SolarWeb.RimTestBridge"</c>.
/// </summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
public sealed class BridgeTestAttribute : Attribute
{
    /// <summary>Display name; default <c>Type.Method</c>.</summary>
    public string? Name { get; set; }

    public string? Category { get; set; }

    /// <summary>Fail when the test runs longer than this many game ticks (0 = no limit).</summary>
    public int MaxTicks { get; set; }

    /// <summary>Skip (outcome Skipped) when no map is loaded. Default true.</summary>
    public bool RequiresMap { get; set; } = true;

    /// <summary>Fail the test if an error is logged while it runs. Default true.</summary>
    public bool FailOnErrorLog { get; set; } = true;
}

/// <summary>Runs before each [BridgeTest] in the same class (same signature rules).</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class BridgeTestSetUpAttribute : Attribute { }

/// <summary>Runs after each [BridgeTest] in the same class, even when it failed.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class BridgeTestTearDownAttribute : Attribute { }

/// <summary>A test defined in code rather than by attribute (see <see cref="IBridgeTestSuite"/>).</summary>
public sealed class BridgeTestCase
{
    public string Name { get; }
    public string? Category { get; init; }
    public int MaxTicks { get; init; }
    public bool RequiresMap { get; init; } = true;
    public bool FailOnErrorLog { get; init; } = true;
    public Func<BridgeTestContext, IEnumerator?> Body { get; }

    public BridgeTestCase(string name, Func<BridgeTestContext, IEnumerator?> body)
    {
        Name = name;
        Body = body;
    }

    public BridgeTestCase(string name, Action<BridgeTestContext> body)
        : this(name, t => { body(t); return null; }) { }
}

/// <summary>Programmatic test source (data-driven tests). Needs a parameterless constructor.</summary>
public interface IBridgeTestSuite
{
    IEnumerable<BridgeTestCase> GetTests();
}

/// <summary>Thrown by assertions; the test is reported as Failed (other exceptions are Error).</summary>
public sealed class BridgeTestFailure : Exception
{
    public BridgeTestFailure(string message) : base(message) { }
}

/// <summary>Thrown by <see cref="BridgeTestContext.Skip"/>; the test is reported as Skipped (teardown still runs).</summary>
public sealed class BridgeTestSkip : Exception
{
    public BridgeTestSkip(string reason) : base(reason) { }
}

/// <summary>Something a coroutine test yields to wait on. Stepped once per frame on the main thread.</summary>
public abstract class BridgeTestWait
{
    /// <summary>Returns true when the wait is over.</summary>
    public abstract bool Step(BridgeTestContext t);
}

/// <summary>Handed to every test: the map, waits, assertions, logging and command invocation.</summary>
public sealed class BridgeTestContext
{
    private readonly CommandContext command;
    internal readonly List<string> Messages = new();
    internal int TicksStepped;
    internal int MaxTicksPerFrame = 250;

    internal BridgeTestContext(CommandContext command, string testName)
    {
        this.command = command;
        TestName = testName;
    }

    public string TestName { get; }

    /// <summary>The current map (null when none is loaded).</summary>
    public Map? Map => Find.CurrentMap;

    public Map RequireMap => Find.CurrentMap ?? throw new BridgeTestFailure("No map is loaded.");

    /// <summary>Game ticks this test has stepped so far.</summary>
    public int TicksElapsed => TicksStepped;

    public void Log(string message) => Messages.Add($"[tick {Find.TickManager?.TicksGame}] {message}");

    /// <summary>Runs any synchronous bridge command and returns its JSON result.</summary>
    public JsonElement Invoke(string commandName, object? parameters = null) => command.InvokeCommand(commandName, parameters);

    // ---- waits ---------------------------------------------------------------------------------

    /// <summary>Steps exactly <paramref name="ticks"/> game ticks (deterministically, while paused).</summary>
    public BridgeTestWait Ticks(int ticks) => new TickWait(ticks);

    /// <summary>Waits <paramref name="frames"/> rendered frames without ticking the game.</summary>
    public BridgeTestWait Frames(int frames = 1) => new FrameWait(frames);

    /// <summary>Steps ticks until <paramref name="condition"/> holds; fails after <paramref name="maxTicks"/>.</summary>
    public BridgeTestWait Until(Func<bool> condition, int maxTicks, string? description = null, int checkEvery = 1) =>
        new UntilWait(condition, maxTicks, Math.Max(1, checkEvery), description);

    // ---- assertions ----------------------------------------------------------------------------

    public void Assert(bool condition, string message)
    {
        if (!condition) throw new BridgeTestFailure(message);
    }

    public void AreEqual<T>(T expected, T actual, string? message = null)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new BridgeTestFailure($"{message ?? "Values differ"}: expected <{expected}>, got <{actual}>.");
    }

    public void AreClose(double expected, double actual, double tolerance, string? message = null)
    {
        if (Math.Abs(expected - actual) > tolerance)
            throw new BridgeTestFailure($"{message ?? "Values differ"}: expected {expected} ± {tolerance}, got {actual}.");
    }

    public void InRange(double actual, double min, double max, string? message = null)
    {
        if (actual < min || actual > max)
            throw new BridgeTestFailure($"{message ?? "Value out of range"}: {actual} not in [{min}, {max}].");
    }

    public T NotNull<T>(T? value, string? message = null) where T : class =>
        value ?? throw new BridgeTestFailure(message ?? $"Expected a {typeof(T).Name}, got null.");

    public void Fail(string message) => throw new BridgeTestFailure(message);

    /// <summary>Stops the test with outcome Skipped, e.g. when an optional mod it covers is not active.</summary>
    public void Skip(string reason) => throw new BridgeTestSkip(reason);

    /// <summary>Skips the test unless every listed mod (packageId) is active.</summary>
    public void RequireMods(params string[] packageIds)
    {
        var missing = packageIds.Where(id => !ModsConfig.IsActive(id)).ToList();
        if (missing.Count > 0) Skip("Requires inactive mod(s): " + string.Join(", ", missing));
    }

    internal void StepTick()
    {
        Find.TickManager.DoSingleTick();
        TicksStepped++;
    }

    private sealed class TickWait : BridgeTestWait
    {
        private int remaining;
        public TickWait(int ticks) { remaining = Math.Max(0, ticks); }

        public override bool Step(BridgeTestContext t)
        {
            if (Find.TickManager == null) throw new BridgeTestFailure("Cannot step ticks: no game is running.");
            int n = Math.Min(remaining, t.MaxTicksPerFrame);
            for (int i = 0; i < n; i++) t.StepTick();
            remaining -= n;
            return remaining <= 0;
        }
    }

    private sealed class FrameWait : BridgeTestWait
    {
        private int remaining;
        public FrameWait(int frames) { remaining = Math.Max(1, frames); }
        public override bool Step(BridgeTestContext t) => --remaining <= 0;
    }

    private sealed class UntilWait : BridgeTestWait
    {
        private readonly Func<bool> condition;
        private readonly int maxTicks;
        private readonly int checkEvery;
        private readonly string? description;
        private int stepped;
        private bool checkedFirst;

        public UntilWait(Func<bool> condition, int maxTicks, int checkEvery, string? description)
        {
            this.condition = condition;
            this.maxTicks = maxTicks;
            this.checkEvery = checkEvery;
            this.description = description;
        }

        public override bool Step(BridgeTestContext t)
        {
            if (!checkedFirst) { checkedFirst = true; if (condition()) return true; }
            for (int i = 0; i < t.MaxTicksPerFrame && stepped < maxTicks; i++)
            {
                t.StepTick();
                stepped++;
                if (stepped % checkEvery == 0 && condition()) return true;
            }
            if (stepped >= maxTicks)
            {
                if (condition()) return true;
                throw new BridgeTestFailure($"Condition {(description != null ? $"'{description}' " : "")}not met within {maxTicks} ticks.");
            }
            return false;
        }
    }
}
