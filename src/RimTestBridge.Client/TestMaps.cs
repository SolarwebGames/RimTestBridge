using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SolarWeb.RimTestBridge.Client;

/// <summary>
/// What a test's fresh map should be. Defaults give a small vanilla surface map from a fixed seed, so
/// every test starts from the same ground and loads in a few seconds.
/// </summary>
public sealed record TestMapOptions
{
    /// <summary>Default edge length: small maps load in ~3-5 s (a 150 map takes ~30 s).</summary>
    public const int DefaultSize = 50;

    /// <summary>Default world seed. Fixed so map content (biome, terrain, wildlife) is the same every run.</summary>
    public const string DefaultSeed = "rimtestbridge";

    public int Size { get; init; } = DefaultSize;
    /// <summary>ScenarioDef defName; null for vanilla quick-test (Crashlanded).</summary>
    public string? Scenario { get; init; }
    /// <summary>BiomeDef defName for the map's tile; null to let the seed decide.</summary>
    public string? Biome { get; init; }
    public string? Seed { get; init; } = DefaultSeed;
    public string? Storyteller { get; init; }
    public string? Difficulty { get; init; }
    /// <summary>Leave the game paused after load (the usual case for stepped tests).</summary>
    public bool Paused { get; init; } = true;
    /// <summary>
    /// Let the test run on the previous test's map, wiped back to its baseline, when that map has the
    /// same <see cref="Signature"/>. Only scenario-free maps are reused: a scenario's generated content
    /// is what its tests are about, and a wipe would remove it.
    /// </summary>
    public bool Reuse { get; init; } = true;

    /// <summary>
    /// Also wipe-reuse a scenario map (normally never reused). Only for tests that build their own rig and
    /// need nothing the scenario put on the map: the wipe destroys every thing (starting pawns, kit, a
    /// station hull) and leaves world state (planet, factions, quests) as the previous test left it.
    /// </summary>
    public bool ReuseScenario { get; init; }

    /// <summary>
    /// Save the freshly generated game as a snapshot, and whenever this signature needs a new game again
    /// (first use, or the previous test replaced the game), restore that snapshot instead of generating the
    /// world and map. A restore brings back everything (world, planet, quests, scenario things), so the test
    /// sees what a fresh generation gives; a wipe-reused map then captures its baseline from the restored
    /// game. Set by the caller when more than one test shares the signature.
    /// </summary>
    public bool Snapshot { get; init; }

    /// <summary>
    /// Tells apart maps generated the same way but prepared differently (say, without the session's
    /// after-created hook), so they never share a wiped map or a snapshot. Null for the usual preparation.
    /// </summary>
    public string? Variant { get; init; }

    /// <summary>Everything that decides what map gets generated; equal signatures give the same map.</summary>
    public string Signature => $"{Size}|{Scenario}|{Biome}|{Seed}|{Storyteller}|{Difficulty}" + (Variant != null ? $"|{Variant}" : "");

    internal bool Reusable => Reuse && (Scenario == null || ReuseScenario);
}

/// <summary>How <see cref="TestMapExtensions.PrepareTestMapAsync"/> got the test its map.</summary>
/// <param name="Reused">The previous test's map, wiped back to its baseline.</param>
/// <param name="Restored">A snapshot of an earlier test's freshly generated game with the same signature.</param>
public sealed record TestMapResult(bool Reused, JsonElement Reset, TimeSpan Elapsed, bool Restored = false)
{
    /// <summary>"reused", "restored" or "fresh".</summary>
    public string Kind => Reused ? "reused" : Restored ? "restored" : "fresh";
}

public static class TestMapExtensions
{
    // Signature of the reusable map the last PrepareTestMapAsync left loaded; null when none.
    private static string? lastReusableSignature;

    /// <summary>
    /// Gets a test its map. A scenario-free map with the same signature as the last one is wiped back to
    /// its baseline (map.resetForTest) instead of regenerated; anything else gets a brand-new game, with
    /// randomness sources turned off (game.isolation) and, when reusable, its baseline captured and the
    /// same wipe applied, so the first test on a map sees exactly what later ones do. With
    /// <see cref="TestMapOptions.Snapshot"/> set, the brand-new game is saved once as generated and restored
    /// from that snapshot whenever the same signature needs a new game again. Every path ends with
    /// the clock at the map's baseline tick and Verse.Rand seeded with <paramref name="seed"/>.
    /// <paramref name="afterCreated"/> runs once per generated map, before its baseline is captured (so what
    /// it sets up, such as unlocked research, survives every wipe); <paramref name="afterReset"/> runs after
    /// every wipe, for mod state the vanilla wipe cannot see.
    /// <paramref name="afterRestored"/> runs after a snapshot restore, for state afterCreated set that saves do not keep.
    /// </summary>
    public static async Task<TestMapResult> PrepareTestMapAsync(this RimBridgeClient client, TestMapOptions? options = null,
        int seed = 0, Func<Task>? afterCreated = null, Func<Task>? afterReset = null, Func<Task>? afterRestored = null,
        CancellationToken ct = default)
    {
        options ??= new TestMapOptions();
        var sw = System.Diagnostics.Stopwatch.StartNew();

        if (options.Reusable && lastReusableSignature == options.Signature)
        {
            try
            {
                await client.WaitUntilPlayingAsync(TimeSpan.FromSeconds(60), ct).ConfigureAwait(false);
                await client.InvokeAsync("time.pause", ct: ct).ConfigureAwait(false);
                var reset = await client.InvokeAsync("map.resetForTest", new { seed }, ct: ct).ConfigureAwait(false);
                if (afterReset != null) await afterReset().ConfigureAwait(false);
                await SeedLastAsync(client, seed, ct).ConfigureAwait(false);
                return new TestMapResult(true, reset, sw.Elapsed);
            }
            catch (RimBridgeException ex) when (ex.Code == "NO_BASELINE")
            {
                // Another test started its own game since: fall through to a fresh map.
            }
        }

        lastReusableSignature = null;
        string snapshotName = SnapshotName(options);
        JsonElement result = default;
        bool restored = false;
        if (options.Snapshot && snapshotsTaken.Contains(snapshotName))
        {
            try
            {
                await client.WaitUntilReadyAsync(TimeSpan.FromSeconds(120), ct).ConfigureAwait(false);
                result = await client.InvokeAsync("game.restore", new { name = snapshotName, pause = true, seed }, 180_000, ct).ConfigureAwait(false);
                await client.WaitUntilPlayingAsync(TimeSpan.FromSeconds(120), ct).ConfigureAwait(false);
                await client.InvokeAsync("game.isolation", new { all = false }, ct: ct).ConfigureAwait(false);
                if (afterRestored != null) await afterRestored().ConfigureAwait(false);
                restored = true;
            }
            catch (RimBridgeException ex) when (ex.Code is "SNAPSHOT_NOT_FOUND" or "LOAD_FAILED")
            {
                // Deleted or unloadable since it was taken: generate the map again and re-snapshot it.
                snapshotsTaken.Remove(snapshotName);
            }
        }

        if (!restored)
        {
            // Before generation too: some switches (pregnancy) act while the starting pawns are generated.
            await client.InvokeAsync("game.isolation", new { all = false }, ct: ct).ConfigureAwait(false);
            await client.NewTestMapAsync(options, ct: ct).ConfigureAwait(false);
            await client.InvokeAsync("game.isolation", new { all = false }, ct: ct).ConfigureAwait(false);
            if (afterCreated != null) await afterCreated().ConfigureAwait(false);
            if (options.Snapshot)
            {
                // Taken after afterCreated (research unlocked, settled, paused), before any baseline or wipe,
                // so a restore gives exactly the game this generation produced.
                await client.InvokeAsync("game.snapshot", new { name = snapshotName }, 120_000, ct).ConfigureAwait(false);
                snapshotsTaken.Add(snapshotName);
            }
        }

        if (options.Reusable)
        {
            await client.InvokeAsync("map.captureBaseline", ct: ct).ConfigureAwait(false);
            result = await client.InvokeAsync("map.resetForTest", new { seed }, ct: ct).ConfigureAwait(false);
            if (afterReset != null) await afterReset().ConfigureAwait(false);
            lastReusableSignature = options.Signature;
        }
        await SeedLastAsync(client, seed, ct).ConfigureAwait(false);
        return new TestMapResult(false, result, sw.Elapsed, Restored: restored);
    }

    // Seeded last, after every hook: how many draws a reset or a mod hook makes can depend on what the
    // previous test left behind, so seeding any earlier would let that leak into the test's random stream.
    private static Task SeedLastAsync(RimBridgeClient client, int seed, CancellationToken ct) =>
        client.InvokeAsync("game.seed", new { seed }, ct: ct);

    /// <summary>Forget the reusable map, so the next <see cref="PrepareTestMapAsync"/> generates a new one.</summary>
    public static void InvalidateReusableMap() => lastReusableSignature = null;

    // Snapshots this process took. Only these are restored: a file left by an earlier run may come from
    // another build of the mods under test, so every run generates each map once before restoring it.
    private static readonly System.Collections.Generic.HashSet<string> snapshotsTaken = new(StringComparer.Ordinal);

    private static string SnapshotName(TestMapOptions options)
    {
        unchecked
        {
            uint h = 2166136261;
            foreach (char c in options.Signature) { h ^= c; h *= 16777619; }
            return $"testmap_{h:x8}";
        }
    }

    /// <summary>
    /// Starts a brand-new game on a fresh map, discarding the previous game, maps and world, so nothing a
    /// previous test built, spawned or changed can leak in. Waits until the game is idle first (a game
    /// still loading rejects a new one with BUSY), retries once on BUSY or a timed-out load, and returns
    /// with the game paused when <see cref="TestMapOptions.Paused"/> is set.
    /// </summary>
    public static async Task<JsonElement> NewTestMapAsync(this RimBridgeClient client, TestMapOptions? options = null,
        int timeoutMs = 180_000, CancellationToken ct = default)
    {
        options ??= new TestMapOptions();
        var args = new
        {
            mapSize = options.Size,
            seed = options.Seed,
            scenario = options.Scenario,
            biome = options.Biome,
            storyteller = options.Storyteller,
            difficulty = options.Difficulty,
            pauseOnLoad = options.Paused,
        };

        for (int attempt = 0; ; attempt++)
        {
            await client.WaitUntilReadyAsync(TimeSpan.FromSeconds(120), ct).ConfigureAwait(false);
            try
            {
                var result = await client.InvokeAsync("game.quickTest", args, timeoutMs, ct).ConfigureAwait(false);
                await client.WaitUntilPlayingAsync(TimeSpan.FromSeconds(120), ct).ConfigureAwait(false);
                if (options.Paused) await client.InvokeAsync("time.pause", ct: ct).ConfigureAwait(false);
                return result;
            }
            catch (RimBridgeException ex) when (attempt == 0 && (ex.Code == "BUSY" || ex.Code == "TIMEOUT"))
            {
                // A previous load is still running: let it finish, then start ours.
                await client.WaitUntilPlayingAsync(TimeSpan.FromSeconds(180), ct).ConfigureAwait(false);
            }
        }
    }
}
