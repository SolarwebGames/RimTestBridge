using System.Collections;
using System.Linq;
using RimWorld;
using Verse;

namespace SolarWeb.RimTestBridge.Testing;

/// <summary>
/// Built-in smoke tests for the runner itself (category "RimTestBridge.Self"). They double as examples
/// of the in-game test API: <c>tests.run {"category":"RimTestBridge.Self"}</c>.
/// </summary>
internal static class SelfTests
{
    private const string Category = "RimTestBridge.Self";

    [BridgeTest(Category = Category, RequiresMap = false)]
    public static void RunnerExecutes(BridgeTestContext t)
    {
        t.Log("runner reached the test body");
        t.Assert(true, "unreachable");
    }

    [BridgeTest(Category = Category, MaxTicks = 1000)]
    public static IEnumerator TicksAdvanceDeterministically(BridgeTestContext t)
    {
        int start = Find.TickManager.TicksGame;
        yield return t.Ticks(120);
        t.AreEqual(start + 120, Find.TickManager.TicksGame, "TicksGame after stepping 120 ticks");
    }

    [BridgeTest(Category = Category)]
    public static IEnumerator SpawnAndDestroyThing(BridgeTestContext t)
    {
        Map map = t.RequireMap;
        IntVec3 cell = CellFinder.RandomClosewalkCellNear(map.Center, map, 10);
        var steel = (Thing)GenSpawn.Spawn(ThingMaker.MakeThing(ThingDefOf.Steel), cell, map);
        steel.stackCount = 25;
        yield return t.Frames(1);
        t.Assert(map.listerThings.ThingsOfDef(ThingDefOf.Steel).Contains(steel), "spawned steel is listed on the map");
        steel.Destroy();
        t.Assert(steel.Destroyed, "steel destroyed");
    }

    [BridgeTest(Category = Category, MaxTicks = 600)]
    public static IEnumerator UntilWaitsForCondition(BridgeTestContext t)
    {
        int target = Find.TickManager.TicksGame + 300;
        yield return t.Until(() => Find.TickManager.TicksGame >= target, maxTicks: 500, description: "300 ticks pass");
        t.AreEqual(target, Find.TickManager.TicksGame, "Until stops on the first tick the condition holds");
    }

    [BridgeTest(Category = Category, RequiresMap = false)]
    public static void InvokeRunsBridgeCommands(BridgeTestContext t)
    {
        var res = t.Invoke("sys.ping");
        t.Assert(res.GetProperty("pong").GetBoolean(), "sys.ping answers pong");
    }
}
