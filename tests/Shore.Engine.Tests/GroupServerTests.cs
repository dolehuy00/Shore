using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.DependencyInjection;
using Shore.Core.Discovery;
using Shore.Core.Identity;
using Shore.Core.Platform;
using Shore.Core.Settings;
using Shore.Engine.Api;
using Shore.Engine.Chat;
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

        // Heard, but nobody gets through to it, as with a firewall in the way.
        app.Directory.Observe(Packet(heard) with { Port = FreePort.Tcp() }, IPAddress.Loopback);
        found = await app.Get<GroupServers>().CheckAsync(Ct);

        Assert.Equal(heard.Id, found[3].Id);
        Assert.Contains("Public", found[3].Error);
    }

    // ───────────── G3: groups on the server (docs/23-group-server.md §5.2) ─────────────

    [Fact]
    public async Task An_owner_creates_a_group_on_the_server_and_approves_who_asks_from_their_own_device()
    {
        await using TestNode server = await StartServerAsync("Máy chủ");
        await using TestNode owner = await TestNode.StartAsync("Huy");
        await using TestNode mai = await TestNode.StartAsync("Mai");
        SeeEachOther(server, owner, mai);

        Group group = await owner.Groups.CreateOnServerAsync(server.Id, null, "Build QA", Ct);

        // The server keeps the group; we own it, and the server is not one of the people in it.
        Group kept = server.GroupStore.Get(group.Id)!;
        Assert.Equal((GroupRole.Host, true), (kept.Role, kept.IsOwner(owner.Id)));
        await WaitUntil(() => owner.GroupStore.GetRoster(group.Id) is { Owners: not null });
        Assert.Equal(["Huy"], owner.GroupStore.Get(group.Id)!.People.Select(m => m.Name));
        Assert.True(owner.Groups.CanManage(group.Id));
        await WaitUntil(() => owner.GroupStore.CanChat(group.Id));
        Assert.Equal(1, Assert.Single(Packet(server).Groups).Members);

        JoinRequest? asked = null;
        owner.Groups.JoinRequested += (_, request) => asked = request;
        await mai.Groups.RequestJoinAsync(server.Id, group.Id, group.Name, "Cho mình vào", Ct);

        // The owner hears of it from the server, with the next answer to its poll.
        await WaitUntil(() => asked is not null);
        Assert.Equal(("Mai", "Cho mình vào"), (asked!.Name, asked.Note));
        Assert.Single(owner.Groups.GetRequests(group.Id));

        await owner.Groups.ApproveAsync(group.Id, mai.Id);

        await WaitUntil(() => mai.GroupStore.Get(group.Id) is { Role: GroupRole.Member } joined && joined.IsOwner(owner.Id));
        Assert.Empty(owner.Groups.GetRequests(group.Id));
        Assert.False(mai.Groups.CanManage(group.Id));
        Assert.Equal(["Huy"], mai.GroupChat.OthersIn(group.Id)!.Select(m => m.Name));
        Assert.True(owner.GroupStore.IsMember(group.Id, mai.Id));
    }

    [Fact]
    public async Task Co_owners_manage_members_but_only_the_owner_closes_the_group_or_chooses_them()
    {
        await using TestNode server = await StartServerAsync("Máy chủ");
        await using TestNode owner = await TestNode.StartAsync("Huy");
        await using TestNode mai = await TestNode.StartAsync("Mai");
        await using TestNode tuan = await TestNode.StartAsync("Tuấn");
        SeeEachOther(server, owner, mai, tuan);
        Group group = await owner.Groups.CreateOnServerAsync(server.Id, null, "Build QA", Ct);
        await JoinAsync(owner, mai, group);
        await JoinAsync(owner, tuan, group);

        await owner.Groups.AddCoOwnerAsync(group.Id, mai.Id);
        await WaitUntil(() => mai.Groups.CanManage(group.Id));
        Assert.False(mai.Groups.IsMainOwner(group.Id));

        // Mai renames and removes, but cannot close, choose co-owners or remove the owner.
        await mai.Groups.RenameAsync(group.Id, "QA nightly");
        await WaitUntil(() => owner.GroupStore.Get(group.Id)?.Name == "QA nightly");
        await Assert.ThrowsAsync<InvalidOperationException>(() => mai.Groups.CloseAsync(group.Id));
        await Assert.ThrowsAsync<InvalidOperationException>(() => mai.Groups.AddCoOwnerAsync(group.Id, tuan.Id));
        await Assert.ThrowsAsync<InvalidOperationException>(() => mai.Groups.RemoveMemberAsync(group.Id, owner.Id));
        await mai.Groups.RemoveMemberAsync(group.Id, tuan.Id);
        await WaitUntil(() => tuan.GroupStore.Get(group.Id) is null);

        // The owner closes it: everyone forgets it.
        await owner.Groups.CloseAsync(group.Id);
        Assert.Null(owner.GroupStore.Get(group.Id));
        Assert.Null(server.GroupStore.Get(group.Id));
        await WaitUntil(() => mai.GroupStore.Get(group.Id) is null);
    }

    [Fact]
    public async Task The_server_takes_only_commands_signed_by_an_owner_and_never_the_same_one_twice()
    {
        await using TestNode server = await StartServerAsync("Máy chủ");
        await using TestNode owner = await TestNode.StartAsync("Huy");
        await using TestNode mai = await TestNode.StartAsync("Mai");
        SeeEachOther(server, owner, mai);
        Group group = await owner.Groups.CreateOnServerAsync(server.Id, null, "Build QA", Ct);
        await JoinAsync(owner, mai, group);

        // Mai, a member, signs a rename with her own key: not an owner.
        Assert.Equal(403, await SendCommandAsync(mai, server, group.Id, Signed(mai, group.Id, GroupCommandKinds.Rename, null, "Của Mai", 1)));
        // An owner's command sent by someone else does not pass for theirs.
        GroupCommandBody rename = Signed(owner, group.Id, GroupCommandKinds.Rename, null, "QA", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        Assert.Equal(400, await SendCommandAsync(mai, server, group.Id, rename));

        Assert.Equal(204, await SendCommandAsync(owner, server, group.Id, rename));
        Assert.Equal(400, await SendCommandAsync(owner, server, group.Id, rename));
        Assert.Equal("QA", server.GroupStore.Get(group.Id)!.Name);

        // A closed group's id is not taken again.
        await owner.Groups.CloseAsync(group.Id);
        Assert.Equal(409, await SendCommandAsync(
            mai, server, group.Id, Signed(mai, group.Id, GroupCommandKinds.Create, null, "Lấy lại", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())));
    }

    [Fact]
    public async Task An_owner_invites_and_the_invited_joins_at_the_server_without_waiting()
    {
        await using TestNode server = await StartServerAsync("Máy chủ");
        await using TestNode owner = await TestNode.StartAsync("Huy");
        await using TestNode tuan = await TestNode.StartAsync("Tuấn");
        SeeEachOther(server, owner, tuan);
        Group group = await owner.Groups.CreateOnServerAsync(server.Id, null, "Build QA", Ct);

        await owner.Groups.InviteAsync(group.Id, tuan.Id, "Tuấn", "PC", Ct);

        GroupInvitation invitation = Assert.Single(tuan.Groups.GetInvitations());
        Assert.Equal((server.Id, "Huy"), (invitation.HostId, invitation.HostName));
        await tuan.Groups.AcceptInvitationAsync(invitation, Ct);
        Assert.True(server.GroupStore.IsMember(group.Id, tuan.Id));
        await WaitUntil(() => tuan.GroupStore.Get(group.Id) is { Role: GroupRole.Member });
    }

    [Fact]
    public async Task A_device_that_is_not_a_group_server_refuses_groups_created_on_it()
    {
        await using TestNode app = await TestNode.StartAsync("PC");
        await using TestNode owner = await TestNode.StartAsync("Huy");
        SeeEachOther(app, owner);

        InvalidOperationException refused = await Assert.ThrowsAsync<InvalidOperationException>(
            () => owner.Groups.CreateOnServerAsync(app.Id, null, "Build QA", Ct));

        Assert.NotNull(refused.Message);
        Assert.Empty(owner.GroupStore.GetAll());
    }

    private static async Task JoinAsync(TestNode owner, TestNode member, Group group)
    {
        await member.Groups.RequestJoinAsync(group.HostId, group.Id, group.Name, null, Ct);
        await WaitUntil(() => owner.Groups.GetRequests(group.Id).Any(r => r.PeerId == member.Id));
        await owner.Groups.ApproveAsync(group.Id, member.Id);
        await WaitUntil(() => member.GroupStore.Get(group.Id) is { Role: GroupRole.Member });
    }

    private static GroupCommandBody Signed(TestNode author, string groupId, string kind, string? target, string? text, long issuedAt)
    {
        X509Certificate2 certificate = author.Get<ShoreEngine>().Identity.Certificate;
        var command = new GroupCommandBody(kind, target, text, issuedAt, certificate.PublicKey.ExportSubjectPublicKeyInfo(), []);
        using ECDsa key = certificate.GetECDsaPrivateKey()!;
        return command with { Sig = GroupChatSignature.SignCommand(key, groupId, author.Id, command) };
    }

    private static async Task<int> SendCommandAsync(TestNode from, TestNode server, string groupId, GroupCommandBody command)
    {
        using HttpResponseMessage response = await from.Client.SendAsync(
            server.Id,
            b => new HttpRequestMessage(HttpMethod.Post, new Uri(b, $"groups/{groupId}/commands")) { Content = JsonContent.Create(command) },
            TimeSpan.FromSeconds(10),
            Ct);
        return (int)response.StatusCode;
    }

    private static void SeeEachOther(params TestNode[] nodes)
    {
        foreach (TestNode node in nodes)
        {
            foreach (TestNode other in nodes.Where(o => o != node))
            {
                node.Sees(other);
            }
        }
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Condition not met within 15s.");
            await Task.Delay(50, Ct);
        }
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
