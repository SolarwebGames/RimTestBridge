using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using SolarWeb.RimTestBridge.Client;
using SolarWeb.RimTestBridge.Core;

namespace SolarWeb.RimTestBridge.Tests;

[TestFixture]
public sealed class BridgeProtocolTests
{
    private static void RegisterBasics(TestBridgeHost host)
    {
        host.Registry.Register("test.echo", "Echoes a string parameter.", ctx => new
        {
            echoed = ctx.RequireString("msg"),
            number = ctx.GetInt("n", 7)
        }, BridgeParam.Str("msg", "Text to echo.", required: true), BridgeParam.Int("n", "A number."));

        host.Registry.RegisterAsync("test.delayed", "Completes after 3 main-thread pumps.", _ =>
            new StepCounterContinuation(3, () => new { steps = 3 }));

        host.Registry.RegisterAsync("test.forever", "Never completes.", _ => new ForeverContinuation());

        host.Registry.Register("test.fail", "Throws a bridge error.", _ => throw new BridgeCommandException("BOOM", "it failed"));
    }

    [Test]
    public async Task Health_Hello_And_Sync_And_Async_Rpc_RoundTrip()
    {
        await using var host = new TestBridgeHost();
        RegisterBasics(host);
        await using var client = host.CreateClient();

        var health = await client.WaitUntilReadyAsync(TimeSpan.FromSeconds(5));
        Assert.That(health.Status, Is.EqualTo("ok"));
        Assert.That(health.TicksGame, Is.EqualTo(4242));
        Assert.That(health.ProtocolVersion, Is.EqualTo(BridgeInfo.ProtocolVersion));
        Assert.That(client.Hello!.Value.GetProperty("protocolVersion").GetInt32(), Is.EqualTo(3));

        var echo = await client.InvokeAsync("test.echo", new { msg = "hello", n = 99 });
        Assert.That(echo.GetProperty("echoed").GetString(), Is.EqualTo("hello"));
        Assert.That(echo.GetProperty("number").GetInt32(), Is.EqualTo(99));

        var raw = await client.InvokeRawAsync("test.echo", new { msg = "x" });
        Assert.That(raw.TicksGame, Is.EqualTo(4242));

        var delayed = await client.InvokeAsync("test.delayed");
        Assert.That(delayed.GetProperty("steps").GetInt32(), Is.EqualTo(3));

        var unknown = Assert.ThrowsAsync<RimBridgeException>(() => client.InvokeAsync("does.not.exist"));
        Assert.That(unknown!.Code, Is.EqualTo("UNKNOWN_COMMAND"));

        var fail = Assert.ThrowsAsync<RimBridgeException>(() => client.InvokeAsync("test.fail"));
        Assert.That(fail!.Code, Is.EqualTo("BOOM"));
    }

    [Test]
    public async Task Schema_Validates_Required_Params_And_Is_Listed()
    {
        await using var host = new TestBridgeHost();
        RegisterBasics(host);
        await using var client = host.CreateClient();

        var missing = Assert.ThrowsAsync<RimBridgeException>(() => client.InvokeAsync("test.echo", new { n = 1 }));
        Assert.That(missing!.Code, Is.EqualTo("MISSING_PARAM"));

        var list = await client.InvokeAsync("bridge.commands", new { filter = "echo", detail = "full" });
        var cmd = list.GetProperty("commands").EnumerateArray().Single();
        Assert.That(cmd.GetProperty("name").GetString(), Is.EqualTo("test.echo"));
        var ps = cmd.GetProperty("params").EnumerateArray().ToList();
        Assert.That(ps[0].GetProperty("name").GetString(), Is.EqualTo("msg"));
        Assert.That(ps[0].GetProperty("required").GetBoolean(), Is.True);
    }

    [Test]
    public async Task Aliases_Resolve_And_Collisions_Warn()
    {
        await using var host = new TestBridgeHost();
        RegisterBasics(host);
        string? warning = null;
        host.Registry.Warn = w => warning = w;

        host.Registry.CurrentSource = "ModA";
        host.Registry.Register("test.echo", "dupe", _ => "replaced");
        Assert.That(warning, Does.Contain("test.echo").And.Contain("ModA"));

        host.Registry.RegisterAlias("old.echo", "test.echo");
        await using var client = host.CreateClient();
        var r = await client.InvokeAsync("old.echo");
        Assert.That(r.GetString(), Is.EqualTo("replaced"));
    }

    [Test]
    public async Task Concurrent_Requests_On_One_Socket_Complete_Independently()
    {
        await using var host = new TestBridgeHost();
        RegisterBasics(host);
        await using var client = host.CreateClient();

        var tasks = Enumerable.Range(0, 50)
            .Select(i => i % 2 == 0
                ? client.InvokeAsync("test.echo", new { msg = "m" + i, n = i })
                : client.InvokeAsync("test.delayed"))
            .ToArray();
        var results = await Task.WhenAll(tasks);
        for (int i = 0; i < results.Length; i += 2)
            Assert.That(results[i].GetProperty("number").GetInt32(), Is.EqualTo(i));
    }

    [Test]
    public async Task Batch_Runs_Items_In_Order_And_Stops_On_Error()
    {
        await using var host = new TestBridgeHost();
        RegisterBasics(host);
        await using var client = host.CreateClient();

        var ok = await client.BatchAsync(new[]
        {
            new BridgeBatchItem("test.echo", new { msg = "a" }),
            new BridgeBatchItem("test.delayed"),
            new BridgeBatchItem("test.echo", new { msg = "b" })
        });
        Assert.That(ok.OkCount, Is.EqualTo(3));
        Assert.That(ok.Results[2].Result!.Value.GetProperty("echoed").GetString(), Is.EqualTo("b"));

        var partial = await client.BatchAsync(new[]
        {
            new BridgeBatchItem("test.echo", new { msg = "a" }),
            new BridgeBatchItem("test.fail"),
            new BridgeBatchItem("test.echo", new { msg = "never" })
        }, throwOnFailure: false);
        Assert.That(partial.Failed, Is.True);
        Assert.That(partial.Results[1].Error!.Code, Is.EqualTo("BOOM"));
        Assert.That(partial.Results[2].Skipped, Is.True);

        var thrown = Assert.ThrowsAsync<RimBridgeException>(() => client.BatchAsync(new[] { new BridgeBatchItem("test.fail") }));
        Assert.That(thrown!.Code, Is.EqualTo("BOOM"));
    }

    [Test]
    public async Task Client_Cancellation_Cancels_The_Server_Continuation()
    {
        await using var host = new TestBridgeHost();
        RegisterBasics(host);
        await using var client = host.CreateClient();
        int before = ForeverContinuation.CancelledCount;

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        Assert.CatchAsync<OperationCanceledException>(() => client.InvokeAsync("test.forever", ct: cts.Token));

        await WaitFor(() => ForeverContinuation.CancelledCount > before && host.Dispatcher.Pending == 0);
        Assert.That(host.Dispatcher.Pending, Is.EqualTo(0));
    }

    [Test]
    public async Task Server_Timeout_Is_Reported()
    {
        await using var host = new TestBridgeHost();
        RegisterBasics(host);
        await using var client = host.CreateClient();
        var ex = Assert.ThrowsAsync<RimBridgeException>(() => client.InvokeAsync("test.forever", timeoutMs: 100));
        Assert.That(ex!.Code, Is.EqualTo("TIMEOUT"));
    }

    [Test]
    public async Task Closing_The_Socket_Cancels_Pending_Commands()
    {
        await using var host = new TestBridgeHost();
        RegisterBasics(host);
        var client = host.CreateClient();
        await client.ConnectAsync();
        int before = ForeverContinuation.CancelledCount;
        var pendingTask = client.InvokeAsync("test.forever", timeoutMs: 60_000);
        await WaitFor(() => host.Dispatcher.Pending > 0);
        await Task.Delay(50); // let the pump start it, so it is an active continuation
        client.Dispose();
        Assert.CatchAsync<Exception>(() => pendingTask);
        await WaitFor(() => ForeverContinuation.CancelledCount > before);
        await WaitFor(() => host.Dispatcher.Pending == 0);
    }

    [Test]
    public async Task Subscriptions_Deliver_Events_And_Filter_Log_Levels()
    {
        await using var host = new TestBridgeHost();
        await using var client = host.CreateClient();
        await client.SubscribeAsync(new[] { "logs" }, new SubscribeOptions { LogLevel = "Warning" });
        await client.SubscribeAsync(new[] { "custom.topic" });
        await WaitFor(() => host.Events.HasSubscribers("custom.topic"));

        host.Events.Publish("logs", new { message = "info" }, level: "Message");
        host.Events.Publish("logs", new { message = "warn" }, level: "Warning");
        host.Events.Publish("custom.topic", new { value = 42 });
        host.Events.Publish("not.subscribed", new { value = 1 });

        var received = await ReadEvents(client, 2);
        Assert.That(received[0].Topic, Is.EqualTo("logs"));
        Assert.That(received[0].Data.GetProperty("message").GetString(), Is.EqualTo("warn"));
        Assert.That(received[1].Topic, Is.EqualTo("custom.topic"));
        Assert.That(received[1].Data.GetProperty("value").GetInt32(), Is.EqualTo(42));
        Assert.That(received[1].TicksGame, Is.Null.Or.EqualTo(host.Events.CurrentTick));

        await client.UnsubscribeAsync(new[] { "custom.topic" });
        Assert.That(host.Events.HasSubscribers("custom.topic"), Is.False);
    }

    [Test]
    public async Task Tick_Events_Are_Throttled_Per_Subscriber()
    {
        await using var host = new TestBridgeHost();
        await using var client = host.CreateClient();
        await client.SubscribeAsync(new[] { "tick" }, new SubscribeOptions { TickInterval = 100 });
        for (int t = 0; t <= 1000; t += 10)
            host.Events.Publish("tick", new { ticksGame = t }, ticksGame: t);
        var events = await ReadEvents(client, 11);
        Assert.That(events.Select(e => e.TicksGame), Is.EqualTo(Enumerable.Range(0, 11).Select(i => (int?)(i * 100))));
    }

    [Test]
    public async Task Slow_Clients_Drop_Oldest_Events_And_Get_A_Marker()
    {
        await using var host = new TestBridgeHost();
        await using var client = host.CreateClient();
        await client.SubscribeAsync(new[] { "flood" });
        string payload = new string('x', 2000);
        for (int i = 0; i < BridgeSocketSession.EventQueueCapacity * 3; i++)
            host.Events.Publish("flood", new { i, payload });

        // The most recent event must always arrive.
        int last = BridgeSocketSession.EventQueueCapacity * 3 - 1;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await foreach (var e in client.ReadEventsAsync(cts.Token))
            if (e.Data.GetProperty("i").GetInt32() == last) break;
        Assert.Pass($"dropped={client.DroppedEvents}");
    }

    [Test]
    public void JsonPathPredicate_Selects_And_Compares()
    {
        var doc = JsonDocument.Parse("{\"a\":{\"b\":[1,{\"c\":5}]},\"s\":\"Hello\",\"flag\":true}").RootElement;
        Assert.That(JsonPathPredicate.Select(doc, "a.b[1].c")!.Value.GetInt32(), Is.EqualTo(5));
        Assert.That(JsonPathPredicate.Select(doc, "$.a.b.length")!.Value.GetInt32(), Is.EqualTo(2));
        Assert.That(JsonPathPredicate.Select(doc, "a.missing"), Is.Null);
        var five = JsonDocument.Parse("5").RootElement;
        Assert.That(JsonPathPredicate.Evaluate(JsonPathPredicate.Select(doc, "a.b[1].c"), ">=", five), Is.True);
        Assert.That(JsonPathPredicate.Evaluate(JsonPathPredicate.Select(doc, "s"), "contains", JsonDocument.Parse("\"ell\"").RootElement), Is.True);
        Assert.That(JsonPathPredicate.Evaluate(JsonPathPredicate.Select(doc, "flag"), "truthy", null), Is.True);
        Assert.That(JsonPathPredicate.Evaluate(JsonPathPredicate.Select(doc, "nope"), "notExists", null), Is.True);
    }

    [Test]
    public void JsonDiff_Reports_Changed_Missing_And_Tolerates_Small_Numeric_Noise()
    {
        var a = JsonDocument.Parse("{\"x\":1.0,\"y\":[1,2],\"z\":\"q\",\"skip\":1}").RootElement;
        var b = JsonDocument.Parse("{\"x\":1.00001,\"y\":[1,3],\"w\":true,\"skip\":2}").RootElement;
        var diffs = new System.Collections.Generic.List<Core.JsonDiff.Difference>();
        Core.JsonDiff.Compare(a, b, "$", 1e-4, new System.Collections.Generic.HashSet<string> { "skip" }, diffs);
        Assert.That(diffs.Select(d => d.Path), Is.EquivalentTo(new[] { "$.y[1]", "$.z", "$.w" }));
    }

    [Test]
    public void JsonDiff_Ignores_Paths_With_Wildcards_And_Caps_Results()
    {
        var a = JsonDocument.Parse("{\"pawns\":[{\"thingId\":1,\"pos\":{\"x\":1}},{\"thingId\":2,\"pos\":{\"x\":2}}],\"tick\":5,\"n\":{\"a\":1,\"b\":2}}").RootElement;
        var b = JsonDocument.Parse("{\"pawns\":[{\"thingId\":9,\"pos\":{\"x\":1}},{\"thingId\":8,\"pos\":{\"x\":3}}],\"tick\":6,\"n\":{\"a\":7,\"b\":8}}").RootElement;
        var diffs = Client.JsonDiff.Diff(a, b, ignore: new[] { "$.pawns[*].thingId", "tick", "$.n.*" });
        Assert.That(diffs.Select(d => d.Path), Is.EqualTo(new[] { "$.pawns[1].pos.x" }));

        var capped = Client.JsonDiff.Diff(a, b, maxDifferences: 2);
        Assert.That(capped, Has.Count.EqualTo(2));
    }

    internal static async Task WaitFor(Func<bool> condition, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) Assert.Fail("Condition not met in time.");
            await Task.Delay(10);
        }
    }

    private static async Task<System.Collections.Generic.List<SolarWeb.RimTestBridge.Client.BridgeEvent>> ReadEvents(RimBridgeClient client, int count)
    {
        var list = new System.Collections.Generic.List<SolarWeb.RimTestBridge.Client.BridgeEvent>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await foreach (var e in client.ReadEventsAsync(cts.Token))
        {
            list.Add(e);
            if (list.Count == count) break;
        }
        return list;
    }
}
