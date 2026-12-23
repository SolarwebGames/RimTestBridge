using System;
using System.Linq;
using HarmonyLib;
using RimWorld;
using SolarWeb.RimTestBridge.Core;
using Verse;
using Verse.AI;

namespace SolarWeb.RimTestBridge.Patches;

/// <summary>Feeds <see cref="BridgeWatch"/>: player-humanlike deaths and downings, letters, fires.</summary>
internal static class BridgeWatchPatches
{
    public static void Apply(Harmony harmony)
    {
        harmony.Patch(AccessTools.Method(typeof(Pawn), nameof(Pawn.Kill)),
            prefix: new HarmonyMethod(typeof(BridgeWatchPatches), nameof(Pawn_Kill_Prefix)));
        harmony.Patch(AccessTools.Method(typeof(Pawn_HealthTracker), "MakeDowned"),
            postfix: new HarmonyMethod(typeof(BridgeWatchPatches), nameof(MakeDowned_Postfix)));
        harmony.Patch(AccessTools.Method(typeof(LetterStack), nameof(LetterStack.ReceiveLetter),
                new[] { typeof(Letter), typeof(string), typeof(int), typeof(bool) }),
            postfix: new HarmonyMethod(typeof(BridgeWatchPatches), nameof(ReceiveLetter_Postfix)));
        harmony.Patch(AccessTools.Method(typeof(Fire), nameof(Fire.SpawnSetup)),
            postfix: new HarmonyMethod(typeof(BridgeWatchPatches), nameof(Fire_SpawnSetup_Postfix)));
        harmony.Patch(AccessTools.Method(typeof(WildAnimalSpawner), nameof(WildAnimalSpawner.WildAnimalSpawnerTick)),
            prefix: new HarmonyMethod(typeof(BridgeWatchPatches), nameof(WildAnimalSpawnerTick_Prefix)));
        harmony.Patch(AccessTools.Method(typeof(IncidentWorker), nameof(IncidentWorker.TryExecute)),
            postfix: new HarmonyMethod(typeof(BridgeWatchPatches), nameof(IncidentTryExecute_Postfix)));
        harmony.Patch(AccessTools.Method(typeof(MentalStateHandler), nameof(MentalStateHandler.TryStartMentalState)),
            postfix: new HarmonyMethod(typeof(BridgeWatchPatches), nameof(TryStartMentalState_Postfix)));
        harmony.Patch(AccessTools.Method(typeof(Messages), nameof(Messages.Message), new[] { typeof(Message), typeof(bool) }),
            postfix: new HarmonyMethod(typeof(BridgeWatchPatches), nameof(Message_Postfix)));
    }

    /// <summary>Kind "incident", detail = IncidentDef (stop kind "incident:RaidEnemy").</summary>
    private static void IncidentTryExecute_Postfix(IncidentWorker __instance, IncidentParms parms, bool __result)
    {
        try
        {
            if (!__result || __instance.def == null) return;
            BridgeWatch.Record("incident", __instance.def.defName,
                $"Incident {__instance.def.defName} ({__instance.def.category?.defName}) fired; points {parms?.points:F0}, faction {parms?.faction?.def?.defName ?? "-"}");
        }
        catch (Exception e) { Log.Warning("[RimTestBridge] watch: " + e.Message); }
    }

    /// <summary>Kind "mentalBreak", detail = MentalStateDef; recorded for player pawns only.</summary>
    private static void TryStartMentalState_Postfix(Pawn ___pawn, MentalStateDef stateDef, bool __result)
    {
        try
        {
            if (!__result || ___pawn == null || ___pawn.Faction?.IsPlayer != true) return;
            BridgeWatch.Record("mentalBreak", stateDef?.defName ?? "?", $"{___pawn.LabelShort} started mental state {stateDef?.defName}");
        }
        catch (Exception e) { Log.Warning("[RimTestBridge] watch: " + e.Message); }
    }

    /// <summary>Kind "message", detail = MessageTypeDef (e.g. "message:NegativeEvent").</summary>
    private static void Message_Postfix(Message msg)
    {
        try
        {
            if (msg == null) return;
            BridgeWatch.Record("message", msg.def?.defName ?? "?", msg.text ?? "");
        }
        catch (Exception e) { Log.Warning("[RimTestBridge] watch: " + e.Message); }
    }

    /// <summary>Test isolation (world.wildlife): false while wild animal spawning is suppressed.</summary>
    internal static bool WildAnimalSpawningEnabled = true;

    private static bool WildAnimalSpawnerTick_Prefix() => WildAnimalSpawningEnabled;

    private static bool IsColonist(Pawn? p) => p != null && p.RaceProps?.Humanlike == true && p.Faction?.IsPlayer == true;

    /// <summary>Prefix, so the health state that killed the pawn is still intact to report.</summary>
    private static void Pawn_Kill_Prefix(Pawn __instance, DamageInfo? dinfo, Hediff exactCulprit)
    {
        try
        {
            if (!IsColonist(__instance) || __instance.Dead) return;
            string cause = exactCulprit?.def?.defName
                ?? dinfo?.Def?.defName
                ?? __instance.health?.hediffSet?.hediffs?.OrderByDescending(h => h.Severity).FirstOrDefault()?.def?.defName
                ?? "unknown";
            Record("colonistDied", __instance, cause, dinfo);
        }
        catch (Exception e) { Log.Warning("[RimTestBridge] watch: " + e.Message); }
    }

    private static void MakeDowned_Postfix(Pawn ___pawn, DamageInfo? dinfo, Hediff hediff)
    {
        try
        {
            if (!IsColonist(___pawn)) return;
            Record("colonistDowned", ___pawn, hediff?.def?.defName ?? dinfo?.Def?.defName ?? "unknown", dinfo);
        }
        catch (Exception e) { Log.Warning("[RimTestBridge] watch: " + e.Message); }
    }

    private static void ReceiveLetter_Postfix(Letter let)
    {
        try
        {
            if (let == null) return;
            string text = let is ChoiceLetter cl ? cl.Text.Resolve() : "";
            if (text.Length > 240) text = text.Substring(0, 240);
            BridgeWatch.Record("letter", let.def?.defName ?? "?", $"Letter [{let.def?.defName}] \"{let.Label.Resolve()}\": {text.Replace('\n', ' ')}");
        }
        catch (Exception e) { Log.Warning("[RimTestBridge] watch: " + e.Message); }
    }

    private static void Fire_SpawnSetup_Postfix(Fire __instance, Map map, bool respawningAfterLoad)
    {
        try
        {
            if (respawningAfterLoad || map == null) return;
            IntVec3 c = __instance.Position;
            bool roofed = c.Roofed(map);
            string where = __instance.parent != null ? $"on {__instance.parent.LabelShort}" : $"at ({c.x},{c.z})";
            string thing = string.Join(", ", c.GetThingList(map).Where(t => t != __instance).Select(t => t.def.defName).Take(4));
            BridgeWatch.Record("fire", roofed ? "indoors" : "outdoors",
                $"{__instance.def.defName} {where} ({c.x},{c.z}) {(roofed ? "indoors" : "outdoors")}; cell: {thing}");
        }
        catch (Exception e) { Log.Warning("[RimTestBridge] watch: " + e.Message); }
    }

    private static void Record(string kind, Pawn p, string cause, DamageInfo? dinfo)
    {
        var hediffs = p.health?.hediffSet?.hediffs?
            .Where(h => h.Visible || h.Severity > 0.1f)
            .OrderByDescending(h => h.Severity)
            .Take(6)
            .Select(h => $"{h.def.defName}:{h.Severity:F2}") ?? Enumerable.Empty<string>();
        string instigator = dinfo?.Instigator != null ? $" by {dinfo.Value.Instigator.LabelShort} ({dinfo.Value.Instigator.def.defName})" : "";
        string where = p.Spawned ? $" at ({p.Position.x},{p.Position.z}){(p.Position.Roofed(p.Map) ? " indoors" : " outdoors")}" : "";
        BridgeWatch.Record(kind, cause,
            $"{(kind == "colonistDied" ? "Colonist died" : "Colonist downed")}: {p.LabelShort}, cause {cause}{instigator}{where}; job {p.CurJobDef?.defName ?? "-"}; hediffs [{string.Join(", ", hediffs)}]");
    }
}
