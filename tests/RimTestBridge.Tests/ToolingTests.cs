using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Xml.Linq;
using NUnit.Framework;
using SolarWeb.RimTestBridge.Client;

namespace SolarWeb.RimTestBridge.Tests;

/// <summary>The client-side tooling (reports, bisect, mod catalog, replay, baselines) and pure bridge helpers.</summary>
[TestFixture]
public sealed class ToolingTests
{
    private string tempDir = "";

    [SetUp]
    public void SetUp()
    {
        tempDir = Path.Combine(Path.GetTempPath(), "rimbridge_tests_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
    }

    [TearDown]
    public void TearDown()
    {
        try { Directory.Delete(tempDir, true); } catch { }
    }

    // ---- reports ----------------------------------------------------------------------------------

    private static readonly ReportCase[] SampleCases =
    {
        new("Suite.A", "passes", "Passed", 12),
        new("Suite.A", "fails", "Failed", 30, "expected 1 but was \u0001 2 <&>", "at Foo()\nat Bar()", "log line", new[] { "C:/shots/fails.png" }),
        new("Suite.B", "errors", "Error", 5, "boom"),
        new("Suite.B", "skipped", "Skipped", 0, "needs a map"),
    };

    [Test]
    public void JUnit_Report_Has_Suites_Counts_And_Escapes_Control_Characters()
    {
        string path = Path.Combine(tempDir, "r.xml");
        TestReportWriter.WriteJUnit(path, SampleCases);
        var doc = XDocument.Load(path);
        var root = doc.Root!;
        Assert.That(root.Name.LocalName, Is.EqualTo("testsuites"));
        Assert.That((int)root.Attribute("tests")!, Is.EqualTo(4));
        Assert.That((int)root.Attribute("failures")!, Is.EqualTo(1));
        Assert.That((int)root.Attribute("errors")!, Is.EqualTo(1));
        Assert.That((int)root.Attribute("skipped")!, Is.EqualTo(1));
        Assert.That(root.Elements("testsuite").Select(s => (string)s.Attribute("name")!), Is.EqualTo(new[] { "Suite.A", "Suite.B" }));
        var failing = root.Descendants("testcase").Single(t => (string)t.Attribute("name")! == "fails");
        Assert.That((string)failing.Element("failure")!.Attribute("message")!, Is.EqualTo("expected 1 but was  2 <&>"));
        Assert.That(failing.Element("system-out")!.Value, Does.Contain("[[ATTACHMENT|C:/shots/fails.png]]"));
        Assert.That(failing.Attribute("time")!.Value, Is.EqualTo("0.030"));
    }

    [Test]
    public void Trx_Report_Has_Results_Definitions_And_Summary()
    {
        string path = Path.Combine(tempDir, "r.trx");
        TestReportWriter.Write(path, SampleCases);
        var doc = XDocument.Load(path);
        XNamespace ns = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010";
        var results = doc.Descendants(ns + "UnitTestResult").ToList();
        Assert.That(results.Select(r => (string)r.Attribute("outcome")!), Is.EqualTo(new[] { "Passed", "Failed", "Error", "NotExecuted" }));
        Assert.That(doc.Descendants(ns + "UnitTest").Count(), Is.EqualTo(4));
        var counters = doc.Descendants(ns + "Counters").Single();
        Assert.That((int)counters.Attribute("total")!, Is.EqualTo(4));
        Assert.That((int)counters.Attribute("passed")!, Is.EqualTo(1));
        Assert.That(results[1].Descendants(ns + "ResultFile").Single().Attribute("path")!.Value, Is.EqualTo("C:/shots/fails.png"));
    }

    // ---- bisect -----------------------------------------------------------------------------------

    [Test]
    public async Task Bisector_Finds_A_Two_Mod_Interaction()
    {
        var candidates = "abcdefghijklmnop".Select(c => c.ToString()).ToList();
        var bisector = new Bisector((subset, _) => Task.FromResult(subset.Contains("c") && subset.Contains("m")));
        var result = await bisector.RunAsync(candidates);
        Assert.That(result.Culprits, Is.EqualTo(new[] { "c", "m" }));
        Assert.That(result.ReproducesWithBaseOnly, Is.False);
        Assert.That(result.Probes, Is.LessThan(40), "ddmin should need far fewer probes than trying every subset.");
    }

    [Test]
    public async Task Bisector_Finds_A_Single_Culprit_And_Reports_Base_Set_Failures()
    {
        var mods = new[] { "a", "b", "c", "d", "e" };
        var single = await new Bisector((s, _) => Task.FromResult(s.Contains("d"))).RunAsync(mods);
        Assert.That(single.Culprits, Is.EqualTo(new[] { "d" }));

        var baseOnly = await new Bisector((s, _) => Task.FromResult(true)).RunAsync(mods);
        Assert.That(baseOnly.ReproducesWithBaseOnly, Is.True);
        Assert.That(baseOnly.Culprits, Is.Empty);

        Assert.ThrowsAsync<InvalidOperationException>(() => new Bisector((s, _) => Task.FromResult(false)).RunAsync(mods));
    }

    // ---- mod catalog ------------------------------------------------------------------------------

    private void WriteMod(string folder, string packageId, params string[] deps)
    {
        string about = Path.Combine(tempDir, folder, "About");
        Directory.CreateDirectory(about);
        var depList = new XElement("modDependencies", deps.Select(d => new XElement("li", new XElement("packageId", d))));
        new XDocument(new XElement("ModMetaData", new XElement("packageId", packageId), new XElement("name", folder), depList)).Save(Path.Combine(about, "About.xml"));
    }

    [Test]
    public void ModCatalog_Closes_Over_Dependencies_In_List_Order()
    {
        WriteMod("Harmony", "brrainz.harmony");
        WriteMod("Lib", "Some.Lib", "brrainz.harmony");
        WriteMod("ModA", "Me.ModA", "some.lib");
        WriteMod("ModB", "Me.ModB");
        var catalog = new ModCatalog();
        catalog.ScanFolder(tempDir, official: false);
        Assert.That(catalog.All.Count, Is.EqualTo(4));

        var order = new[] { "brrainz.harmony", "ludeon.rimworld", "some.lib_steam", "me.modb", "me.moda" };
        var missing = new List<string>();
        var closed = catalog.CloseOverDependencies(new[] { "ME.MODA" }, order, missing);
        Assert.That(closed, Is.EqualTo(new[] { "brrainz.harmony", "some.lib", "me.moda" }));
        Assert.That(missing, Is.Empty);

        catalog.CloseOverDependencies(new[] { "not.installed" }, order, missing);
        Assert.That(missing, Is.EqualTo(new[] { "not.installed" }));
    }

    // ---- scenario template ------------------------------------------------------------------------

    [Test]
    public void ScenarioTemplate_Substitutes_Ids_Paths_And_Interpolates()
    {
        var t = new Core.ScenarioTemplate();
        t.Record("heater", JsonDocument.Parse("{\"thingId\":512,\"defName\":\"Heater\"}").RootElement);
        t.Record("room", JsonDocument.Parse("{\"center\":{\"x\":40,\"z\":42},\"cells\":[1,2]}").RootElement);
        var input = JsonDocument.Parse("{\"thingId\":\"${heater}\",\"x\":\"${room.center.x}\",\"label\":\"near ${heater.defName} at ${room.center.z}\",\"list\":[\"${room.cells[1]}\"]}").RootElement;
        var output = t.Substitute(input);
        Assert.That(output.GetProperty("thingId").GetInt32(), Is.EqualTo(512));
        Assert.That(output.GetProperty("x").GetInt32(), Is.EqualTo(40));
        Assert.That(output.GetProperty("label").GetString(), Is.EqualTo("near Heater at 42"));
        Assert.That(output.GetProperty("list")[0].GetInt32(), Is.EqualTo(2));

        var bad = JsonDocument.Parse("{\"a\":\"${nobody}\"}").RootElement;
        var ex = Assert.Throws<Core.BridgeCommandException>(() => t.Substitute(bad));
        Assert.That(ex!.Code, Is.EqualTo("UNKNOWN_REFERENCE"));
    }

    // ---- replay -----------------------------------------------------------------------------------

    [Test]
    public void ReplayIdMap_Learns_Differing_Ids_And_Rewrites_Id_Fields_Only()
    {
        var map = new ReplayIdMap();
        map.Learn(JsonDocument.Parse("{\"thingId\":100,\"stack\":5,\"pawns\":[{\"pawnId\":7}]}").RootElement,
                  JsonDocument.Parse("{\"thingId\":200,\"stack\":9,\"pawns\":[{\"pawnId\":8}]}").RootElement);
        Assert.That(map.Map, Is.EquivalentTo(new Dictionary<long, long> { [100] = 200, [7] = 8 }));
        var rewritten = map.Rewrite(JsonDocument.Parse("{\"thingId\":100,\"targetIds\":[7,100,3],\"count\":100,\"x\":7}").RootElement);
        Assert.That(rewritten.GetProperty("thingId").GetInt64(), Is.EqualTo(200));
        Assert.That(rewritten.GetProperty("targetIds").EnumerateArray().Select(e => e.GetInt64()), Is.EqualTo(new long[] { 8, 200, 3 }));
        Assert.That(rewritten.GetProperty("count").GetInt64(), Is.EqualTo(100), "Non-id fields keep their values.");
        Assert.That(rewritten.GetProperty("x").GetInt64(), Is.EqualTo(7));
    }

    [Test]
    public async Task Recorder_Writes_Calls_And_Replay_Remaps_Ids_And_Verifies()
    {
        int nextId = 100;
        await using var host = new TestBridgeHost();
        host.Registry.Register("test.spawn", "", _ => new { thingId = nextId++ });
        host.Registry.Register("test.echo", "", ctx => new { thingId = ctx.GetInt("thingId"), label = "x" });
        host.Registry.Register("record.ignored", "", _ => new { });
        await using var client = host.CreateClient();

        string path = Path.Combine(tempDir, "session.jsonl");
        Core.BridgeRecorder.Start(path, recordReads: true);
        var spawned = await client.InvokeAsync("test.spawn");
        await client.InvokeAsync("test.echo", new { thingId = spawned.GetProperty("thingId").GetInt32() });
        await client.InvokeAsync("record.ignored");
        var (_, count) = Core.BridgeRecorder.Stop();
        Assert.That(count, Is.EqualTo(2), "record.* commands are not recorded.");

        var calls = SessionReplayer.Read(path);
        Assert.That(calls.Select(c => c.Command), Is.EqualTo(new[] { "test.spawn", "test.echo" }));

        // Replaying gives the spawned thing a new id (101); the echo must be sent 101, not the recorded 100.
        var steps = await SessionReplayer.ReplayAsync(client, calls, verify: true, ignore: new[] { "$.thingId" });
        Assert.That(steps.All(s => s.Ok), Is.True);
        Assert.That(steps.All(s => s.Differences.Count == 0), Is.True, string.Join("; ", steps.SelectMany(s => s.Differences)));

        string cs = SessionReplayer.EmitNUnit(calls, "Recorded");
        Assert.That(cs, Does.Contain("public sealed class Recorded"));
        Assert.That(cs, Does.Contain("client.InvokeAsync(\"test.echo\", ids.Rewrite("));
        Assert.That(cs, Does.Contain("ids.Learn("));
    }

    // ---- baselines and yaml -----------------------------------------------------------------------

    [Test]
    public void BaselineAssert_Creates_Then_Matches_Then_Reports_Differences()
    {
        var v1 = JsonDocument.Parse("{\"temp\":21.0,\"thingId\":5,\"items\":[1,2]}").RootElement;
        var v2 = JsonDocument.Parse("{\"temp\":21.00001,\"thingId\":9,\"items\":[1,3]}").RootElement;
        BaselineAssert.Match("room", v1, directory: tempDir, update: false);
        Assert.That(File.Exists(Path.Combine(tempDir, "room.approved.json")), Is.True);
        BaselineAssert.Match("room", v1, directory: tempDir, update: false);

        var ex = Assert.Throws<BaselineMismatchException>(() => BaselineAssert.Match("room", v2, ignore: new[] { "thingId" }, tolerance: 1e-4, directory: tempDir, update: false));
        Assert.That(ex!.Differences.Select(d => d.Path), Is.EqualTo(new[] { "$.items[1]" }));
        Assert.That(File.Exists(ex.ReceivedPath), Is.True);
    }

    [Test]
    public void Yaml_Scenario_Converts_To_Typed_Json()
    {
        string yaml = """
            seed: 42
            isolation: true
            rooms:
              - id: lab
                x: 10
                z: 12
                width: 7
                height: 5
            things:
              - { id: heater, defName: Heater, x: "${lab.center.x}", z: 14 }
            """;
        var json = RimBridgeClientTooling.YamlToJson(yaml);
        Assert.That(json.GetProperty("seed").ValueKind, Is.EqualTo(JsonValueKind.Number));
        Assert.That(json.GetProperty("isolation").ValueKind, Is.EqualTo(JsonValueKind.True));
        Assert.That(json.GetProperty("rooms")[0].GetProperty("width").GetInt32(), Is.EqualTo(7));
        Assert.That(json.GetProperty("things")[0].GetProperty("x").GetString(), Is.EqualTo("${lab.center.x}"));
    }
}
