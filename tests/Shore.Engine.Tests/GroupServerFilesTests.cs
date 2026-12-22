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
using Shore.Engine.Chat;
using Shore.Engine.Groups;
using Shore.Engine.Storage;
using Shore.Engine.Transfers;

namespace Shore.Engine.Tests;

/// <summary>G5: files to a group on a group server go through it (docs/23-group-server.md §5.4).</summary>
public sealed class GroupServerFilesTests : IAsyncLifetime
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
            s.AddSingleton<IPolicyProvider>(new OneGigabyte());
        });
        huy = await StartAsync("Huy", new FakeThumbnails());
        mai = await StartAsync("Mai");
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
    public async Task Files_wait_at_the_server_for_who_comes_after_their_author_left()
    {
        // More than one part, exactly one, empty, and in a folder.
        string folder = Path.Combine(huy.WorkDirectory, "bản dựng");
        Directory.CreateDirectory(Path.Combine(folder, "sub"));
        byte[] big = RandomNumberGenerator.GetBytes((2 * GroupServerFiles.PartBytes) + 12345);
        byte[] one = RandomNumberGenerator.GetBytes(GroupServerFiles.PartBytes);
        await File.WriteAllBytesAsync(Path.Combine(folder, "app.zip"), big, Ct);
        await File.WriteAllBytesAsync(Path.Combine(folder, "sub", "một.bin"), one, Ct);
        await File.WriteAllBytesAsync(Path.Combine(folder, "sub", "rỗng.txt"), [], Ct);
        string offerId = await SendAsync([folder], "Bản 1.2");

        // Up, and only there: Huy may go.
        await WaitUntil(() => Sent(offerId).State == OfferState.Done);
        Assert.Equal((server.Id, RecipientState.Completed), (Sent(offerId).Upload!.DeviceId, Sent(offerId).Upload!.State));
        Assert.InRange(Sent(offerId).ExpiresAt, DateTimeOffset.UtcNow.AddDays(6.9), DateTimeOffset.UtcNow.AddDays(7.1));
        DeviceId huyId = huy.Id;
        off = huy;
        await huy.DisposeAsync();

        ReceivedOffer got = await ArrivedAsync(mai, offerId);
        Assert.Equal((huyId, server.Id, group.Id, "Bản 1.2"), (got.SenderId, got.Server!.Value, got.GroupId, got.Note));
        await DownloadAsync(mai, got);

        string received = Path.Combine(mai.DownloadDirectory, "bản dựng");
        Assert.Equal(big, await File.ReadAllBytesAsync(Path.Combine(received, "app.zip"), Ct));
        Assert.Equal(one, await File.ReadAllBytesAsync(Path.Combine(received, "sub", "một.bin"), Ct));
        Assert.Empty(await File.ReadAllBytesAsync(Path.Combine(received, "sub", "rỗng.txt"), Ct));
    }

    [Fact]
    public async Task Who_joins_later_sees_the_files_still_kept_without_being_told_and_their_author_sees_who_has_them()
    {
        string offerId = await SendAsync([await FileAsync("a.bin", 1000)]);
        await DownloadAsync(mai, await ArrivedAsync(mai, offerId));
        await WaitUntil(() => Sent(offerId).People.Count == 1);
        Assert.Equal(mai.Id, Assert.Single(Sent(offerId).People).DeviceId);

        await using TestNode tuan = await StartAsync("Tuấn");
        int told = 0;
        tuan.Inbox.OfferArrived += (_, _) => told++;
        await JoinAsync(tuan);
        await DownloadAsync(tuan, await ArrivedAsync(tuan, offerId));

        Assert.Equal(0, told);
        await WaitUntil(() => Sent(offerId).People.Count == 2);
        // Kept over a restart of the author's app.
        Assert.Equal(3, await CountAsync(huy, "SELECT COUNT(*) FROM OfferRecipients WHERE State = 'completed';"));
    }

    [Fact]
    public async Task A_picture_shows_small_from_the_server_before_it_is_downloaded()
    {
        string offerId = await SendAsync([await FileAsync("ảnh.jpg", 5000)]);

        await ArrivedAsync(mai, offerId);
        await WaitUntil(() => Received(mai, offerId)!.Files[0].PreviewPath is not null);

        Assert.Equal(FakeThumbnails.Jpeg, await File.ReadAllBytesAsync(Received(mai, offerId)!.Files[0].PreviewPath!, Ct));
    }

    [Fact]
    public async Task Text_alone_goes_through_the_server_too()
    {
        string offerId = await SendAsync([], "https://example.com/tài-liệu");

        ReceivedOffer got = await ArrivedAsync(mai, offerId);

        Assert.Equal((InboxState.Completed, "https://example.com/tài-liệu"), (got.State, got.Note));
        await WaitUntil(() => Sent(offerId).State == OfferState.Done);
        Assert.False(Sent(offerId).CanWithdraw);
    }

    [Fact]
    public async Task An_upload_goes_on_from_where_it_ended()
    {
        byte[] content = RandomNumberGenerator.GetBytes(GroupServerFiles.PartBytes + 700);
        OfferManifest manifest = Manifest(("a.bin", content.Length));
        string part = $"offers/{manifest.OfferId}/files/f0/parts?at=";
        Assert.False((await OfferAsync(huy, manifest)).Done);

        Assert.Equal(GroupServerFiles.PartBytes, (await PartAsync(huy, part + 0, content[..GroupServerFiles.PartBytes])).Received);

        // Offered again after a break: what is there is told. A part from anywhere else changes nothing.
        Assert.Equal(GroupServerFiles.PartBytes, (await OfferAsync(huy, manifest)).Received!["f0"]);
        Assert.Equal(GroupServerFiles.PartBytes, (await PartAsync(huy, part + 0, content[..10])).Received);
        // Not signed off before all of it is there.
        Assert.Equal(409, await StatusAsync(huy, $"offers/{manifest.OfferId}/signed", Json(Signed(huy, manifest, content))));
        Assert.Equal(content.Length, (await PartAsync(huy, part + GroupServerFiles.PartBytes, content[GroupServerFiles.PartBytes..])).Received);
        Assert.Equal(200, await StatusAsync(huy, $"offers/{manifest.OfferId}/signed", Json(Signed(huy, manifest, content))));

        await DownloadAsync(mai, await ArrivedAsync(mai, manifest.OfferId));
        Assert.True((await OfferAsync(huy, manifest)).Done);
    }

    [Fact]
    public async Task An_upload_goes_on_after_the_server_restarts()
    {
        byte[] content = RandomNumberGenerator.GetBytes((2 * GroupServerFiles.PartBytes) + 700);
        OfferManifest manifest = Manifest(("a.bin", content.Length));
        await OfferAsync(huy, manifest);
        await PartAsync(huy, $"offers/{manifest.OfferId}/files/f0/parts?at=0", content[..GroupServerFiles.PartBytes]);

        GroupServerFiles restarted = Restarted();
        Assert.Equal(GroupServerFiles.PartBytes, Value<GroupUploadState>(await restarted.HandleOfferAsync(huy.Id, manifest)).Received!["f0"]);
        await UploadAsync(restarted, manifest, content, GroupServerFiles.PartBytes);
        Assert.True(Value<GroupUploadState>(await restarted.HandleSignedAsync(huy.Id, manifest.OfferId, Signed(huy, manifest, content))).Done);
    }

    [Fact]
    public async Task What_the_disk_lost_when_the_server_went_down_goes_up_again()
    {
        byte[] content = RandomNumberGenerator.GetBytes(GroupServerFiles.PartBytes + 700);
        OfferManifest manifest = Manifest(("a.bin", content.Length));
        await OfferAsync(huy, manifest);
        await PartAsync(huy, $"offers/{manifest.OfferId}/files/f0/parts?at=0", content[..GroupServerFiles.PartBytes]);
        await File.WriteAllBytesAsync(Path.Combine(FolderOf(manifest.OfferId), "0"), new byte[GroupServerFiles.PartBytes], Ct);

        GroupServerFiles restarted = Restarted();
        await UploadAsync(restarted, manifest, content, GroupServerFiles.PartBytes);
        // The author tries again later, instead of being told it is gone for good.
        Assert.Equal(ApiErrorCodes.Busy, Assert.IsType<ProblemPeerResponse>(
            await restarted.HandleSignedAsync(huy.Id, manifest.OfferId, Signed(huy, manifest, content))).Code);
        Assert.Empty(Value<GroupUploadState>(await restarted.HandleOfferAsync(huy.Id, manifest)).Received!);
        await UploadAsync(restarted, manifest, content, 0);
        Assert.True(Value<GroupUploadState>(await restarted.HandleSignedAsync(huy.Id, manifest.OfferId, Signed(huy, manifest, content))).Done);
    }

    [Fact]
    public async Task A_download_the_app_closed_during_says_so()
    {
        string offerId = await SendAsync([await FileAsync("a.bin", 10)]);
        await ArrivedAsync(mai, offerId);
        await ExecuteAsync(mai, "UPDATE InboxOffers SET State = 'downloading';");

        await mai.Inbox.LoadAsync(Ct);

        Assert.Equal((InboxState.Failed, "App đã tắt khi đang tải."), (Received(mai, offerId)!.State, Received(mai, offerId)!.Error));
    }

    [Fact]
    public async Task What_is_not_as_its_author_signed_reaches_nobody()
    {
        byte[] content = RandomNumberGenerator.GetBytes(100);
        OfferManifest manifest = Manifest(("a.bin", content.Length));
        await OfferAsync(huy, manifest);
        await PartAsync(huy, $"offers/{manifest.OfferId}/files/f0/parts?at=0", content);
        GroupOfferBody signed = Signed(huy, manifest, content);

        // Changed after signing, or signed by someone else.
        Assert.Equal(400, await StatusAsync(huy, $"offers/{manifest.OfferId}/signed", Json(signed with { Note = "Khác" })));
        Assert.Equal(400, await StatusAsync(huy, $"offers/{manifest.OfferId}/signed", Json(Signed(mai, manifest, content))));
        Assert.Equal(404, await StatusAsync(mai, $"offers/{manifest.OfferId}/signed", Json(Signed(mai, manifest, content))));
        // Other bytes than were signed: gone for good.
        Assert.Equal(409, await StatusAsync(huy, $"offers/{manifest.OfferId}/signed", Json(Signed(huy, manifest, [1, 2, 3]))));
        Assert.Equal(410, await StatusAsync(huy, "inbox/offers", Json(manifest)));
        Assert.Null(Received(mai, manifest.OfferId));

        // Changed on the server's disk: the member finds out.
        string offerId = await SendAsync([await FileAsync("b.bin", 1000)]);
        await ArrivedAsync(mai, offerId);
        await File.WriteAllBytesAsync(Path.Combine(FolderOf(offerId), "0"), new byte[1000], Ct);
        mai.Inbox.Download(new OfferKey(huy.Id, offerId));
        await WaitUntil(() => Received(mai, offerId)!.State == InboxState.Failed);
        Assert.False(Directory.Exists(mai.DownloadDirectory) && Directory.EnumerateFiles(mai.DownloadDirectory, "*", SearchOption.AllDirectories).Any());
    }

    [Fact]
    public async Task A_group_keeps_no_more_than_its_quota()
    {
        Assert.False((await OfferAsync(huy, Manifest(("a.bin", 600L << 20)))).Done);

        // Mai's counts with Huy's: it is the group's.
        Assert.Equal(507, await StatusAsync(mai, "inbox/offers", Json(Manifest(("b.bin", 600L << 20)))));
        Assert.Equal(1, await CountAsync(server, "SELECT COUNT(*) FROM ServerOffers;"));

        // Refused, the author is told why and does not try again.
        await ExecuteAsync(server, "UPDATE ServerOffers SET TotalBytes = 1073741824;");
        string offerId = await SendAsync([await FileAsync("c.bin", 10)]);
        await WaitUntil(() => Sent(offerId).Upload!.State == RecipientState.Failed);
        Assert.Equal(ApiErrorCodes.QuotaExceeded, Sent(offerId).ServerError);
    }

    [Fact]
    public async Task Files_go_when_their_time_is_over_and_the_card_says_so()
    {
        string offerId = await SendAsync([await FileAsync("a.bin", 1000)]);
        await ArrivedAsync(mai, offerId);
        Assert.True(File.Exists(Path.Combine(FolderOf(offerId), "0")));

        await ExecuteAsync(server, "UPDATE ServerOffers SET ExpiresAt = 1; UPDATE ServerChatLog SET Body = REPLACE(Body, '\"expiresAt\":\"2', '\"expiresAt\":\"1') WHERE Kind = 'offer';");
        // Refused from that moment, not from the next clean-up.
        Assert.Equal(410, await GetAsync(mai, $"offers/{offerId}/files/f0"));
        await server.Get<GroupServerFiles>().ExpireAsync();

        Assert.False(Directory.Exists(FolderOf(offerId)));
        await using TestNode tuan = await StartAsync("Tuấn");
        await JoinAsync(tuan);
        Assert.Equal(InboxState.Expired, (await ArrivedAsync(tuan, offerId)).State);
    }

    [Fact]
    public async Task Stopping_and_taking_back_remove_the_files_from_the_server()
    {
        string stopped = await SendAsync([await FileAsync("a.bin", 1000)]);
        string recalled = await SendAsync([await FileAsync("b.bin", 1000)]);
        await ArrivedAsync(mai, stopped);
        await ArrivedAsync(mai, recalled);
        await WaitUntil(() => Sent(stopped).CanWithdraw && Sent(recalled).State == OfferState.Done);

        await huy.Offers.WithdrawAsync(stopped);
        Assert.True(await huy.GroupChat.RecallOfferAsync(group.Id, recalled, Ct));

        await WaitUntil(() => Received(mai, stopped)!.State == InboxState.Withdrawn && Received(mai, recalled)!.Recalled);
        Assert.False(Received(mai, stopped)!.Recalled);
        Assert.False(Directory.Exists(FolderOf(stopped)));
        Assert.False(Directory.Exists(FolderOf(recalled)));
        Assert.Equal(410, await GetAsync(mai, $"offers/{stopped}/files/f0"));
        // Who joins later sees neither.
        await using TestNode tuan = await StartAsync("Tuấn");
        await JoinAsync(tuan);
        await ArrivedAsync(tuan, await SendAsync([await FileAsync("c.bin", 10)]));
        Assert.Single(tuan.Inbox.GetOffers());
    }

    [Fact]
    public async Task Only_members_of_now_download_and_only_the_author_changes()
    {
        string offerId = await SendAsync([await FileAsync("a.bin", 1000)]);
        await ArrivedAsync(mai, offerId);
        Assert.Equal(200, await GetAsync(mai, $"offers/{offerId}/files/f0"));

        // Someone else's: neither stopped nor taken back.
        Assert.Equal(204, await StatusAsync(mai, $"inbox/offers/{offerId}/withdrawn", Json("")));
        Assert.Equal(200, await GetAsync(mai, $"offers/{offerId}/files/f0"));
        await using TestNode stranger = await StartAsync("Lạ");
        Assert.Equal(403, await GetAsync(stranger, $"offers/{offerId}/files/f0"));

        await huy.Groups.RemoveMemberAsync(group.Id, mai.Id);
        Assert.Equal(403, await GetAsync(mai, $"offers/{offerId}/files/f0"));

        // Closed: nothing stays.
        await huy.Groups.CloseAsync(group.Id);
        await WaitUntil(() => !Directory.Exists(FolderOf(offerId)));
        Assert.Equal(0, await CountAsync(server, "SELECT COUNT(*) FROM ServerOffers;"));
    }

    [Fact]
    public async Task A_download_running_when_its_member_is_removed_stops_there()
    {
        const int Size = 64 << 20;
        string offerId = await SendAsync([await FileAsync("a.bin", Size)]);
        await ArrivedAsync(mai, offerId);
        using HttpResponseMessage response = await mai.Client.SendAsync(
            server.Id, b => new HttpRequestMessage(HttpMethod.Get, new Uri(b, $"offers/{offerId}/files/f0")), TimeSpan.FromSeconds(10), Ct,
            HttpCompletionOption.ResponseHeadersRead);
        await using Stream body = await response.Content.ReadAsStreamAsync(Ct);
        byte[] buffer = new byte[1 << 20];
        long received = await body.ReadAsync(buffer, Ct);

        await huy.Groups.RemoveMemberAsync(group.Id, mai.Id);

        // What was already on its way still comes, not the rest.
        await Assert.ThrowsAnyAsync<IOException>(async () =>
        {
            while (await body.ReadAsync(buffer, Ct) is > 0 and int read)
            {
                received += read;
            }
        });
        Assert.InRange(received, 1, Size / 2);
    }

    [Fact]
    public async Task To_some_members_only_files_go_straight_and_with_the_server_down_the_others_wait()
    {
        await using TestNode tuan = await StartAsync("Tuấn");
        await JoinAsync(tuan);
        huy.Sees(mai);
        PreparedOffer files = OfferService.Prepare([await FileAsync("a.bin", 10)]);
        string some = await huy.Offers.CreateAsync(files, [mai.Id], null, false, group.Id, Ct);
        Assert.Null(Sent(some).Server);
        await WaitUntil(() => Received(mai, some) is { Server: null });

        off = server;
        await server.DisposeAsync();
        string all = await huy.Offers.CreateAsync(files, [mai.Id, tuan.Id], null, false, group.Id, Ct);

        await WaitUntil(() => Sent(all) is { State: OfferState.Open, ReachedNobody: true } s && s.Upload!.State == RecipientState.Pending);
        Assert.Null(Received(mai, all));
    }

    // ───────────── Helpers ─────────────

    private async Task<TestNode> StartAsync(string name, IThumbnailMaker? thumbnails = null)
    {
        TestNode node = await TestNode.StartAsync(name, services: s =>
        {
            if (thumbnails is not null)
            {
                s.AddSingleton(thumbnails);
            }
        });
        // The members only know the server: nothing can go straight between them.
        node.Sees(server);
        server.Sees(node);
        return node;
    }

    private async Task JoinAsync(TestNode member)
    {
        await member.Groups.RequestJoinAsync(server.Id, group.Id, group.Name, null, Ct);
        await WaitUntil(() => huy.Groups.GetRequests(group.Id).Any(r => r.PeerId == member.Id));
        await huy.Groups.ApproveAsync(group.Id, member.Id);
        await WaitUntil(() => member.GroupStore.Get(group.Id) is { Role: GroupRole.Member } && huy.GroupStore.IsMember(group.Id, member.Id));
    }

    private async Task<string> FileAsync(string name, int size)
    {
        string path = Path.Combine(huy.WorkDirectory, name);
        await File.WriteAllBytesAsync(path, RandomNumberGenerator.GetBytes(size), Ct);
        return path;
    }

    private Task<string> SendAsync(string[] paths, string? note = null) => huy.Offers.CreateAsync(
        OfferService.Prepare(paths), [.. huy.GroupStore.Get(group.Id)!.People.Select(p => p.DeviceId).Where(id => id != huy.Id)], note, false, group.Id, Ct);

    private SentOffer Sent(string offerId) => huy.Offers.GetOffers().Single(o => o.OfferId == offerId);

    private static ReceivedOffer? Received(TestNode node, string offerId) => node.Inbox.GetOffers().SingleOrDefault(o => o.OfferId == offerId);

    private static async Task<ReceivedOffer> ArrivedAsync(TestNode node, string offerId)
    {
        await WaitUntil(() => Received(node, offerId) is not null);
        return Received(node, offerId)!;
    }

    private static async Task DownloadAsync(TestNode node, ReceivedOffer offer)
    {
        node.Inbox.Download(new OfferKey(offer.SenderId, offer.OfferId));
        await WaitUntil(() => Received(node, offer.OfferId)!.State is InboxState.Completed or InboxState.Failed);
        Assert.Equal((InboxState.Completed, null), (Received(node, offer.OfferId)!.State, Received(node, offer.OfferId)!.Error));
    }

    /// <summary>The server's files as after a restart: only what is on disk and in the database.</summary>
    private GroupServerFiles Restarted() => ActivatorUtilities.CreateInstance<GroupServerFiles>(server.Get<IServiceProvider>());

    private async Task UploadAsync(GroupServerFiles files, OfferManifest manifest, byte[] content, int from)
    {
        for (int at = from; at < content.Length; at += GroupServerFiles.PartBytes)
        {
            int end = Math.Min(at + GroupServerFiles.PartBytes, content.Length);
            PeerResponse response = await files.HandlePartAsync(huy.Id, manifest.OfferId, "f0", at, new MemoryStream(content[at..end]), Ct);
            Assert.Equal(end, Value<GroupUploadPart>(response).Received);
        }
    }

    private static T Value<T>(PeerResponse response) => Assert.IsType<T>(Assert.IsType<JsonPeerResponse>(response).Value);

    private string FolderOf(string offerId) => Path.Combine(server.Get<AppPaths>().GroupFilesDirectory, group.Id, offerId);

    private OfferManifest Manifest(params (string Name, long Size)[] files)
    {
        DateTimeOffset now = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        return new OfferManifest(
            Guid.NewGuid().ToString("N"), now, now.AddDays(1), null, files.Sum(f => f.Size),
            [.. files.Select((f, i) => new OfferFileEntry($"f{i}", f.Name, f.Size, now))], group.Id);
    }

    /// <summary>The list of a manifest of one file with this content.</summary>
    private GroupOfferBody Signed(TestNode author, OfferManifest manifest, byte[] content)
    {
        X509Certificate2 certificate = author.Get<ShoreEngine>().Identity.Certificate;
        var list = new GroupOfferBody(
            manifest.OfferId, manifest.CreatedAt, manifest.Note,
            [.. manifest.Files.Select(f => new GroupOfferFile(f.FileId, f.RelativePath, f.Size, f.ModifiedAt, Convert.ToHexStringLower(SHA256.HashData(content))))],
            certificate.PublicKey.ExportSubjectPublicKeyInfo(), []);
        using ECDsa key = certificate.GetECDsaPrivateKey()!;
        return list with { Sig = GroupChatSignature.SignOffer(key, group.Id, author.Id, list) };
    }

    private async Task<GroupUploadState> OfferAsync(TestNode from, OfferManifest manifest)
    {
        using HttpResponseMessage response = await PostAsync(from, "inbox/offers", Json(manifest));
        return await PeerClient.ReadAsync<GroupUploadState>(response, Ct);
    }

    private async Task<GroupUploadPart> PartAsync(TestNode from, string path, byte[] bytes)
    {
        using HttpResponseMessage response = await PostAsync(from, path, () => new ByteArrayContent(bytes));
        return await PeerClient.ReadAsync<GroupUploadPart>(response, Ct);
    }

    private async Task<int> StatusAsync(TestNode from, string path, Func<HttpContent> content)
    {
        using HttpResponseMessage response = await PostAsync(from, path, content);
        return (int)response.StatusCode;
    }

    private async Task<int> GetAsync(TestNode from, string path)
    {
        using HttpResponseMessage response = await from.Client.SendAsync(
            server.Id, b => new HttpRequestMessage(HttpMethod.Get, new Uri(b, path)), TimeSpan.FromSeconds(10), Ct);
        return (int)response.StatusCode;
    }

    private Task<HttpResponseMessage> PostAsync(TestNode from, string path, Func<HttpContent> content) => from.Client.SendAsync(
        server.Id, b => new HttpRequestMessage(HttpMethod.Post, new Uri(b, path)) { Content = content() }, TimeSpan.FromSeconds(10), Ct);

    private static Func<HttpContent> Json<T>(T body) => () => JsonContent.Create(body);

    private static async Task<long> CountAsync(TestNode node, string sql)
    {
        await using SqliteConnection connection = await node.Get<SqliteDatabase>().OpenAsync(Ct);
        return await connection.ExecuteScalarAsync<long>(sql);
    }

    private static async Task ExecuteAsync(TestNode node, string sql)
    {
        await using SqliteConnection connection = await node.Get<SqliteDatabase>().OpenAsync(Ct);
        await connection.ExecuteAsync(sql);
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

    private sealed class FakeThumbnails : IThumbnailMaker
    {
        public static readonly byte[] Jpeg = [0xFF, 0xD8, 1, 2, 3];

        public byte[]? Make(Stream picture, int maxSize) => Jpeg;
    }

    private sealed class OneGigabyte : IPolicyProvider
    {
        public string? GetString(string name) => null;

        public int? GetInt32(string name) => name == PolicyNames.GroupServerFileQuotaGB ? 1 : null;

        public bool? GetBoolean(string name) => null;

        public IReadOnlyList<string>? GetStringList(string name) => null;
    }
}
