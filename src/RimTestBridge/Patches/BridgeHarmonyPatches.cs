using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using SolarWeb.RimTestBridge.Core;
using UnityEngine;
using Verse;

namespace SolarWeb.RimTestBridge.Patches;

internal static class BridgeHarmonyPatches
{
    private const string HarmonyId = "com.solarweb.rimtestbridge";
    private static bool patched;

    public static void EnsurePatched()
    {
        if (patched) return;
        patched = true;

        var harmony = new Harmony(HarmonyId);
        harmony.Patch(
            AccessTools.Method(typeof(Root), nameof(Root.Update)),
            postfix: new HarmonyMethod(typeof(BridgeHarmonyPatches), nameof(Root_Update_Postfix)));

        harmony.Patch(
            AccessTools.Method(typeof(Root), nameof(Root.Shutdown)),
            prefix: new HarmonyMethod(typeof(BridgeHarmonyPatches), nameof(Root_Shutdown_Prefix)));

        harmony.Patch(
            AccessTools.Method(typeof(UI), nameof(UI.MouseCell)),
            prefix: new HarmonyMethod(typeof(BridgeHarmonyPatches), nameof(UI_MouseCell_Prefix)));

        harmony.Patch(
            AccessTools.Method(typeof(UI), nameof(UI.MouseMapPosition)),
            prefix: new HarmonyMethod(typeof(BridgeHarmonyPatches), nameof(UI_MouseMapPosition_Prefix)));

        harmony.Patch(
            AccessTools.Method(typeof(GenWorld), nameof(GenWorld.MouseTile)),
            prefix: new HarmonyMethod(typeof(BridgeHarmonyPatches), nameof(GenWorld_MouseTile_Prefix)));

        BridgeWatchPatches.Apply(harmony);
        GameIsolation.Apply(harmony);
        KeyBindingPatches.Apply(harmony);
        LoadHold.Apply(harmony);
    }

    private static void Root_Update_Postfix()
    {
        BridgeBootstrap.OnMainThreadUpdate();
    }

    private static void Root_Shutdown_Prefix()
    {
        BridgeBootstrap.Stop();
    }

    private static bool UI_MouseCell_Prefix(ref IntVec3 __result)
    {
        if (ScopedMouseOverride.MapCell.HasValue)
        {
            __result = ScopedMouseOverride.MapCell.Value;
            return false;
        }
        return true;
    }

    private static bool UI_MouseMapPosition_Prefix(ref Vector3 __result)
    {
        if (ScopedMouseOverride.MapPosition.HasValue)
        {
            __result = ScopedMouseOverride.MapPosition.Value;
            return false;
        }
        return true;
    }

    private static bool GenWorld_MouseTile_Prefix(ref PlanetTile __result)
    {
        if (ScopedMouseOverride.WorldTile.HasValue)
        {
            __result = ScopedMouseOverride.WorldTile.Value;
            return false;
        }
        return true;
    }
}
