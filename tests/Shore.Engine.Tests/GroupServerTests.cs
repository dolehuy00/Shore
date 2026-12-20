using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Shore.Core.Discovery;
using Shore.Core.Identity;
using Shore.Core.Platform;
using Shore.Core.Settings;
using Shore.Engine.Api;
using Shore.Engine.Discovery;
using Shore.Engine.Groups;

namespace Shore.Engine.Tests;

/// <summary>What G2 brings of the group server (docs/23-group-server.md §5.1): it says what it is, and devices find it.</summary>
public sealed class GroupServerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_group_server_announces_only_that_and_says_so_when_asked()
    {
        await using TestNode server = await StartServerAsync("Máy chủ");
        await using TestNode app = await TestNode.StartAsync("PC");

        Assert.Equal([PresenceCapabilities.GroupServer], Packet(server).Capabilities);
        (HelloResponse hello, DeviceId id) = await app.Client.HelloAsync(new IPEndPoint(IPAddress.Loopback, server.ApiPort), Ct);
        Assert.Equal(server.Id, id);
        Assert.Equal([PresenceCapabilities.GroupServer], hello.Caps);
        (HelloResponse appHello, _) = await server.Client.HelloAsync(new IPEndPoint(IPAddress.Loopback, app.ApiPort), Ct);
        Assert.Contains(PresenceCapabilities.Chat, appHello.Caps!);

        app.Directory.Observe(Packet(server), IPAddress.Loopback);

        Assert.True(Assert.Single(app.Directory.Snapshot()).IsGroupServer);
    }

    [Fact]
    public async Task Servers_set_by_policy_are_checked_and_those_heard_are_added()
    {
        await using TestNode server = await StartServerAsync("Máy chủ");
        await using TestNode notServer = await TestNode.StartAsync("PC khác");
        string[] set = [$"127.0.0.1:{server.ApiPort}", $"127.0.0.1:{notServer.ApiPort}", $"127.0.0.1:{FreePort.Tcp()}"];
        await using TestNode app = await TestNode.StartAsync("PC", services: s => s.AddSingleton<IPolicyProvider>(new ServersAt(set)));

        IReadOnlyList<GroupServerStatus> found = await app.Get<GroupServers>().CheckAsync(Ct);

        Assert.Equal(set, found.Select(f => f.Address));
        Assert.Equal((server.Id, "Máy chủ", null), (found[0].Id, found[0].Name, found[0].Error));
        // Shore answers there, but not as a group server.
        Assert.Equal(notServer.Id, found[1].Id);
        Assert.NotNull(found[1].Error);
        Assert.Equal((null, true), (found[2].Id, found[2].Error is not null));

        // Heard as well, it is not listed twice; one only heard is added.
        await using TestNode heard = await StartServerAsync("Máy chủ 2");
        app.Directory.Observe(Packet(server), IPAddress.Loopback);
        app.Directory.Observe(Packet(heard), IPAddress.Loopback);
        found = await app.Get<GroupServers>().CheckAsync(Ct);

        Assert.Equal(4, found.Count);
        Assert.Equal((heard.Id, "Máy chủ 2", null), (found[3].Id, found[3].Name, found[3].Error));
    }

    private static Task<TestNode> StartServerAsync(string name) =>
        TestNode.StartAsync(name, services: s => s.AddSingleton(new EngineOptions { IsGroupServer = true }));

    private static PresencePacket Packet(TestNode node) => node.Get<ILocalPresence>().CreatePacket(PresencePacketTypes.Heartbeat);

    private sealed class ServersAt(IReadOnlyList<string> addresses) : IPolicyProvider
    {
        public string? GetString(string name) => null;

        public int? GetInt32(string name) => null;

        public bool? GetBoolean(string name) => null;

        public IReadOnlyList<string>? GetStringList(string name) => name == PolicyNames.GroupServerAddresses ? addresses : null;
    }
}
