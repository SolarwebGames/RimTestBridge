using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using NUnit.Framework;
using NUnit.Framework.Interfaces;
using SolarWeb.RimTestBridge.Client;

namespace SolarWeb.RimTestBridge.NUnit;

/// <summary>
/// Session wiring for <see cref="FreshMapPerTestAttribute"/>: the client to drive and an optional
/// project hook run after every fresh map (unlocking research, pausing, settling a few ticks).
/// Set both from the test assembly's [SetUpFixture] once the game is connected.
/// </summary>
public static class RimBridgeTestSession
{
    public static Func<RimBridgeClient?> ClientProvider { get; set; } = () => null;

    /// <summary>Runs once per newly generated map, before its baseline is captured.</summary>
    public static Func<RimBridgeClient, TestMapOptions, Task>? AfterMapCreated { get; set; }

    /// <summary>Runs after every wipe (fresh or reused map), before the test body: mod state the vanilla wipe cannot reach.</summary>
    public static Func<RimBridgeClient, TestMapOptions, Task>? AfterMapReset { get; set; }

    /// <summary>
    /// Runs after a map's snapshot is restored in place of generating it, before its baseline is captured:
    /// re-apply whatever <see cref="AfterMapCreated"/> set that a save does not keep.
    /// </summary>
    public static Func<RimBridgeClient, TestMapOptions, Task>? AfterMapRestored { get; set; }

    /// <summary>
    /// Restarts a game that never finished loading a test map (stuck in a long event), so one wedged load
    /// fails one test instead of every test after it. <see cref="ClientProvider"/> must return the new
    /// game's client afterwards. Null: no recovery, the timeout fails the test as before.
    /// </summary>
    public static Func<Task>? RecoverGame { get; set; }

    /// <summary>
    /// Gets a [NoTestMap] test a map whose options depend on its parameters (a [TestCase] biome, a map per
    /// step), the way <see cref="FreshMapPerTestAttribute"/> would: same seeding, snapshot restores when
    /// <see cref="TestMapOptions.Snapshot"/> is set. <paramref name="runHooks"/> false skips
    /// <see cref="AfterMapCreated"/>/<see cref="AfterMapRestored"/>/<see cref="AfterMapReset"/>, giving the game as
    /// generated, and marks the options with Variant "raw" so it never shares a snapshot with a hooked map.
    /// </summary>
    public static Task<TestMapResult> PrepareMapAsync(TestMapOptions options, bool runHooks = true)
    {
        RimBridgeClient client = ClientProvider()
            ?? throw new InvalidOperationException("RimBridgeTestSession.ClientProvider returned no client: set it in the assembly's [SetUpFixture].");
        if (!runHooks) options = options with { Variant = options.Variant ?? "raw" };
        int seed = FreshMapPerTestAttribute.StableHash(TestContext.CurrentContext.Test.FullName);
        return client.PrepareTestMapAsync(options, seed,
            afterCreated: runHooks && AfterMapCreated is { } created ? () => created(client, options) : null,
            afterReset: runHooks && AfterMapReset is { } reset ? () => reset(client, options) : null,
            afterRestored: runHooks && AfterMapRestored is { } restored ? () => restored(client, options) : null);
    }
}

/// <summary>
/// Starts every test on a brand-new game and map (see <see cref="TestMapExtensions.NewTestMapAsync"/>),
/// so no test can see what another built, spawned or changed. Apply once per test assembly:
/// <c>[assembly: FreshMapPerTest]</c>. A test or fixture describes its map with
/// <see cref="TestMapAttribute"/> (method wins over class), or opts out with <see cref="NoTestMapAttribute"/>.
/// </summary>
[AttributeUsage(AttributeTargets.Assembly | AttributeTargets.Class, AllowMultiple = false)]
public sealed class FreshMapPerTestAttribute : Attribute, ITestAction
{
    public ActionTargets Targets => ActionTargets.Test;

    public void BeforeTest(ITest test)
    {
        MethodInfo? method = test.Method?.MethodInfo;
        Type? fixture = test.TypeInfo?.Type;
        if (Has<NoTestMapAttribute>(method) || Has<NoTestMapAttribute>(fixture))
        {
            TestMapExtensions.InvalidateReusableMap(); // it will start its own game
            return;
        }

        RimBridgeClient client = RimBridgeTestSession.ClientProvider()
            ?? throw new InvalidOperationException("RimBridgeTestSession.ClientProvider returned no client: set it in the assembly's [SetUpFixture].");

        TestMapAttribute? map = Get<TestMapAttribute>(method) ?? Get<TestMapAttribute>(fixture);
        TestMapOptions options = map?.ToOptions() ?? new TestMapOptions();
        // Snapshot a non-reused map only when another test will ask for the same one: saving costs a few seconds.
        if (method != null && SignatureUses(method.DeclaringType!.Assembly).TryGetValue(options.Signature, out int uses) && uses > 1)
            options = options with { Snapshot = map?.Snapshot ?? true };

        // NUnit test actions are synchronous; the game round-trip is not.
        int seed = StableHash(test.FullName);
        Task<TestMapResult> Prepare(RimBridgeClient c) => c.PrepareTestMapAsync(options, seed,
            afterCreated: RimBridgeTestSession.AfterMapCreated is { } created ? () => created(c, options) : null,
            afterReset: RimBridgeTestSession.AfterMapReset is { } reset ? () => reset(c, options) : null,
            afterRestored: RimBridgeTestSession.AfterMapRestored is { } restored ? () => restored(c, options) : null);
        TestMapResult result;
        try
        {
            result = Task.Run(() => Prepare(client)).GetAwaiter().GetResult();
        }
        catch (TimeoutException ex) when (RimBridgeTestSession.RecoverGame is { } recover)
        {
            TestContext.Progress.WriteLine($"[RimTestBridge] map for {test.Name} never loaded; restarting the game. {ex.Message}");
            TestMapExtensions.InvalidateReusableMap();
            Task.Run(recover).GetAwaiter().GetResult();
            client = RimBridgeTestSession.ClientProvider()
                ?? throw new InvalidOperationException("RimBridgeTestSession.ClientProvider returned no client after RecoverGame.");
            result = Task.Run(() => Prepare(client)).GetAwaiter().GetResult();
        }

        TestContext.Progress.WriteLine($"[RimTestBridge] {result.Kind} map {options.Size}x{options.Size}" +
            $"{(options.Scenario != null ? $" scenario={options.Scenario}" : "")}{(options.Biome != null ? $" biome={options.Biome}" : "")}" +
            $" in {result.Elapsed.TotalSeconds:F1} s for {test.Name}");
    }

    /// <summary>FNV-1a over the name: the same test always gets the same Rand seed, across runs and machines.</summary>
    internal static int StableHash(string s)
    {
        unchecked
        {
            uint h = 2166136261;
            foreach (char c in s) { h ^= c; h *= 16777619; }
            return (int)h;
        }
    }

    public void AfterTest(ITest test) { }

    private static readonly ConcurrentDictionary<Assembly, Dictionary<string, int>> signatureUses = new();

    /// <summary>
    /// How many tests (each [TestCase] counts) in the assembly start on each map signature, resolved the way
    /// <see cref="BeforeTest"/> resolves it (method [TestMap], else fixture [TestMap], else defaults;
    /// [NoTestMap] tests skipped).
    /// </summary>
    private static Dictionary<string, int> SignatureUses(Assembly assembly) => signatureUses.GetOrAdd(assembly, asm =>
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        Type[] types;
        try { types = asm.GetTypes(); }
        catch (ReflectionTypeLoadException ex) { types = ex.Types.Where(t => t != null).ToArray()!; }
        foreach (Type type in types.Where(t => t.IsClass && !t.IsAbstract))
        {
            if (Has<NoTestMapAttribute>(type)) continue;
            foreach (MethodInfo m in type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static))
            {
                int cases = m.GetCustomAttributes<TestCaseAttribute>(true).Count();
                bool isTest = cases > 0 || Has<TestAttribute>(m) || Has<TestCaseSourceAttribute>(m);
                if (!isTest || Has<NoTestMapAttribute>(m)) continue;
                TestMapAttribute? attr = Get<TestMapAttribute>(m) ?? Get<TestMapAttribute>(type);
                string sig = (attr?.ToOptions() ?? new TestMapOptions()).Signature;
                counts[sig] = counts.GetValueOrDefault(sig) + Math.Max(1, cases);
            }
        }
        return counts;
    });

    private static bool Has<T>(MemberInfo? m) where T : Attribute => m?.GetCustomAttributes<T>(true).Any() == true;
    private static T? Get<T>(MemberInfo? m) where T : Attribute => m?.GetCustomAttributes<T>(true).FirstOrDefault();
}

/// <summary>
/// The fresh map a test (or every test in a fixture) starts on. Unset properties keep the
/// <see cref="TestMapOptions"/> defaults: a small vanilla map from a fixed seed.
/// </summary>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Class, AllowMultiple = false, Inherited = true)]
public sealed class TestMapAttribute : Attribute
{
    public int Size { get; set; } = TestMapOptions.DefaultSize;
    public string? Scenario { get; set; }
    public string? Biome { get; set; }
    public string? Seed { get; set; } = TestMapOptions.DefaultSeed;
    public string? Storyteller { get; set; }
    public string? Difficulty { get; set; }
    public bool Paused { get; set; } = true;
    /// <summary>false forces a freshly generated map instead of the previous test's wiped one.</summary>
    public bool Reuse { get; set; } = true;

    /// <summary>Wipe-reuse this scenario map too (see <see cref="TestMapOptions.ReuseScenario"/>): rig-only tests.</summary>
    public bool ReuseScenario { get; set; }

    /// <summary>
    /// When more than one test in the assembly uses this map's signature, its first generation is saved as a
    /// snapshot and every later new game for it is restored from that snapshot (see
    /// <see cref="TestMapOptions.Snapshot"/>). false always generates it.
    /// </summary>
    public bool Snapshot { get; set; } = true;

    public TestMapOptions ToOptions() => new()
    {
        Size = Size, Scenario = Scenario, Biome = Biome, Seed = Seed,
        Storyteller = Storyteller, Difficulty = Difficulty, Paused = Paused, Reuse = Reuse,
        ReuseScenario = ReuseScenario,
    };
}

/// <summary>
/// The test manages games itself (several maps, a save/load, a custom world) and gets no automatic map.
/// It must still start its own fresh game rather than use whatever is loaded. The next test that wants
/// a reusable map regenerates it.
/// </summary>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Class, AllowMultiple = false, Inherited = true)]
public sealed class NoTestMapAttribute : Attribute { }
