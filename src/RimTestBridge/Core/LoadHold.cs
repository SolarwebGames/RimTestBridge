using HarmonyLib;
using RimWorld;
using Verse;

namespace SolarWeb.RimTestBridge.Core;

/// <summary>
/// Seeds Rand and/or pauses a game being loaded at the first point a tick could run, so a load can be
/// replayed exactly (game.loadSaveFile pause/seed). The bridge's frame hook runs after Root.Update, by
/// which time that frame's TickManagerUpdate may already have run ticks with unseeded draws; this
/// prefixes TickManagerUpdate and DoSingleTick (vanilla's pause-on-load does one tick as loading ends).
/// </summary>
internal static class LoadHold
{
    private static bool pending;
    private static bool pause;
    private static int? seed;
    private static Game? previousGame;

    // The CurTimeSpeed setter refuses changes while the player has no control, which is the case on
    // the first frame after a load, so write the field.
    private static readonly AccessTools.FieldRef<TickManager, TimeSpeed> CurTimeSpeedRef =
        AccessTools.FieldRefAccess<TickManager, TimeSpeed>("curTimeSpeed");

    public static void Apply(Harmony harmony)
    {
        var prefix = new HarmonyMethod(typeof(LoadHold), nameof(BeforeTicks));
        harmony.Patch(AccessTools.Method(typeof(TickManager), nameof(TickManager.TickManagerUpdate)), prefix: prefix);
        harmony.Patch(AccessTools.Method(typeof(TickManager), nameof(TickManager.DoSingleTick)), prefix: prefix);
    }

    /// <summary>Call before starting the load, while <see cref="Current.Game"/> is still the old game.</summary>
    public static void Arm(bool pauseOnLoad, int? seedOnLoad)
    {
        if (!pauseOnLoad && !seedOnLoad.HasValue) { pending = false; return; }
        pending = true;
        pause = pauseOnLoad;
        seed = seedOnLoad;
        previousGame = Current.Game;
    }

    private static void BeforeTicks()
    {
        if (!pending) return;
        var game = Current.Game;
        if (game == null || ReferenceEquals(game, previousGame) || Current.ProgramState != ProgramState.Playing || Find.TickManager == null)
            return;
        pending = false;
        previousGame = null;
        if (seed.HasValue) DeterministicRand.Seed((uint)seed.Value);
        if (pause) CurTimeSpeedRef(Find.TickManager) = TimeSpeed.Paused;
    }
}
