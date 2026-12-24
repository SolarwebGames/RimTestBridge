using System;
using HarmonyLib;
using RimWorld;
using Verse;

namespace SolarWeb.RimTestBridge.Core;

/// <summary>
/// Test isolation switches (<c>game.isolation</c>). Everything defaults to "on" (vanilla behaviour);
/// a test turns off the sources of randomness it doesn't want. Explicit <c>incident.fire</c> calls
/// still work while incidents are suppressed (<see cref="AllowIncidents"/>).
/// </summary>
public static class GameIsolation
{
    public static bool StorytellerEnabled = true;
    public static bool RaidsEnabled = true;
    public static bool DiseaseEnabled = true;
    public static bool WeatherChangesEnabled = true;
    public static bool AllIncidentsEnabled = true;
    /// <summary>
    /// Biotech pregnancies: generated pawns starting pregnant and lovin' conceiving. A colonist who goes
    /// into labor mid-run is downed, which ends long timeline tests that have nothing to do with it.
    /// </summary>
    public static bool PregnancyEnabled = true;

    /// <summary>
    /// Random component breakdowns. A machine lost partway through a run of several days stops a rig that
    /// has nobody to repair it.
    /// </summary>
    public static bool BreakdownsEnabled = true;

    /// <summary>
    /// Vanilla autosaves. Off by default when the game was launched for testing (-testbridge): an
    /// autosave is a synchronous long event that waits for its window to be painted, and a game window
    /// that is not repainting (minimised, or behind others during a long run) never paints it. The
    /// autosave then blocks every later long event, including the next test map, forever (seen
    /// 2026-12-15 and 2026-12-17). Tests never need autosaves anyway.
    /// </summary>
    public static bool AutosaveEnabled
    {
        get => autosaveOverride ?? !RimTestBridgeMod.ForcedByCommandLine;
        set => autosaveOverride = value;
    }
    private static bool? autosaveOverride;

    public static bool WildlifeEnabled
    {
        get => Patches.BridgeWatchPatches.WildAnimalSpawningEnabled;
        set => Patches.BridgeWatchPatches.WildAnimalSpawningEnabled = value;
    }

    [ThreadStatic] private static int allowDepth;

    public static int SuppressedIncidents { get; private set; }

    /// <summary>Scope in which incidents fire regardless of the switches (explicit test requests).</summary>
    public static IDisposable AllowIncidents()
    {
        allowDepth++;
        return new Scope();
    }

    private sealed class Scope : IDisposable
    {
        private bool done;
        public void Dispose() { if (!done) { done = true; allowDepth--; } }
    }

    public static object State() => new
    {
        storyteller = StorytellerEnabled,
        incidents = AllIncidentsEnabled,
        raids = RaidsEnabled,
        disease = DiseaseEnabled,
        pregnancy = PregnancyEnabled,
        breakdowns = BreakdownsEnabled,
        weather = WeatherChangesEnabled,
        wildlife = WildlifeEnabled,
        autosave = AutosaveEnabled,
        suppressedIncidents = SuppressedIncidents
    };

    public static void Reset()
    {
        StorytellerEnabled = RaidsEnabled = DiseaseEnabled = WeatherChangesEnabled = AllIncidentsEnabled = PregnancyEnabled = BreakdownsEnabled = true;
        WildlifeEnabled = true;
        autosaveOverride = null;
        SuppressedIncidents = 0;
    }

    internal static void Apply(Harmony harmony)
    {
        harmony.Patch(AccessTools.Method(typeof(Storyteller), nameof(Storyteller.StorytellerTick)),
            prefix: new HarmonyMethod(typeof(GameIsolation), nameof(StorytellerTick_Prefix)));
        harmony.Patch(AccessTools.Method(typeof(IncidentWorker), nameof(IncidentWorker.TryExecute)),
            prefix: new HarmonyMethod(typeof(GameIsolation), nameof(TryExecute_Prefix)));
        harmony.Patch(AccessTools.Method(typeof(WeatherDecider), nameof(WeatherDecider.WeatherDeciderTick)),
            prefix: new HarmonyMethod(typeof(GameIsolation), nameof(WeatherDeciderTick_Prefix)));
        harmony.Patch(AccessTools.Method(typeof(Autosaver), nameof(Autosaver.AutosaverTick)),
            prefix: new HarmonyMethod(typeof(GameIsolation), nameof(AutosaverTick_Prefix)));
        harmony.Patch(AccessTools.Method(typeof(CompBreakdownable), nameof(CompBreakdownable.CheckForBreakdown)),
            prefix: new HarmonyMethod(typeof(GameIsolation), nameof(CheckForBreakdown_Prefix)));
        // Both pregnancy rolls go through these chances: pawn generation (PregnancyChanceForPawn) and lovin'
        // (PregnancyChanceForPartners). Embryo implants and other deliberate pregnancies are untouched.
        harmony.Patch(AccessTools.Method(typeof(PregnancyUtility), nameof(PregnancyUtility.PregnancyChanceForPawn)),
            postfix: new HarmonyMethod(typeof(GameIsolation), nameof(PregnancyChance_Postfix)));
        harmony.Patch(AccessTools.Method(typeof(PregnancyUtility), nameof(PregnancyUtility.PregnancyChanceForPartners)),
            postfix: new HarmonyMethod(typeof(GameIsolation), nameof(PregnancyChance_Postfix)));
    }

    private static void PregnancyChance_Postfix(ref float __result)
    {
        if (!PregnancyEnabled) __result = 0f;
    }

    private static bool CheckForBreakdown_Prefix() => BreakdownsEnabled;

    private static bool AutosaverTick_Prefix() => AutosaveEnabled;

    private static bool StorytellerTick_Prefix() => StorytellerEnabled;

    private static bool WeatherDeciderTick_Prefix() => WeatherChangesEnabled;

    private static bool TryExecute_Prefix(IncidentWorker __instance, ref bool __result)
    {
        if (allowDepth > 0) return true;
        var cat = __instance.def?.category;
        bool blocked = !AllIncidentsEnabled
                       || (!RaidsEnabled && (cat == IncidentCategoryDefOf.ThreatBig || cat == IncidentCategoryDefOf.ThreatSmall))
                       || (!DiseaseEnabled && cat != null && cat.defName.StartsWith("Disease", StringComparison.Ordinal));
        if (!blocked) return true;
        SuppressedIncidents++;
        __result = false;
        return false;
    }
}
