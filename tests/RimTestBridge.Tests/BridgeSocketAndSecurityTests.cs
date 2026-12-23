using System.Threading.Tasks;
using NUnit.Framework;
using SolarWeb.RimTestBridge.Client;
using SolarWeb.RimTestBridge.Core;

namespace SolarWeb.RimTestBridge.Tests;

[TestFixture]
public sealed class BridgeSocketAndSecurityTests
{
    [Test]
    public void AcceptKey_Matches_Rfc6455_Example()
    {
        Assert.That(BridgeServer.ComputeAcceptKey("dGhlIHNhbXBsZSBub25jZQ=="), Is.EqualTo("s3pPLMBiTxaQ9kYGzzhZRbK+xOo="));
    }

    [TestCase("127.0.0.1:8765", true)]
    [TestCase("localhost:8765", true)]
    [TestCase("LOCALHOST", true)]
    [TestCase("[::1]:8765", true)]
    [TestCase("127.0.0.1:9999", false)]
    [TestCase("evil.example.com:8765", false)]
    [TestCase("127.0.0.1.evil.com", false)]
    [TestCase("", false)]
    public void Host_Header_Must_Be_Local(string host, bool ok)
    {
        Assert.That(BridgeServer.IsLocalHost(host, 8765), Is.EqualTo(ok));
    }

    [Test]
    public async Task Plain_Http_Gets_426()
    {
        await using var host = new TestBridgeHost();
        string resp = await host.RawRequestAsync($"GET /health HTTP/1.1\r\nHost: 127.0.0.1:{host.Port}\r\n\r\n");
        Assert.That(resp, Does.StartWith("HTTP/1.1 426"));
        Assert.That(resp, Does.Contain("WebSocket"));
    }

    [Test]
    public async Task Valid_Upgrade_Gets_101_With_Accept_Key()
    {
        await using var host = new TestBridgeHost();
        string resp = await host.RawRequestAsync(TestBridgeHost.Upgrade(host.Port));
        Assert.That(resp, Does.StartWith("HTTP/1.1 101"));
        Assert.That(resp, Does.Contain("Sec-WebSocket-Accept: s3pPLMBiTxaQ9kYGzzhZRbK+xOo="));
    }

    [Test]
    public async Task Foreign_Host_Is_Rejected()
    {
        await using var host = new TestBridgeHost();
        string resp = await host.RawRequestAsync(TestBridgeHost.Upgrade(host.Port, host: "attacker.example:" + host.Port));
        Assert.That(resp, Does.StartWith("HTTP/1.1 403"));
    }

    [Test]
    public async Task Browser_Origin_Is_Rejected()
    {
        await using var host = new TestBridgeHost();
        string resp = await host.RawRequestAsync(TestBridgeHost.Upgrade(host.Port, "Origin: http://localhost:3000\r\n"));
        Assert.That(resp, Does.StartWith("HTTP/1.1 403"));
    }

    [Test]
    public async Task Token_Is_Required_When_Configured()
    {
        await using var host = new TestBridgeHost(token: "s3cret");

        string none = await host.RawRequestAsync(TestBridgeHost.Upgrade(host.Port));
        Assert.That(none, Does.StartWith("HTTP/1.1 401"));

        string wrong = await host.RawRequestAsync(TestBridgeHost.Upgrade(host.Port, "Authorization: Bearer nope\r\n"));
        Assert.That(wrong, Does.StartWith("HTTP/1.1 401"));

        string bearer = await host.RawRequestAsync(TestBridgeHost.Upgrade(host.Port, "Authorization: Bearer s3cret\r\n"));
        Assert.That(bearer, Does.StartWith("HTTP/1.1 101"));

        string query = await host.RawRequestAsync(TestBridgeHost.Upgrade(host.Port, target: "/?token=s3cret"));
        Assert.That(query, Does.StartWith("HTTP/1.1 101"));

        await using var good = host.CreateClient("s3cret");
        Assert.That((await good.TryGetHealthAsync())?.Status, Is.EqualTo("ok"));

        await using var bad = host.CreateClient("wrong");
        Assert.That(await bad.TryGetHealthAsync(), Is.Null);
    }

    [Test]
    public async Task Unknown_Message_Types_And_Bad_Json_Return_Errors_Without_Closing()
    {
        await using var host = new TestBridgeHost();
        host.Registry.Register("test.ping", "", _ => "pong");
        await using var client = host.CreateClient();
        await client.ConnectAsync();

        var ex = Assert.ThrowsAsync<RimBridgeException>(() => client.InvokeAsync("", null));
        Assert.That(ex!.Code, Is.EqualTo("MISSING_COMMAND"));
        Assert.That((await client.InvokeAsync("test.ping")).GetString(), Is.EqualTo("pong"));
        Assert.That(client.IsConnected, Is.True);
    }

    [Test]
    public async Task Extenders_Merge_Fields_Into_Sync_And_Async_Results_And_Follow_Aliases()
    {
        await using var host = new TestBridgeHost();
        host.Registry.Register("test.base", "", _ => new { a = 1, b = "base" });
        host.Registry.RegisterAsync("test.slow", "", _ => new StepCounterContinuation(3, () => new { steps = 3 }));
        host.Registry.RegisterAlias("old.base", "test.base");
        // Registered through the alias, as a mod would for a promoted command.
        host.Registry.Extend("old.base", (ctx, result) => new { b = "extended", c = result.GetProperty("a").GetInt32() + 1 });
        host.Registry.Extend("test.base", (ctx, result) => new { d = result.GetProperty("c").GetInt32() * 10 });
        host.Registry.Extend("test.slow", (ctx, result) => new { extra = true });
        host.Registry.Extend("test.slow", (ctx, result) => null);

        await using var client = host.CreateClient();
        var r = await client.InvokeAsync("test.base");
        Assert.That(r.GetProperty("a").GetInt32(), Is.EqualTo(1));
        Assert.That(r.GetProperty("b").GetString(), Is.EqualTo("extended"));
        Assert.That(r.GetProperty("c").GetInt32(), Is.EqualTo(2));
        Assert.That(r.GetProperty("d").GetInt32(), Is.EqualTo(20), "Later extenders see earlier extenders' fields.");

        var viaAlias = await client.InvokeAsync("old.base");
        Assert.That(viaAlias.GetProperty("d").GetInt32(), Is.EqualTo(20));

        var slow = await client.InvokeAsync("test.slow");
        Assert.That(slow.GetProperty("steps").GetInt32(), Is.EqualTo(3));
        Assert.That(slow.GetProperty("extra").GetBoolean(), Is.True);
    }

    [Test]
    public async Task Failing_Extender_Fails_The_Command()
    {
        await using var host = new TestBridgeHost();
        host.Registry.Register("test.base", "", _ => new { a = 1 });
        host.Registry.Extend("test.base", (ctx, result) => throw new BridgeCommandException("EXT_FAILED", "nope"));
        await using var client = host.CreateClient();
        var ex = Assert.ThrowsAsync<RimBridgeException>(() => client.InvokeAsync("test.base"));
        Assert.That(ex!.Code, Is.EqualTo("EXT_FAILED"));
    }
}
