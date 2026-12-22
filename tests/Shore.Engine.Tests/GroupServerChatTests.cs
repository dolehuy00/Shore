using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Dapper;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Shore.Core.Identity;
using Shore.Core.Platform;
using Shore.Core.Settings;
using Shore.Engine.Api;
using Shore.Engine.Audio;
using Shore.Engine.Chat;
using Shore.Engine.Groups;
using Shore.Engine.Storage;

namespace Shore.Engine.Tests;

/// <summary>G4: messages of a group on a group server go through it (docs/23-group-server.md §5.3).</summary>
public sealed class GroupServerChatTests : IAsyncLifetime
{
    private TestNode server = null!;
    private TestNode huy = null!;
    private TestNode mai = null!;
    private Group group = null!;

    /// <summary>The device a test turned off itself.</summary>
    private TestNode? off;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        server = await TestNode.StartAsync("Máy chủ", services: s =>
        {
            s.AddSingleton(new EngineOptions { IsGroupServer = true });
            s.AddSingleton<IPolicyProvider>(new KeepsThirtyDays());
        });
        huy = await TestNode.StartAsync("Huy");
        mai = await TestNode.StartAsync("Mai");
        // The members only know the server: nothing can go straight between them.
        huy.Sees(server);
        mai.Sees(server);
        server.Sees(huy);
        server.Sees(mai);
        group = await huy.Groups.CreateOnServerAsync(server.Id, null, "Build QA", Ct);
        await JoinAsync(mai);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (TestNode node in new[] { huy, mai, server }.Where(n => n != off))
        {
            await node.DisposeAsync();
        }
    }

    [Fact]
    public async Task A_message_waits_at_the_server_for_who_comes_after_its_author_left()
    {
        await SendAsync(huy, "Bản 1.2 xong");
        await SendAsync(huy, "Ai test giúp");
        await WaitUntil(async () => (await TextsAsync(mai)).Count == 2);
        await using TestNode tuan = await TestNode.StartAsync("Tuấn");
        tuan.Sees(server);
        server.Sees(tuan);
        int notified = 0;
        tuan.GroupChat.Received += (_, _) => notified++;
        await tuan.Groups.RequestJoinAsync(server.Id, group.Id, group.Name, null, Ct);
        await WaitUntil(() => huy.Groups.GetRequests(group.Id).Count == 1);
        await huy.Groups.ApproveAsync(group.Id, tuan.Id);
        off = huy;
        await huy.DisposeAsync();

        await WaitUntil(async () => (await TextsAsync(tuan)).Count == 2);

        // In order, and read already: it is what was written before.
        Assert.Equal(["Bản 1.2 xong", "Ai test giúp"], await TextsAsync(tuan));
        Assert.All(await tuan.GroupChat.GetMessagesAsync(group.Id, Ct), m => Assert.Equal(ChatMessageState.Read, m.State));
        Assert.Equal(0, notified);

        // What comes now is news to everyone.
        await WaitUntil(() => tuan.GroupStore.CanChat(group.Id));
        await SendAsync(mai, "Để mình");
        await WaitUntil(async () => (await TextsAsync(tuan)).Count == 3);
        Assert.Equal(1, notified);
    }

    [Fact]
    public async Task The_author_sees_it_reach_the_server_then_each_member_then_read()
    {
        GroupChatMessage sent = await SendAsync(huy, "Chào");

        await WaitUntil(async () => await StateAsync(huy, sent.Id) == ChatMessageState.Delivered);
        // The server is not one of those it is for.
        Assert.Equal([new GroupDelivery(mai.Id, GroupDeliveryState.Delivered)], await huy.GroupChat.GetDeliveriesAsync(group.Id, sent.Id, Ct));

        await mai.GroupChat.MarkReadAsync(group.Id, Ct);

        await WaitUntil(async () => await StateAsync(huy, sent.Id) == ChatMessageState.Read);
        Assert.Equal(0, Assert.Single(await mai.GroupChat.GetConversationsAsync(Ct)).Unread);
        // Mai's reading is Huy's to know: only for them in the log.
        Assert.Equal(2, await CountAsync(server, "SELECT COUNT(*) FROM ServerChatLog WHERE Kind IN ('delivered', 'read') AND TargetId IS NOT NULL;"));
        Assert.Equal(0, await CountAsync(server, "SELECT COUNT(*) FROM ServerChatLog WHERE Kind IN ('delivered', 'read') AND TargetId IS NULL;"));
    }

    [Fact]
    public async Task A_message_no_member_has_yet_is_on_the_server_and_one_that_failed_can_be_sent_again()
    {
        DeviceId maiId = mai.Id;
        off = mai;
        await mai.DisposeAsync();

        GroupChatMessage sent = await SendAsync(huy, "Chào");
        await WaitUntil(async () => await StateAsync(huy, sent.Id) == ChatMessageState.Sent);
        Assert.Equal([new GroupDelivery(maiId, GroupDeliveryState.Sent)], await huy.GroupChat.GetDeliveriesAsync(group.Id, sent.Id, Ct));

        // As after the server refused it.
        await ExecuteAsync(huy, "UPDATE ChatGroupDeliveries SET State = 'failed'; UPDATE ChatGroupMessages SET Number = 0, ServerSeq = 0;");
        Assert.Equal(ChatMessageState.Failed, await StateAsync(huy, sent.Id));
        await huy.GroupChat.RetryAsync(group.Id, sent.Id, Ct);
        await WaitUntil(async () => await StateAsync(huy, sent.Id) == ChatMessageState.Sent);
    }

    [Fact]
    public async Task Edits_reactions_and_recalls_go_through_the_server()
    {
        GroupChatMessage first = await SendAsync(huy, "Họp lúc 3 giờ");
        GroupChatMessage second = await SendAsync(huy, "Mật khẩu là 1234");
        await WaitUntil(async () => (await TextsAsync(mai)).Count == 2);

        Assert.True(await huy.GroupChat.EditAsync(group.Id, first.Id, "Họp lúc 4 giờ", Ct));
        await WaitUntil(async () => (await TextsAsync(mai))[0] == "Họp lúc 4 giờ");

        ChatReaction? reacted = null;
        huy.GroupChat.Reacted += (_, r) => reacted = r.Reaction;
        Assert.True(await mai.GroupChat.ReactAsync(group.Id, first.Id, "👍", Ct));
        await WaitUntil(() => reacted is not null);
        Assert.Equal((first.Id, mai.Id, "👍"), (reacted!.MessageId, reacted.Reactor, reacted.Emoji));

        await huy.GroupChat.RecallAsync(group.Id, [second.Id], Ct);
        await WaitUntil(async () => (await mai.GroupChat.GetMessageAsync(group.Id, second.Id, Ct))!.Kind == ChatKinds.Recalled);

        // The server keeps neither what was taken back nor the words before the edit, and nobody misses a number.
        Assert.Equal(0, await CountAsync(server, "SELECT COUNT(*) FROM ServerChatLog WHERE Body LIKE '%1234%' OR Body LIKE '%3 gi%';"));
        await using TestNode tuan = await StartMemberAsync("Tuấn");
        await WaitUntil(async () => (await TextsAsync(tuan)).Count == 1);
        Assert.Equal(["Họp lúc 4 giờ"], await TextsAsync(tuan));
        await WaitUntil(async () => (await tuan.GroupChat.GetReactionsAsync(group.Id, Ct)).Count == 1);
        Assert.Empty(await tuan.GroupChat.GetMissingAsync(group.Id, Ct, TimeSpan.Zero));
        Assert.Empty(await mai.GroupChat.GetMissingAsync(group.Id, Ct, TimeSpan.Zero));
    }

    [Fact]
    public async Task A_voice_message_goes_to_the_server_once_and_from_there_to_members()
    {
        var note = GroupChatTests.Voice(seconds: 1);

        await WaitUntil(() => huy.GroupStore.CanChat(group.Id));
        await huy.GroupChat.SendVoiceAsync(group.Id, note, Ct);

        await WaitUntil(async () => (await mai.GroupChat.GetMessagesAsync(group.Id, Ct)).Count == 1);
        GroupChatMessage got = Assert.Single(await mai.GroupChat.GetMessagesAsync(group.Id, Ct));
        Assert.Equal(note.Ogg, await File.ReadAllBytesAsync(got.VoicePath!, Ct));
    }

    [Fact]
    public async Task Members_notice_a_message_the_server_leaves_out()
    {
        await SendAsync(huy, "Một");
        GroupChatMessage hidden = await SendAsync(huy, "Hai");
        await SendAsync(huy, "Ba");
        await WaitUntil(async () => (await TextsAsync(mai)).Count == 3);
        Assert.Empty(await mai.GroupChat.GetMissingAsync(group.Id, Ct, TimeSpan.Zero));
        await ExecuteAsync(server, "DELETE FROM ServerChatLog WHERE MessageId = @Id;", new { hidden.Id });

        await using TestNode tuan = await StartMemberAsync("Tuấn");
        await WaitUntil(async () => (await TextsAsync(tuan)).Count == 2);

        Assert.Equal([new GroupMissing(huy.Id, 1)], await tuan.GroupChat.GetMissingAsync(group.Id, Ct, TimeSpan.Zero));
        // Not said at once: one taken back on its way comes a moment later.
        Assert.Empty(await tuan.GroupChat.GetMissingAsync(group.Id, Ct));
    }

    [Fact]
    public async Task A_member_joining_a_group_that_shows_only_what_comes_after_sees_nothing_from_before()
    {
        await SendAsync(huy, "Chuyện cũ");
        await huy.Groups.SetNewFromJoinAsync(group.Id, true);
        await WaitUntil(() => huy.GroupStore.Get(group.Id)!.NewFromJoin);

        await using TestNode tuan = await StartMemberAsync("Tuấn");
        await SendAsync(huy, "Chuyện mới");
        await WaitUntil(async () => (await TextsAsync(tuan)).Count > 0);

        Assert.Equal(["Chuyện mới"], await TextsAsync(tuan));
        Assert.Empty(await tuan.GroupChat.GetMissingAsync(group.Id, Ct, TimeSpan.Zero));
    }

    [Fact]
    public async Task Messages_older_than_the_policy_go_from_the_server_and_stay_with_members()
    {
        await SendAsync(huy, "Cũ");
        await WaitUntil(async () => (await TextsAsync(mai)).Count == 1);
        await ExecuteAsync(server, "UPDATE ServerChatLog SET At = @at;", new { at = DateTimeOffset.UtcNow.AddDays(-31).ToUnixTimeMilliseconds() });

        await server.Get<GroupServerLog>().PurgeAsync();
        await SendAsync(huy, "Mới");

        await using TestNode tuan = await StartMemberAsync("Tuấn");
        await WaitUntil(async () => (await TextsAsync(tuan)).Count > 0 && (await TextsAsync(mai)).Count == 2);
        Assert.Equal(["Mới"], await TextsAsync(tuan));
        Assert.Empty(await tuan.GroupChat.GetMissingAsync(group.Id, Ct, TimeSpan.Zero));
    }

    [Fact]
    public async Task With_the_server_down_the_group_is_read_only()
    {
        await SendAsync(huy, "Trước");
        await WaitUntil(async () => (await TextsAsync(mai)).Count == 1);

        off = server;
        await server.DisposeAsync();

        await WaitUntil(() => !huy.GroupStore.CanChat(group.Id));
        await Assert.ThrowsAsync<InvalidOperationException>(() => huy.GroupChat.SendTextAsync(group.Id, "Sau", Ct));
        Assert.Equal(["Trước"], await TextsAsync(huy));
    }

    [Fact]
    public async Task An_author_put_back_to_an_earlier_copy_goes_on_after_the_numbers_the_server_has()
    {
        await SendAsync(huy, "Một");
        await SendAsync(huy, "Hai");
        await WaitUntil(async () => (await TextsAsync(mai)).Count == 2);
        await ExecuteAsync(huy, "UPDATE ChatGroups SET LastNumber = 0;");

        await SendAsync(huy, "Ba");

        await WaitUntil(async () => (await TextsAsync(mai)).Count == 3);
        Assert.Equal(["Một", "Hai", "Ba"], await TextsAsync(mai));
        Assert.Empty(await mai.GroupChat.GetMissingAsync(group.Id, Ct, TimeSpan.Zero));
    }

    [Fact]
    public async Task Nobody_goes_around_the_server_or_writes_as_another()
    {
        await SendAsync(huy, "Chào");
        await WaitUntil(async () => (await TextsAsync(mai)).Count == 1);
        GroupChatMessageBody byMai = Signed(mai, "Không qua máy chủ", 1);

        // Straight to a member: not taken, whoever it is.
        huy.Sees(mai);
        mai.Sees(huy);
        Assert.Equal(404, await PostAsync(mai, huy, "messages", byMai));
        // As someone else, changed on the way, or without a number.
        Assert.Equal(400, await PostAsync(huy, server, "messages", byMai));
        Assert.Equal(400, await PostAsync(mai, server, "messages", byMai with { Text = "Khác" }));
        Assert.Equal(400, await PostAsync(mai, server, "messages", Signed(mai, "Không số", 0)));
        // A reaction is signed too.
        Assert.Equal(400, await PostAsync(mai, server, "reactions", new ChatReactionBody(byMai.Id, "👍", DateTimeOffset.UtcNow)));

        // Someone not in the group gets nothing of it, and may not write.
        await using TestNode stranger = await TestNode.StartAsync("Lạ");
        stranger.Sees(server);
        Assert.Equal(403, await PostAsync(stranger, server, "messages", Signed(stranger, "Cho mình vào", 1)));
        using HttpResponseMessage feed = await stranger.Client.SendAsync(
            server.Id, b => new HttpRequestMessage(HttpMethod.Get, new Uri(b, $"chat/groups/{group.Id}/feed?after=0")), TimeSpan.FromSeconds(10), Ct);
        Assert.Equal(403, (int)feed.StatusCode);

        // Removed, Mai is a stranger at once.
        await huy.Groups.RemoveMemberAsync(group.Id, mai.Id);
        Assert.Equal(403, await PostAsync(mai, server, "messages", byMai));
        Assert.Equal(["Chào"], await TextsAsync(huy));
    }

    private async Task<TestNode> StartMemberAsync(string name)
    {
        TestNode node = await TestNode.StartAsync(name);
        node.Sees(server);
        server.Sees(node);
        await JoinAsync(node);
        return node;
    }

    private async Task JoinAsync(TestNode member)
    {
        await member.Groups.RequestJoinAsync(server.Id, group.Id, group.Name, null, Ct);
        await WaitUntil(() => huy.Groups.GetRequests(group.Id).Any(r => r.PeerId == member.Id));
        await huy.Groups.ApproveAsync(group.Id, member.Id);
        await WaitUntil(() => member.GroupStore.Get(group.Id) is { Role: GroupRole.Member } && huy.GroupStore.IsMember(group.Id, member.Id));
    }

    private async Task<GroupChatMessage> SendAsync(TestNode from, string text)
    {
        await WaitUntil(() => from.GroupStore.CanChat(group.Id));
        return await from.GroupChat.SendTextAsync(group.Id, text, Ct);
    }

    private async Task<List<string>> TextsAsync(TestNode node) =>
        [.. (await node.GroupChat.GetMessagesAsync(group.Id, Ct)).Where(m => m.Kind == ChatKinds.Text).Select(m => m.Text!)];

    private async Task<ChatMessageState> StateAsync(TestNode node, string id) => (await node.GroupChat.GetMessageAsync(group.Id, id, Ct))!.State;

    private GroupChatMessageBody Signed(TestNode author, string text, long number)
    {
        X509Certificate2 certificate = author.Get<ShoreEngine>().Identity.Certificate;
        DateTimeOffset now = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        string id = Guid.CreateVersion7(now).ToString("N");
        using ECDsa key = certificate.GetECDsaPrivateKey()!;
        byte[] sig = GroupChatSignature.SignMessage(
            key, new GroupChatContent(group.Id, id, author.Id, now.ToUnixTimeMilliseconds(), ChatKinds.Text, text, 0, null, null, Number: number));
        return new GroupChatMessageBody(
            id, author.Id.Value, "x", certificate.PublicKey.ExportSubjectPublicKeyInfo(), now, ChatKinds.Text, sig, text, Number: number > 0 ? number : null);
    }

    private async Task<int> PostAsync<T>(TestNode from, TestNode to, string what, T body)
    {
        using HttpResponseMessage response = await from.Client.SendAsync(
            to.Id,
            b => new HttpRequestMessage(HttpMethod.Post, new Uri(b, $"chat/groups/{group.Id}/{what}")) { Content = JsonContent.Create(body) },
            TimeSpan.FromSeconds(10),
            Ct);
        return (int)response.StatusCode;
    }

    private static async Task<long> CountAsync(TestNode node, string sql)
    {
        await using SqliteConnection connection = await node.Get<SqliteDatabase>().OpenAsync(Ct);
        return await connection.ExecuteScalarAsync<long>(sql);
    }

    private static async Task ExecuteAsync(TestNode node, string sql, object? parameters = null)
    {
        await using SqliteConnection connection = await node.Get<SqliteDatabase>().OpenAsync(Ct);
        await connection.ExecuteAsync(sql, parameters);
    }

    private static Task WaitUntil(Func<bool> condition) => WaitUntil(() => Task.FromResult(condition()));

    private static async Task WaitUntil(Func<Task<bool>> condition)
    {
        DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (!await condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Condition not met within 15s.");
            await Task.Delay(50, Ct);
        }
    }

    private sealed class KeepsThirtyDays : IPolicyProvider
    {
        public string? GetString(string name) => null;

        public int? GetInt32(string name) => name == PolicyNames.GroupServerMessageDays ? 30 : null;

        public bool? GetBoolean(string name) => null;

        public IReadOnlyList<string>? GetStringList(string name) => null;
    }
}
