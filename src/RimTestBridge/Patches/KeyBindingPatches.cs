using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;
using Verse;

namespace SolarWeb.RimTestBridge.Patches;

/// <summary>Backs <c>ui.pressKeyBinding</c>: forces a KeyBindingDef to read as pressed for a few frames.</summary>
internal static class KeyBindingPatches
{
    private static readonly Dictionary<KeyBindingDef, int> pressedUntilFrame = new();

    public static void Press(KeyBindingDef def, int frames) => pressedUntilFrame[def] = Time.frameCount + frames;

    public static void Apply(Harmony harmony)
    {
        var prefix = new HarmonyMethod(typeof(KeyBindingPatches), nameof(Pressed_Prefix));
        foreach (string prop in new[] { nameof(KeyBindingDef.KeyDownEvent), nameof(KeyBindingDef.IsDownEvent), nameof(KeyBindingDef.JustPressed), nameof(KeyBindingDef.IsDown) })
        {
            var getter = AccessTools.PropertyGetter(typeof(KeyBindingDef), prop);
            if (getter != null) harmony.Patch(getter, prefix: prefix);
        }
    }

    private static bool Pressed_Prefix(KeyBindingDef __instance, ref bool __result)
    {
        if (pressedUntilFrame.Count == 0 || !pressedUntilFrame.TryGetValue(__instance, out int until)) return true;
        if (Time.frameCount > until)
        {
            pressedUntilFrame.Remove(__instance);
            return true;
        }
        __result = true;
        return false;
    }
}
