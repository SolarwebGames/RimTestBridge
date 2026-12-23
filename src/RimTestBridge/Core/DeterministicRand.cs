using HarmonyLib;
using Verse;

namespace SolarWeb.RimTestBridge.Core;

/// <summary>
/// Keeps a test's <see cref="Rand"/> sequence free of draws made outside bridge commands.
///
/// <c>map.resetForTest</c> and <c>game.seed</c> seed Rand so a test replays the same rolls. But code
/// that runs once per rendered frame also draws from Rand, and how many frames pass between two bridge
/// commands depends on wall-clock time. Those draws shifted the test's sequence by a different amount
/// each run: after the same reset and seed, spawn.pawn generated a different colonist when it arrived as
/// a separate request a second later. Its backstory, work types and speed then differed from run to
/// run. One run's colonist could not haul, and another walked slower and breathed down its room's O2
/// past an airlock's match tolerance.
///
/// Once armed, the dispatcher saves Rand's state at the end of every frame in which it ran bridge
/// work, and restores it before the next. Frame-time draws in between are discarded. If the game ticked
/// on its own in between (unpaused), the current state is kept: those were real draws.
/// A new game disarms it.
/// </summary>
internal static class DeterministicRand
{
    private static readonly AccessTools.FieldRef<uint> SeedRef = AccessTools.StaticFieldRefAccess<uint>(AccessTools.Field(typeof(Rand), "seed"));
    private static readonly AccessTools.FieldRef<uint> IterationsRef = AccessTools.StaticFieldRefAccess<uint>(AccessTools.Field(typeof(Rand), "iterations"));

    private static bool armed;
    private static bool captured;
    private static Game? game;
    private static int ticksAtCapture;
    private static uint seed;
    private static uint iterations;

    /// <summary>True once a test has seeded Rand in the current game.</summary>
    public static bool Armed => armed;

    /// <summary>Seeds Rand and keeps it fenced from frame-time draws from now on.</summary>
    public static void Seed(uint value)
    {
        SeedRef() = value;
        IterationsRef() = 0u;
        armed = true;
        game = Current.Game;
        Capture();
    }

    public static void Disarm()
    {
        armed = false;
        captured = false;
        game = null;
    }

    /// <summary>Before the dispatcher runs bridge work this frame.</summary>
    public static void BeforeBridgeWork()
    {
        if (!armed) return;
        if (Current.Game == null || !ReferenceEquals(Current.Game, game) || Find.TickManager == null)
        {
            Disarm();
            return;
        }
        if (!captured || Find.TickManager.TicksGame != ticksAtCapture) return; // the game ran on its own: keep its draws
        SeedRef() = seed;
        IterationsRef() = iterations;
    }

    /// <summary>After the dispatcher ran bridge work this frame.</summary>
    public static void AfterBridgeWork()
    {
        if (!armed) return;
        if (Current.Game == null || !ReferenceEquals(Current.Game, game))
        {
            Disarm();
            return;
        }
        Capture();
    }

    private static void Capture()
    {
        seed = SeedRef();
        iterations = IterationsRef();
        ticksAtCapture = Find.TickManager?.TicksGame ?? 0;
        captured = true;
    }
}
