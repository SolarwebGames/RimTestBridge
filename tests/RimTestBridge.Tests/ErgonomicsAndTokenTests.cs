using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;
using ModelContextProtocol.Server;
using NUnit.Framework;
using SolarWeb.RimTestBridge.Cli;
using SolarWeb.RimTestBridge.Client;
using SolarWeb.RimTestBridge.Core;

namespace SolarWeb.RimTestBridge.Tests;

[TestFixture]
public sealed class ErgonomicsAndTokenTests
{
    private static void RegisterSampleCommands(TestBridgeHost host)
    {
        host.Registry.Register("pawn.goto", "Moves a pawn to a cell.", ctx => new
        {
            pawnId = ctx.GetInt("pawnId") ?? ctx.GetInt("thingId") ?? 0,
            pos = new { x = ctx.GetInt("x") ?? 0, z = ctx.GetInt("z") ?? 0 },
            extra = new { a = 1, b = "verbose" }
        }, BridgeParam.Int("pawnId", "Pawn id.", true), BridgeParam.Int("x", "Dest x.", true), BridgeParam.Int("z", "Dest z.", true), BridgeParam.Bool("draft", "Draft first."));

        host.Registry.Register("pawn.draft", "Drafts a pawn.", ctx => new
        {
            pawnId = ctx.GetInt("pawnId") ?? ctx.GetInt("thingId") ?? 0,
            drafted = ctx.GetBool("drafted", true)
        }, BridgeParam.Int("pawnId", "Pawn id.", true), BridgeParam.Bool("drafted", "Draft state."));

        host.Registry.Register("spawn.pawn", "Spawns a pawn.", ctx => new
        {
            thingId = 777,
            pawnId = 777,
            pos = new { x = ctx.GetInt("x", 10), z = ctx.GetInt("z", 20) }
        }, BridgeParam.Str("kindDef", "PawnKindDef.", true), BridgeParam.Int("x", "Cell x.", true), BridgeParam.Int("z", "Cell z.", true));

        host.Registry.Register("kalyphos.atmosphere.status", "Atmosphere status.", _ => new { ok = true }, BridgeParam.MapIndex);
    }

    [Test]
    public async Task BridgeCommands_Defaults_To_Categories_Compact_And_ExactFull()
    {
        await using var host = new TestBridgeHost();
        RegisterSampleCommands(host);
        await using var client = host.CreateClient();

        // Unfiltered -> categories
        var cats = await client.InvokeAsync("bridge.commands");
        Assert.That(cats.GetProperty("detail").GetString(), Is.EqualTo("categories"));
        Assert.That(cats.GetProperty("count").GetInt32(), Is.EqualTo(4));
        var catNames = cats.GetProperty("categories").EnumerateArray().Select(c => c.GetProperty("category").GetString()).ToList();
        Assert.That(catNames, Does.Contain("pawn").And.Contain("spawn").And.Contain("kalyphos.atmosphere"));

        // Substring filter -> compact signatures
        var compact = await client.InvokeAsync("bridge.commands", new { filter = "pawn." });
        Assert.That(compact.GetProperty("detail").GetString(), Is.EqualTo("compact"));
        var lines = compact.GetProperty("commands").EnumerateArray().Select(e => e.GetString()!).ToList();
        Assert.That(lines.Any(l => l.StartsWith("pawn.goto(pawnId*:int, x*:int, z*:int, draft?:bool)")), Is.True);

        // Exact command name -> full schema
        var exact = await client.InvokeAsync("bridge.commands", new { filter = "pawn.goto" });
        Assert.That(exact.GetProperty("detail").GetString(), Is.EqualTo("full"));
        Assert.That(exact.GetProperty("count").GetInt32(), Is.EqualTo(1));

        // Compact payload is significantly smaller than full JSON
        var fullAll = await client.InvokeAsync("bridge.commands", new { detail = "full" });
        Assert.That(cats.GetRawText().Length, Is.LessThan(fullAll.GetRawText().Length));
    }

    [Test]
    public async Task Errors_Include_Fuzzy_Suggestions_And_Usage_Signatures()
    {
        await using var host = new TestBridgeHost();
        RegisterSampleCommands(host);
        await using var client = host.CreateClient();

        var unknown = Assert.ThrowsAsync<RimBridgeException>(() => client.InvokeAsync("pawn.got"));
        Assert.That(unknown!.Code, Is.EqualTo("UNKNOWN_COMMAND"));
        Assert.That(unknown.Message, Does.Contain("Did you mean:"));
        Assert.That(unknown.Message, Does.Contain("pawn.goto(pawnId*:int"));

        var missing = Assert.ThrowsAsync<RimBridgeException>(() => client.InvokeAsync("pawn.goto", new { pawnId = 1 }));
        Assert.That(missing!.Code, Is.EqualTo("MISSING_PARAM"));
        Assert.That(missing.Message, Does.Contain("Usage: pawn.goto(pawnId*:int, x*:int, z*:int, draft?:bool)"));
    }

    [Test]
    public async Task ValidateRequired_Accepts_Forgiving_Aliases()
    {
        await using var host = new TestBridgeHost();
        RegisterSampleCommands(host);
        await using var client = host.CreateClient();

        // thingId accepted where pawnId is required; pos:{x,z} accepted where x,z are required
        var res = await client.InvokeAsync("pawn.goto", new { thingId = 42, pos = new { x = 5, z = 6 } });
        Assert.That(res.GetProperty("pawnId").GetInt32(), Is.EqualTo(42));
    }

    [Test]
    public async Task Select_Projects_Single_And_Multiple_Paths()
    {
        await using var host = new TestBridgeHost();
        RegisterSampleCommands(host);
        await using var client = host.CreateClient();

        var single = await client.InvokeRawAsync("pawn.goto", new { pawnId = 7, x = 11, z = 22 }, select: new[] { "pos.x" });
        Assert.That(single.Result!.Value.GetInt32(), Is.EqualTo(11));

        var multi = await client.InvokeRawAsync("pawn.goto", new { pawnId = 7, x = 11, z = 22 }, select: new[] { "pawnId", "pos.z" });
        Assert.That(multi.Result!.Value.GetProperty("pawnId").GetInt32(), Is.EqualTo(7));
        Assert.That(multi.Result!.Value.GetProperty("pos.z").GetInt32(), Is.EqualTo(22));
        Assert.That(multi.Result!.Value.TryGetProperty("extra", out _), Is.False);
    }

    [Test]
    public async Task Batch_Supports_Id_Chaining_Positional_Refs_Silent_And_ReturnModes()
    {
        await using var host = new TestBridgeHost();
        RegisterSampleCommands(host);
        await using var client = host.CreateClient();

        var items = new[]
        {
            new BridgeBatchItem("spawn.pawn", new { kindDef = "Colonist", x = 3, z = 4 }, Id: "hero", Silent: true),
            new BridgeBatchItem("pawn.draft", new { pawnId = "${hero}", drafted = true }),
            new BridgeBatchItem("pawn.goto", new { pawnId = "${0}", x = "${hero.pos.x}", z = "${hero.pos.z}" }, Select: new[] { "pawnId", "pos" })
        };

        var lastRes = await client.BatchRawAsync(items, returnMode: "last");
        Assert.That(lastRes.GetProperty("failed").GetBoolean(), Is.False);
        Assert.That(lastRes.GetProperty("ids").GetProperty("hero").GetInt32(), Is.EqualTo(777));
        Assert.That(lastRes.GetProperty("last").GetProperty("pawnId").GetInt32(), Is.EqualTo(777));
        Assert.That(lastRes.GetProperty("last").GetProperty("pos").GetProperty("x").GetInt32(), Is.EqualTo(3));

        var summaryRes = await client.BatchRawAsync(items, returnMode: "summary");
        Assert.That(summaryRes.GetProperty("okCount").GetInt32(), Is.EqualTo(3));
        Assert.That(summaryRes.TryGetProperty("results", out _), Is.False);
    }

    [Test]
    public void McpTools_Has_23_Domain_Tools_And_Truncation_Guard()
    {
        var tools = typeof(RimWorldTools)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .Select(m => m.GetCustomAttribute<McpServerToolAttribute>())
            .Where(a => a != null)
            .Select(a => a!.Name)
            .ToList();

        Assert.That(tools, Has.Count.EqualTo(23));
        Assert.That(tools, Does.Contain("rimworld_overview").And.Contain("rimworld_scenario").And.Contain("rimworld_pawn_act").And.Contain("rimworld_ui"));

        string big = new string('x', 500);
        string trunc = RimWorldTools.TruncateIfNeeded(big, 100);
        Assert.That(trunc, Does.Contain("truncated 400 chars"));
        Assert.That(RimWorldTools.TruncateIfNeeded("short", 100), Is.EqualTo("short"));
    }

    [Test]
    public void DownscaleRgba_Resizes_Cleanly()
    {
        byte[] src = new byte[4 * 2 * 4]; // 4x2 solid white
        Array.Fill<byte>(src, 255);
        byte[] dst = ScreenshotService.DownscaleRgba(src, 4, 2, 2, out int nw, out int nh);
        Assert.That(nw, Is.EqualTo(2));
        Assert.That(nh, Is.EqualTo(1));
        Assert.That(dst.Length, Is.EqualTo(2 * 1 * 4));
        Assert.That(dst.All(b => b == 255), Is.True);
    }
}
