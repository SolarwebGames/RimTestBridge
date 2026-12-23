using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using SolarWeb.RimTestBridge.Core;
using Verse;
using static SolarWeb.RimTestBridge.Core.BridgeParam;

namespace SolarWeb.RimTestBridge.Testing;

/// <summary>A discovered in-game test.</summary>
public sealed class DiscoveredTest
{
    public required string Name { get; init; }
    public string? Category { get; init; }
    public required string Source { get; init; }
    public int MaxTicks { get; init; }
    public bool RequiresMap { get; init; } = true;
    public bool FailOnErrorLog { get; init; } = true;

    /// <summary>Creates the per-test steps: setups, body, teardowns. Each may return a coroutine.</summary>
    internal Func<BridgeTestContext, (List<Func<IEnumerator?>> setUp, Func<IEnumerator?> body, List<Func<IEnumerator?>> tearDown)> Build { get; init; } = null!;
}

/// <summary>Finds [BridgeTest] methods and IBridgeTestSuite classes in assemblies that reference the bridge.</summary>
public static class BridgeTestDiscovery
{
    private static List<DiscoveredTest> tests = new();
    private static readonly List<string> problems = new();

    public static IReadOnlyList<DiscoveredTest> Tests => tests;
    public static IReadOnlyList<string> Problems => problems;

    public static void Discover()
    {
        var found = new List<DiscoveredTest>();
        problems.Clear();
        string bridgeName = typeof(BridgeTestAttribute).Assembly.GetName().Name!;
        var assemblies = AppDomain.CurrentDomain.GetAssemblies()
            .Where(a => !a.IsDynamic && (a == typeof(BridgeTestAttribute).Assembly || a.GetReferencedAssemblies().Any(r => r.Name == bridgeName)));

        foreach (Assembly asm in assemblies)
        {
            Type[] types;
            try { types = asm.GetTypes(); }
            catch (ReflectionTypeLoadException ex) { types = ex.Types.Where(t => t != null).ToArray()!; }

            foreach (Type type in types)
            {
                try { DiscoverType(type, found); }
                catch (Exception ex) { problems.Add($"{type.FullName}: {ex.Message}"); }
            }
        }
        tests = found.OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static void DiscoverType(Type type, List<DiscoveredTest> found)
    {
        const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly;
        string source = type.Assembly.GetName().Name ?? "?";

        if (!type.IsAbstract && typeof(IBridgeTestSuite).IsAssignableFrom(type) && type.GetConstructor(Type.EmptyTypes) != null)
        {
            var suite = (IBridgeTestSuite)Activator.CreateInstance(type)!;
            foreach (var tc in suite.GetTests())
            {
                var captured = tc;
                found.Add(new DiscoveredTest
                {
                    Name = $"{type.Name}.{tc.Name}",
                    Category = tc.Category,
                    Source = source,
                    MaxTicks = tc.MaxTicks,
                    RequiresMap = tc.RequiresMap,
                    FailOnErrorLog = tc.FailOnErrorLog,
                    Build = ctx => (new List<Func<IEnumerator?>>(), () => captured.Body(ctx), new List<Func<IEnumerator?>>())
                });
            }
        }

        var methods = type.GetMethods(flags);
        var testMethods = methods.Where(m => m.GetCustomAttribute<BridgeTestAttribute>() != null).ToList();
        if (testMethods.Count == 0) return;
        var setUps = methods.Where(m => m.GetCustomAttribute<BridgeTestSetUpAttribute>() != null).ToList();
        var tearDowns = methods.Where(m => m.GetCustomAttribute<BridgeTestTearDownAttribute>() != null).ToList();

        foreach (var m in testMethods.Concat(setUps).Concat(tearDowns))
            Validate(m);

        foreach (MethodInfo m in testMethods)
        {
            var attr = m.GetCustomAttribute<BridgeTestAttribute>()!;
            var method = m;
            found.Add(new DiscoveredTest
            {
                Name = attr.Name ?? $"{type.Name}.{m.Name}",
                Category = attr.Category,
                Source = source,
                MaxTicks = attr.MaxTicks,
                RequiresMap = attr.RequiresMap,
                FailOnErrorLog = attr.FailOnErrorLog,
                Build = ctx =>
                {
                    object? instance = NeedsInstance(method, setUps, tearDowns) ? Activator.CreateInstance(type) : null;
                    return (setUps.Select(s => Bind(s, instance, ctx)).ToList(), Bind(method, instance, ctx), tearDowns.Select(s => Bind(s, instance, ctx)).ToList());
                }
            });
        }
    }

    private static bool NeedsInstance(MethodInfo m, List<MethodInfo> setUps, List<MethodInfo> tearDowns) =>
        !m.IsStatic || setUps.Any(s => !s.IsStatic) || tearDowns.Any(s => !s.IsStatic);

    private static void Validate(MethodInfo m)
    {
        var ps = m.GetParameters();
        bool okParams = ps.Length == 0 || (ps.Length == 1 && ps[0].ParameterType == typeof(BridgeTestContext));
        bool okReturn = m.ReturnType == typeof(void) || typeof(IEnumerator).IsAssignableFrom(m.ReturnType) || typeof(IEnumerable).IsAssignableFrom(m.ReturnType);
        if (!okParams || !okReturn)
            throw new InvalidOperationException($"{m.Name} must be void/IEnumerator Name(BridgeTestContext t).");
        if (!m.IsStatic && m.DeclaringType!.GetConstructor(Type.EmptyTypes) == null)
            throw new InvalidOperationException($"{m.DeclaringType.Name} needs a parameterless constructor for instance test {m.Name}.");
    }

    private static Func<IEnumerator?> Bind(MethodInfo m, object? instance, BridgeTestContext ctx) => () =>
    {
        object?[] args = m.GetParameters().Length == 1 ? new object?[] { ctx } : Array.Empty<object?>();
        object? ret;
        try { ret = m.Invoke(m.IsStatic ? null : instance, args); }
        catch (TargetInvocationException tie) when (tie.InnerException != null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(tie.InnerException).Throw();
            throw;
        }
        return ret switch
        {
            IEnumerator e => e,
            IEnumerable en => en.GetEnumerator(),
            _ => null
        };
    };
}

/// <summary><c>tests.list</c> / <c>tests.run</c>.</summary>
internal static class TestRunnerCommands
{
    public static void Register(BridgeCommandRegistry registry)
    {
        registry.Register("tests.list", "Lists discovered in-game tests ([BridgeTest] methods and IBridgeTestSuite cases), optionally filtered.", ctx =>
        {
            if (ctx.GetBool("rediscover", false)) BridgeTestDiscovery.Discover();
            var selected = Select(ctx.GetString("filter"), ctx.GetString("category"));
            return new
            {
                count = selected.Count,
                tests = selected.Select(t => new { name = t.Name, category = t.Category, source = t.Source, requiresMap = t.RequiresMap, maxTicks = t.MaxTicks }).ToList(),
                problems = BridgeTestDiscovery.Problems
            };
        }, Str("filter", "Name substring."), Str("category", "Exact category."), Bool("rediscover", "Scan assemblies again."));

        registry.RegisterAsync("tests.run", "Runs in-game tests on the main thread, one after another; progress streams on the 'tests' topic. Returns per-test outcome (Passed/Failed/Error/Skipped), message, ticks and duration.", ctx =>
        {
            var selected = Select(ctx.GetString("filter"), ctx.GetString("category"));
            if (ctx.GetString("name") is { Length: > 0 } exact)
                selected = BridgeTestDiscovery.Tests.Where(t => string.Equals(t.Name, exact, StringComparison.OrdinalIgnoreCase)).ToList();
            if (selected.Count == 0) throw new BridgeCommandException("NO_TESTS", "No in-game tests match.");
            return new RunContinuation(ctx, selected, ctx.GetBool("stopOnFailure", false), Math.Max(1, ctx.GetInt("maxTicksPerFrame", 250)!.Value))
            {
                ScreenshotOnFailure = ctx.GetBool("screenshotOnFailure", true)
            };
        }, Str("name", "Exact test name."), Str("filter", "Name substring."), Str("category", "Exact category."),
           Bool("stopOnFailure", "Skip the rest after the first failure."), Int("maxTicksPerFrame", "Ticks per frame for waits (default 250)."),
           Bool("screenshotOnFailure", "Save a screenshot of each failing test under SaveData/RimTestBridge/TestArtifacts (default true)."));
    }

    private static List<DiscoveredTest> Select(string? filter, string? category) =>
        BridgeTestDiscovery.Tests
            .Where(t => filter == null || t.Name.Contains(filter, StringComparison.OrdinalIgnoreCase))
            .Where(t => category == null || string.Equals(t.Category, category, StringComparison.OrdinalIgnoreCase))
            .ToList();

    public sealed class TestResult
    {
        public string name { get; init; } = "";
        public string? category { get; init; }
        public string outcome { get; set; } = "Passed";
        public string? message { get; set; }
        public string? stackTrace { get; set; }
        public double durationMs { get; set; }
        public int ticks { get; set; }
        public List<string>? log { get; set; }
        public List<string>? errors { get; set; }
        public string? screenshot { get; set; }
    }

    private sealed class RunContinuation : ICancellableContinuation
    {
        private readonly CommandContext ctx;
        private readonly List<DiscoveredTest> queue;
        private readonly bool stopOnFailure;
        private readonly int maxTicksPerFrame;
        private readonly List<TestResult> results = new();
        private readonly Stopwatch runClock = Stopwatch.StartNew();

        private int index = -1;
        private DiscoveredTest? current;
        private BridgeTestContext? tctx;
        private TestResult? result;
        private Stopwatch? clock;
        private long logSeq;
        private readonly Queue<Func<IEnumerator?>> phases = new();
        private readonly List<Func<IEnumerator?>> tearDowns = new();
        private bool inTearDown;
        private readonly Stack<IEnumerator> coroutine = new();
        private BridgeTestWait? wait;
        private bool anyFailed;

        public bool ScreenshotOnFailure { get; init; } = true;
        private int pendingScreenshots;
        private int waitedForScreenshots;

        public RunContinuation(CommandContext ctx, List<DiscoveredTest> queue, bool stopOnFailure, int maxTicksPerFrame)
        {
            this.ctx = ctx;
            this.queue = queue;
            this.stopOnFailure = stopOnFailure;
            this.maxTicksPerFrame = maxTicksPerFrame;
            if (Find.TickManager != null) Find.TickManager.CurTimeSpeed = TimeSpeed.Paused;
            Publish(new { @event = "runStarted", count = queue.Count, tests = queue.Select(q => q.Name).ToList() });
        }

        private static void Publish(object payload) => BridgeEvents.Hub?.Publish(BridgeEventHub.TopicTests, payload);

        public bool Step(out object? output)
        {
            var frame = Stopwatch.StartNew();
            // Several quick tests can finish in one frame; long ones yield.
            while (frame.ElapsedMilliseconds < 50)
            {
                if (current == null && !StartNext())
                {
                    // Failure screenshots are written a frame or two later; wait for them (up to ~5 s).
                    if (pendingScreenshots > 0 && waitedForScreenshots++ < 300) break;
                    output = Summary();
                    Publish(new { @event = "runFinished", summary = output });
                    return true;
                }
                if (!Advance()) break;
            }
            output = null;
            return false;
        }

        private bool StartNext()
        {
            index++;
            if (index >= queue.Count) return false;
            current = queue[index];
            result = new TestResult { name = current.Name, category = current.Category };
            Publish(new { @event = "testStarted", name = current.Name, index, total = queue.Count });

            if (stopOnFailure && anyFailed)
            {
                result.outcome = "Skipped";
                result.message = "Skipped after an earlier failure.";
                FinishCurrent();
                return true;
            }
            if (current.RequiresMap && (Current.ProgramState != ProgramState.Playing || Find.CurrentMap == null))
            {
                result.outcome = "Skipped";
                result.message = "Requires a loaded map.";
                FinishCurrent();
                return true;
            }

            tctx = new BridgeTestContext(ctx, current.Name) { MaxTicksPerFrame = maxTicksPerFrame };
            clock = Stopwatch.StartNew();
            logSeq = ctx.LogBuffer.LatestSeq;
            phases.Clear();
            tearDowns.Clear();
            coroutine.Clear();
            wait = null;
            inTearDown = false;
            try
            {
                var (setUp, body, tearDown) = current.Build(tctx);
                foreach (var s in setUp) phases.Enqueue(s);
                phases.Enqueue(body);
                tearDowns.AddRange(tearDown);
            }
            catch (Exception ex)
            {
                Record(ex);
                FinishCurrent();
            }
            return true;
        }

        /// <summary>Runs the current test until it must wait for a later frame. False = yield the frame.</summary>
        private bool Advance()
        {
            if (current == null) return true;
            try
            {
                while (true)
                {
                    if (current.MaxTicks > 0 && tctx!.TicksStepped > current.MaxTicks)
                        throw new BridgeTestFailure($"Exceeded MaxTicks ({current.MaxTicks}).");

                    if (wait != null)
                    {
                        if (!wait.Step(tctx!)) return false;
                        wait = null;
                    }

                    if (coroutine.Count > 0)
                    {
                        var top = coroutine.Peek();
                        if (!top.MoveNext()) { coroutine.Pop(); continue; }
                        switch (top.Current)
                        {
                            case null: return false; // next frame
                            case BridgeTestWait w: wait = w; continue;
                            case IEnumerator nested: coroutine.Push(nested); continue;
                            case IEnumerable nestedEn: coroutine.Push(nestedEn.GetEnumerator()); continue;
                            default: return false;
                        }
                    }

                    if (phases.Count > 0)
                    {
                        IEnumerator? e = phases.Dequeue()();
                        if (e != null) coroutine.Push(e);
                        continue;
                    }

                    if (!inTearDown)
                    {
                        CheckErrorLog();
                        BeginTearDown();
                        continue;
                    }

                    FinishCurrent();
                    return true;
                }
            }
            catch (Exception ex)
            {
                Record(ex);
                coroutine.Clear();
                wait = null;
                phases.Clear();
                if (!inTearDown)
                {
                    BeginTearDown();
                    return true;
                }
                FinishCurrent();
                return true;
            }
        }

        private void BeginTearDown()
        {
            inTearDown = true;
            foreach (var t in tearDowns) phases.Enqueue(t);
        }

        private void CheckErrorLog()
        {
            if (current!.FailOnErrorLog && result!.outcome == "Passed")
            {
                var errors = ctx.LogBuffer.GetSince(logSeq, "Error");
                if (errors.Count > 0)
                {
                    result.outcome = "Failed";
                    result.message = $"{errors.Count} error(s) logged: {errors[0].Message}";
                }
            }
        }

        private void Record(Exception ex)
        {
            if (result!.outcome != "Passed") return; // keep the first failure
            result.outcome = ex switch
            {
                BridgeTestSkip => "Skipped",
                BridgeTestFailure => "Failed",
                _ => "Error"
            };
            result.message = ex.Message;
            result.stackTrace = ex is BridgeTestFailure or BridgeTestSkip ? null : ex.ToString();
        }

        private void FinishCurrent()
        {
            if (clock != null) result!.durationMs = Math.Round(clock.Elapsed.TotalMilliseconds, 2);
            result!.ticks = tctx?.TicksStepped ?? 0;
            result.log = tctx?.Messages.Count > 0 ? tctx.Messages.ToList() : null;
            var errs = ctx.LogBuffer.GetSince(logSeq, "Error");
            result.errors = errs.Count > 0 ? errs.Take(10).Select(e => e.Message).ToList() : null;
            if (result.outcome is "Failed" or "Error")
            {
                anyFailed = true;
                if (ScreenshotOnFailure) RequestFailureScreenshot(result);
            }
            results.Add(result);
            Publish(new { @event = "testFinished", result });
            current = null;
            tctx = null;
            clock = null;
        }

        private void RequestFailureScreenshot(TestResult r)
        {
            try
            {
                string safe = new string(r.name.Select(c => char.IsLetterOrDigit(c) || c is '.' or '_' or '-' ? c : '_').ToArray());
                string path = System.IO.Path.Combine(GenFilePaths.SaveDataFolderPath, "RimTestBridge", "TestArtifacts", $"{safe}_{DateTime.Now:yyyyMMdd_HHmmss}.png");
                r.screenshot = path;
                pendingScreenshots++;
                ScreenshotService.Request((bytes, error) =>
                {
                    pendingScreenshots--;
                    if (bytes == null) r.screenshot = null;
                }, path);
            }
            catch { r.screenshot = null; }
        }

        private object Summary() => new
        {
            total = results.Count,
            passed = results.Count(r => r.outcome == "Passed"),
            failed = results.Count(r => r.outcome == "Failed"),
            errors = results.Count(r => r.outcome == "Error"),
            skipped = results.Count(r => r.outcome == "Skipped"),
            durationMs = Math.Round(runClock.Elapsed.TotalMilliseconds, 1),
            results
        };

        public void OnCancelled() => Publish(new { @event = "runCancelled", completed = results.Count });
    }
}
