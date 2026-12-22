using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Dapper;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Shore.Core.Discovery;
using Shore.Core.Identity;
using Shore.Core.Platform;
using Shore.Engine.Api;
using Shore.Engine.Chat;
using Shore.Engine.Monitoring;
using Shore.Engine.Settings;
using Shore.Engine.Storage;
using Shore.Engine.Transfers;
using Shore.Engine.Trust;

namespace Shore.Engine.Tests;

/// <summary>Sending and receiving files between real engines over HTTPS (docs/06-file-transfer.md).</summary>
public sealed class TransferTests : IAsyncLifetime
{
    private TestNode a = null!;
    private TestNode b = null!;

    public async ValueTask InitializeAsync()
    {
        a = await TestNode.StartAsync("A");
        b = await TestNode.StartAsync("B");
        await a.ConnectAsync(b);
    }

    public async ValueTask DisposeAsync()
    {
        await a.DisposeAsync();
        await b.DisposeAsync();
    }

    [Fact]
    public async Task Recipient_sees_the_offer_and_downloads_an_identical_copy()
    {
        byte[] content = RandomNumberGenerator.GetBytes(5 * 1024 * 1024 + 7);
        string source = WriteFile(a, "build.zip", content);

        string offerId = await SendAsync(a, [source], b.Id, note: "Bản build");
        ReceivedOffer offer = await WaitForOfferAsync(b, offerId);
        Assert.Equal(InboxState.New, offer.State);
        Assert.Equal("Bản build", offer.Note);
        Assert.Equal(content.Length, offer.TotalBytes);

        ReceivedOffer done = await DownloadAsync(b, offer);

        Assert.Equal(InboxState.Completed, done.State);
        string received = Assert.Single(done.Files).FinalPath!;
        Assert.Equal(Path.Combine(b.DownloadDirectory, "build.zip"), received);
        Assert.Equal(content, await File.ReadAllBytesAsync(received, Ct));
        Assert.Equal(File.GetLastWriteTimeUtc(source).ToString("s"), File.GetLastWriteTimeUtc(received).ToString("s"));
        await WaitUntil(() => a.Offers.GetOffers().Single().State == OfferState.Done);
        Assert.Equal(RecipientState.Completed, a.Offers.GetOffers().Single().Recipients.Single().State);
    }

    [Fact]
    public async Task Folders_keep_their_structure_including_empty_ones()
    {
        string root = Path.Combine(a.WorkDirectory, "project");
        Directory.CreateDirectory(Path.Combine(root, "src", "core"));
        Directory.CreateDirectory(Path.Combine(root, "empty"));
        await File.WriteAllTextAsync(Path.Combine(root, "readme.md"), "hello", Ct);
        await File.WriteAllTextAsync(Path.Combine(root, "src", "core", "main.cs"), "class A {}", Ct);
        await File.WriteAllTextAsync(Path.Combine(root, "Thumbs.db"), "skip me", Ct);

        string offerId = await SendAsync(a, [root], b.Id);
        ReceivedOffer done = await DownloadAsync(b, await WaitForOfferAsync(b, offerId));

        Assert.Equal(InboxState.Completed, done.State);
        string received = Path.Combine(b.DownloadDirectory, "project");
        Assert.Equal("hello", await File.ReadAllTextAsync(Path.Combine(received, "readme.md"), Ct));
        Assert.Equal("class A {}", await File.ReadAllTextAsync(Path.Combine(received, "src", "core", "main.cs"), Ct));
        Assert.True(Directory.Exists(Path.Combine(received, "empty")));
        Assert.False(File.Exists(Path.Combine(received, "Thumbs.db")));
    }

    [Fact]
    public async Task Existing_files_are_never_overwritten()
    {
        Directory.CreateDirectory(b.DownloadDirectory);
        await File.WriteAllTextAsync(Path.Combine(b.DownloadDirectory, "report.txt"), "mine", Ct);
        string source = WriteFile(a, "report.txt", "theirs"u8.ToArray());

        string offerId = await SendAsync(a, [source], b.Id);
        ReceivedOffer done = await DownloadAsync(b, await WaitForOfferAsync(b, offerId));

        Assert.Equal(Path.Combine(b.DownloadDirectory, "report (1).txt"), done.Files.Single().FinalPath);
        Assert.Equal("mine", await File.ReadAllTextAsync(Path.Combine(b.DownloadDirectory, "report.txt"), Ct));
        Assert.Equal("theirs", await File.ReadAllTextAsync(done.Files.Single().FinalPath!, Ct));
    }

    [Fact]
    public async Task Offer_from_a_peer_that_is_not_trusted_is_refused()
    {
        await using TestNode stranger = await TestNode.StartAsync("Stranger");
        stranger.Sees(b);
        await stranger.Trust.SetTrustedAsync(b.Id, "B", "HOST", Ct); // one-sided: B never accepted

        await SendAsync(stranger, [WriteFile(stranger, "x.bin", [1, 2, 3])], b.Id);

        await WaitUntil(() => stranger.Offers.GetOffers().Single().Recipients.Single().State == RecipientState.Failed);
        Assert.Empty(b.Inbox.GetOffers());
    }

    [Fact]
    public async Task Only_recipients_may_download()
    {
        await using TestNode c = await TestNode.StartAsync("C");
        await a.ConnectAsync(c);
        string offerId = await SendAsync(a, [WriteFile(a, "secret.bin", [1, 2, 3])], b.Id);

        using HttpResponseMessage response = await c.Client.SendAsync(
            a.Id, u => new HttpRequestMessage(HttpMethod.Get, new Uri(u, $"offers/{offerId}/files/f0")), TimeSpan.FromSeconds(10), Ct);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        PeerApiException error = await Assert.ThrowsAsync<PeerApiException>(() => PeerClient.EnsureSuccessAsync(response, Ct));
        Assert.Equal(ApiErrorCodes.NotRecipient, error.Code);
    }

    [Fact]
    public async Task Changed_source_file_fails_the_download_and_is_flagged_to_the_sender()
    {
        string source = WriteFile(a, "notes.txt", "v1"u8.ToArray());
        string offerId = await SendAsync(a, [source], b.Id);
        ReceivedOffer offer = await WaitForOfferAsync(b, offerId);

        await File.WriteAllTextAsync(source, "version 2", Ct);
        ReceivedOffer done = await DownloadAsync(b, offer);

        Assert.Equal(InboxState.Failed, done.State);
        Assert.Contains("thay đổi", done.Error);
        Assert.True(a.Offers.GetOffers().Single().HasChangedFiles);
        Assert.Empty(Directory.GetFiles(b.DownloadDirectory, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Withdrawn_offer_cannot_be_downloaded()
    {
        string offerId = await SendAsync(a, [WriteFile(a, "draft.docx", [1, 2, 3])], b.Id);
        ReceivedOffer offer = await WaitForOfferAsync(b, offerId);

        await a.Offers.WithdrawAsync(offerId);

        await WaitUntil(() => b.Inbox.Get(new OfferKey(a.Id, offerId))!.State == InboxState.Withdrawn);
        b.Inbox.Download(new OfferKey(offer.SenderId, offerId));
        Assert.Equal(InboxState.Withdrawn, b.Inbox.Get(new OfferKey(a.Id, offerId))!.State);
    }

    [Fact]
    public async Task Declining_finishes_the_offer_for_the_sender()
    {
        string offerId = await SendAsync(a, [WriteFile(a, "spam.zip", [1])], b.Id);
        await WaitForOfferAsync(b, offerId);

        await b.Inbox.DeclineAsync(new OfferKey(a.Id, offerId));

        await WaitUntil(() => a.Offers.GetOffers().Single().State == OfferState.Done);
        Assert.Equal(RecipientState.Declined, a.Offers.GetOffers().Single().Recipients.Single().State);
    }

    [Fact]
    public async Task Offline_recipient_gets_the_offer_when_it_comes_online()
    {
        a.Directory.Remove(b.Id); // A does not see B and knows no address for it
        string offerId = await SendAsync(a, [WriteFile(a, "later.txt", "hi"u8.ToArray())], b.Id);
        await Task.Delay(500, Ct);
        Assert.Equal(RecipientState.Pending, a.Offers.GetOffers().Single().Recipients.Single().State);

        a.Sees(b);

        await WaitForOfferAsync(b, offerId);
        await WaitUntil(() => a.Offers.GetOffers().Single().Recipients.Single().State == RecipientState.Delivered);
    }

    [Fact]
    public async Task An_offer_delivered_late_keeps_when_it_was_sent()
    {
        a.Directory.Remove(b.Id);
        string offerId = await SendAsync(a, [WriteFile(a, "later.txt", "hi"u8.ToArray())], b.Id);
        await Task.Delay(1500, Ct);
        a.Sees(b);

        ReceivedOffer received = await WaitForOfferAsync(b, offerId);

        // Ordered among the messages by when it was sent, as the sender orders it, not by when it arrived.
        Assert.Equal(a.Offers.GetOffers().Single().CreatedAt.ToUnixTimeMilliseconds(), received.SentAt.ToUnixTimeMilliseconds());
        Assert.True(received.ReceivedAt - received.SentAt >= TimeSpan.FromSeconds(1));
    }

    [Fact(Skip = "Only Windows refuses to share a file another program is writing", SkipType = typeof(TestPlatform), SkipUnless = nameof(TestPlatform.IsWindows))]
    public async Task File_open_for_writing_is_sent_as_a_temporary_copy()
    {
        string source = WriteFile(a, "app.log", "line 1\n"u8.ToArray());
        await using var writer = new FileStream(source, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);

        PreparedOffer prepared = OfferService.Prepare([source]);
        Assert.True(Assert.Single(prepared.LockedFiles).IsLocked);

        string offerId = await a.Offers.CreateAsync(prepared, [b.Id], null, snapshotLocked: true, groupId: null, Ct);
        ReceivedOffer done = await DownloadAsync(b, await WaitForOfferAsync(b, offerId));

        Assert.Equal(InboxState.Completed, done.State);
        Assert.Equal("line 1\n", await File.ReadAllTextAsync(done.Files.Single().FinalPath!, Ct));
    }

    [Fact(Skip = "Only Windows refuses to share a file another program is writing", SkipType = typeof(TestPlatform), SkipUnless = nameof(TestPlatform.IsWindows))]
    public async Task Locked_files_are_left_out_without_a_snapshot()
    {
        string locked = WriteFile(a, "db.mdf", [1, 2, 3]);
        string normal = WriteFile(a, "readme.txt", "ok"u8.ToArray());
        await using var writer = new FileStream(locked, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);

        string offerId = await a.Offers.CreateAsync(OfferService.Prepare([locked, normal]), [b.Id], null, snapshotLocked: false, groupId: null, Ct);
        ReceivedOffer offer = await WaitForOfferAsync(b, offerId);

        Assert.Equal("readme.txt", Assert.Single(offer.Files).RelativePath);
    }

    [Fact]
    public async Task Text_alone_arrives_received_and_completes_the_offer()
    {
        const string link = "https://example.com/build/1234?ref=chat";
        string offerId = await SendAsync(a, [], b.Id, link);

        ReceivedOffer offer = await WaitForOfferAsync(b, offerId);
        Assert.Equal(link, offer.Note);
        Assert.Empty(offer.Files);
        Assert.Equal(InboxState.Completed, offer.State);
        await WaitUntil(() => a.Offers.GetOffers().Single().State == OfferState.Done);
        Assert.Equal(RecipientState.Completed, a.Offers.GetOffers().Single().Recipients.Single().State);
    }

    [Fact]
    public async Task Text_up_to_the_limit_is_sent_and_nothing_at_all_is_refused()
    {
        string text = new('x', OfferService.MaxNoteLength);
        Assert.Equal(text, (await WaitForOfferAsync(b, await SendAsync(a, [], b.Id, text))).Note);

        await Assert.ThrowsAsync<ArgumentException>(() => SendAsync(a, [], b.Id, text + "x"));
        await Assert.ThrowsAsync<ArgumentException>(() => SendAsync(a, [], b.Id, "   "));
    }

    [Fact]
    public async Task Auto_accept_downloads_offers_within_the_limit_without_asking()
    {
        await b.Trust.SetAutoAcceptAsync(a.Id, 1024, Ct);

        string small = await SendAsync(a, [WriteFile(a, "small.txt", new byte[1000])], b.Id);
        string large = await SendAsync(a, [WriteFile(a, "large.bin", new byte[5000])], b.Id);

        await WaitUntil(() => b.Inbox.Get(new OfferKey(a.Id, small))?.State == InboxState.Completed);
        await WaitForOfferAsync(b, large);
        Assert.Equal(InboxState.New, b.Inbox.Get(new OfferKey(a.Id, large))!.State);
    }

    [Fact]
    public async Task Auto_accept_that_follows_settings_uses_the_limit_in_settings()
    {
        b.Get<SettingsService>().Update(s => s with { AutoAcceptLimitGb = 2048.0 / (1L << 30) });
        await b.Trust.SetAutoAcceptAsync(a.Id, TrustStore.FollowSettingsLimit, Ct);

        string small = await SendAsync(a, [WriteFile(a, "small.txt", new byte[1000])], b.Id);
        string large = await SendAsync(a, [WriteFile(a, "large.bin", new byte[5000])], b.Id);

        await WaitUntil(() => b.Inbox.Get(new OfferKey(a.Id, small))?.State == InboxState.Completed);
        await WaitForOfferAsync(b, large);
        Assert.Equal(InboxState.New, b.Inbox.Get(new OfferKey(a.Id, large))!.State);
    }

    [Fact]
    public async Task Picked_files_download_first_and_the_rest_can_follow()
    {
        string root = Path.Combine(a.WorkDirectory, "photos");
        Directory.CreateDirectory(root);
        await File.WriteAllTextAsync(Path.Combine(root, "1.jpg"), "one", Ct);
        await File.WriteAllTextAsync(Path.Combine(root, "2.jpg"), "two", Ct);
        string offerId = await SendAsync(a, [root], b.Id);
        ReceivedOffer offer = await WaitForOfferAsync(b, offerId);
        var key = new OfferKey(a.Id, offerId);
        string first = offer.Files.Single(f => f.RelativePath == "photos/1.jpg").FileId;

        b.Inbox.Download(key, [first]);
        await WaitUntil(() => b.Inbox.Get(key)!.State == InboxState.Partial);

        Assert.True(File.Exists(Path.Combine(b.DownloadDirectory, "photos", "1.jpg")));
        Assert.False(File.Exists(Path.Combine(b.DownloadDirectory, "photos", "2.jpg")));

        b.Inbox.Download(key);
        await WaitUntil(() => b.Inbox.Get(key)!.State == InboxState.Completed);
        Assert.Equal("two", await File.ReadAllTextAsync(Path.Combine(b.DownloadDirectory, "photos", "2.jpg"), Ct));
    }

    [Fact]
    public async Task A_download_the_app_closed_during_goes_on_with_the_files_picked()
    {
        const int Here = 3_000_000;
        byte[] content = RandomNumberGenerator.GetBytes(5_000_000);
        string root = Path.Combine(a.WorkDirectory, "photos");
        Directory.CreateDirectory(root);
        await File.WriteAllBytesAsync(Path.Combine(root, "1.raw"), content, Ct);
        await File.WriteAllTextAsync(Path.Combine(root, "2.raw"), "two", Ct);
        ReceivedOffer offer = await WaitForOfferAsync(b, await SendAsync(a, [root], b.Id));
        var key = new OfferKey(a.Id, offer.OfferId);
        string first = offer.Files.Single(f => f.RelativePath == "photos/1.raw").FileId;

        // As the app leaves it when it is closed while 1.raw, the only one picked, downloads.
        Directory.CreateDirectory(Path.Combine(b.DownloadDirectory, "photos"));
        string partial = Path.Combine(b.DownloadDirectory, "photos", $"1.raw.{offer.OfferId[..8]}.skpart");
        string leftover = Path.Combine(b.DownloadDirectory, "old.zip.12345678.skpart");
        await File.WriteAllBytesAsync(partial, content[..Here], Ct);
        await File.WriteAllTextAsync(leftover, "of an offer long gone", Ct);
        await ExecuteAsync(b, "UPDATE InboxOffers SET State = 'downloading';");
        await ExecuteAsync(b, $"UPDATE InboxFiles SET State = 'downloading' WHERE FileId = '{first}';");

        await b.Inbox.LoadAsync(Ct);
        await WaitUntil(() => b.Inbox.Get(key)!.State == InboxState.Partial);

        Assert.Equal(content, await File.ReadAllBytesAsync(Path.Combine(b.DownloadDirectory, "photos", "1.raw"), Ct));
        Assert.False(File.Exists(Path.Combine(b.DownloadDirectory, "photos", "2.raw")));
        Assert.Equal(content.Length - Here, a.Offers.GetOffers().Single().Recipients.Single().BytesServed);
        Assert.Empty(Directory.GetFiles(b.DownloadDirectory, "*.skpart", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task What_came_before_the_sender_was_gone_too_long_is_kept_to_go_on_later()
    {
        const int Here = 3_000_000;
        byte[] content = RandomNumberGenerator.GetBytes(5_000_000);
        await using TestNode c = await TestNode.StartAsync("C", "\"reconnectWindowSeconds\": 15");
        await a.ConnectAsync(c);
        ReceivedOffer offer = await WaitForOfferAsync(c, await SendAsync(a, [WriteFile(a, "data.bin", content)], c.Id));
        var key = new OfferKey(a.Id, offer.OfferId);
        Directory.CreateDirectory(c.DownloadDirectory);
        string partial = Path.Combine(c.DownloadDirectory, $"data.bin.{offer.OfferId[..8]}.skpart");
        await File.WriteAllBytesAsync(partial, content[..Here], Ct);

        // Nobody answers there.
        c.Directory.Observe(
            new PresencePacket { Type = PresencePacketTypes.Heartbeat, Id = a.Id.Value, Name = "peer", Port = FreePort.Tcp() }, IPAddress.Loopback);
        c.Inbox.Download(key);
        await WaitUntil(() => c.Inbox.Get(key)!.ReconnectingUntil is not null);
        Assert.Equal(1, await CountAsync(c, "SELECT COUNT(*) FROM InboxOffers JOIN InboxFiles USING (SenderId, OfferId) WHERE InboxOffers.State = 'downloading' AND InboxFiles.State = 'downloading';"));
        await WaitUntil(() => c.Inbox.Get(key)!.State == InboxState.Failed, TimeSpan.FromSeconds(40));
        Assert.Equal(Here, new FileInfo(partial).Length);

        c.Sees(a);
        ReceivedOffer done = await DownloadAsync(c, offer);

        Assert.Equal(InboxState.Completed, done.State);
        Assert.Equal(content, await File.ReadAllBytesAsync(done.Files.Single().FinalPath!, Ct));
        Assert.Equal(content.Length - Here, a.Offers.GetOffers().Single().Recipients.Single().BytesServed);
        Assert.False(File.Exists(partial));
    }

    [Fact]
    public async Task What_came_of_a_file_goes_when_it_cannot_go_on()
    {
        string offerId = await SendAsync(a, [WriteFile(a, "data.bin", RandomNumberGenerator.GetBytes(5000))], b.Id);
        ReceivedOffer offer = await WaitForOfferAsync(b, offerId);
        string partial = Path.Combine(b.DownloadDirectory, $"data.bin.{offerId[..8]}.skpart");
        Directory.CreateDirectory(b.DownloadDirectory);

        // Not what the sender has: found out at the end, and started over the next time.
        await File.WriteAllBytesAsync(partial, new byte[1000], Ct);
        Assert.Equal(InboxState.Failed, (await DownloadAsync(b, offer)).State);
        Assert.False(File.Exists(partial));

        await File.WriteAllBytesAsync(partial, new byte[1000], Ct);
        await a.Offers.WithdrawAsync(offerId);
        await WaitUntil(() => b.Inbox.Get(new OfferKey(a.Id, offerId))!.State == InboxState.Withdrawn && !File.Exists(partial));
    }

    [Fact]
    public async Task Sender_honours_range_and_if_range_for_resuming()
    {
        byte[] content = RandomNumberGenerator.GetBytes(100_000);
        string offerId = await SendAsync(a, [WriteFile(a, "data.bin", content)], b.Id);
        await WaitForOfferAsync(b, offerId);

        using HttpResponseMessage first = await Get(null, null);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var etag = first.Headers.ETag!;

        using HttpResponseMessage resumed = await Get(40_000, etag);
        Assert.Equal(HttpStatusCode.PartialContent, resumed.StatusCode);
        Assert.Equal(content[40_000..], await resumed.Content.ReadAsByteArrayAsync(Ct));

        // A stale ETag means "the file changed": the whole file comes back, which the downloader treats as an error.
        using HttpResponseMessage stale = await Get(40_000, new EntityTagHeaderValue("\"other\""));
        Assert.Equal(HttpStatusCode.OK, stale.StatusCode);

        Task<HttpResponseMessage> Get(long? from, EntityTagHeaderValue? ifRange) =>
            b.Client.SendAsync(a.Id, u =>
            {
                var request = new HttpRequestMessage(HttpMethod.Get, new Uri(u, $"offers/{offerId}/files/f0"));
                if (from is not null)
                {
                    request.Headers.Range = new RangeHeaderValue(from, null);
                    request.Headers.IfRange = new RangeConditionHeaderValue(ifRange!);
                }

                return request;
            }, TimeSpan.FromSeconds(10), Ct);
    }

    [Fact]
    public async Task Range_beyond_the_end_is_refused()
    {
        string offerId = await SendAsync(a, [WriteFile(a, "small.bin", [1, 2, 3])], b.Id);
        await WaitForOfferAsync(b, offerId);

        using HttpResponseMessage response = await b.Client.SendAsync(
            a.Id,
            u => new HttpRequestMessage(HttpMethod.Get, new Uri(u, $"offers/{offerId}/files/f0")) { Headers = { Range = new RangeHeaderValue(10, null) } },
            TimeSpan.FromSeconds(10),
            Ct);

        Assert.Equal(HttpStatusCode.RequestedRangeNotSatisfiable, response.StatusCode);
    }

    /// <summary>Compares the HTTP servers (SHORE_TEST_SERVER); run on request: -method "*Throughput*".</summary>
    [Fact(Explicit = true)]
    public async Task Throughput_over_loopback()
    {
        string path = Path.Combine(a.WorkDirectory, "big.bin");
        await using (FileStream file = File.Create(path))
        {
            file.SetLength(1024L * 1024 * 1024);
        }

        string offerId = await SendAsync(a, [path], b.Id);
        await WaitForOfferAsync(b, offerId);

        var watch = System.Diagnostics.Stopwatch.StartNew();
        using HttpResponseMessage response = await b.Client.SendAsync(
            a.Id, u => new HttpRequestMessage(HttpMethod.Get, new Uri(u, $"offers/{offerId}/files/f0")), TimeSpan.FromSeconds(10), Ct,
            HttpCompletionOption.ResponseHeadersRead);
        await using Stream body = await response.Content.ReadAsStreamAsync(Ct);
        byte[] buffer = new byte[1024 * 1024];
        long total = 0;
        int read;
        while ((read = await body.ReadAsync(buffer, Ct)) > 0)
        {
            total += read;
        }

        string server = TestNode.UseKestrel ? "Kestrel" : "MiniHttpServer";
        TestContext.Current.TestOutputHelper?.WriteLine($"{server}: {total / 1048576.0 / watch.Elapsed.TotalSeconds:F0} MB/s");
        Assert.Equal(1024L * 1024 * 1024, total);
    }

    [Fact]
    public async Task Removing_from_the_inbox_keeps_the_files_unless_asked_and_does_not_come_back()
    {
        string kept = (await DownloadAsync(b, await WaitForOfferAsync(b, await SendAsync(a, [WriteFile(a, "keep.txt", "1"u8.ToArray())], b.Id)))).Files.Single().FinalPath!;
        string folder = Path.Combine(a.WorkDirectory, "album");
        Directory.CreateDirectory(Path.Combine(folder, "2026"));
        await File.WriteAllTextAsync(Path.Combine(folder, "2026", "a.jpg"), "a", Ct);
        ReceivedOffer album = await DownloadAsync(b, await WaitForOfferAsync(b, await SendAsync(a, [folder], b.Id)));
        string received = Path.Combine(b.DownloadDirectory, "album");
        Assert.True(File.Exists(Path.Combine(received, "2026", "a.jpg")));

        var keys = b.Inbox.GetOffers().Select(o => new OfferKey(o.SenderId, o.OfferId)).ToList();
        (int removed, int filesKept) = await b.Inbox.RemoveAsync([keys.Single(k => k.OfferId != album.OfferId)], deleteFiles: false);
        Assert.Equal((1, 0), (removed, filesKept));
        Assert.True(File.Exists(kept));

        Assert.Equal((1, 0), await b.Inbox.RemoveAsync([new OfferKey(album.SenderId, album.OfferId)], deleteFiles: true));
        // The emptied folders go with the files; the download folder stays.
        Assert.False(Directory.Exists(received));
        Assert.True(Directory.Exists(b.DownloadDirectory));
        Assert.Empty(b.Inbox.GetOffers());

        await b.Inbox.LoadAsync(Ct);
        Assert.Empty(b.Inbox.GetOffers());
    }

    [Fact]
    public async Task Removing_an_unanswered_offer_declines_it()
    {
        string offerId = await SendAsync(a, [WriteFile(a, "unwanted.txt", "x"u8.ToArray())], b.Id);
        ReceivedOffer offer = await WaitForOfferAsync(b, offerId);

        await b.Inbox.RemoveAsync([new OfferKey(offer.SenderId, offer.OfferId)], deleteFiles: false);

        await WaitUntil(() => a.Offers.GetOffers().Single().Recipients.Single().State == RecipientState.Declined);
    }

    [Fact]
    public async Task Removing_a_sent_offer_withdraws_it_and_leaves_the_files_sent()
    {
        string source = WriteFile(a, "mine.txt", "mine"u8.ToArray());
        string offerId = await SendAsync(a, [source], b.Id);
        await WaitForOfferAsync(b, offerId);

        Assert.Equal(1, await a.Offers.RemoveAsync([offerId]));

        Assert.Empty(a.Offers.GetOffers());
        Assert.True(File.Exists(source));
        await WaitUntil(() => b.Inbox.GetOffers().Single().State == InboxState.Withdrawn);
    }

    [Fact]
    public async Task Both_sides_count_what_went_through()
    {
        byte[] content = RandomNumberGenerator.GetBytes(3 * 1024 * 1024 + 11);
        await DownloadAsync(b, await WaitForOfferAsync(b, await SendAsync(a, [WriteFile(a, "counted.bin", content)], b.Id)));

        // The sender counts once the last bytes were read, a moment before the recipient finishes checking them.
        await WaitUntil(() => a.Get<UsageStatsService>().Summary().Total.SentFiles == 1);
        UsageSummary sent = a.Get<UsageStatsService>().Summary();
        UsageSummary received = b.Get<UsageStatsService>().Summary();
        Assert.Equal((1L, (long)content.Length), (sent.Today.SentFiles, sent.Today.SentBytes));
        Assert.Equal((1L, (long)content.Length), (received.Week.ReceivedFiles, received.Week.ReceivedBytes));
        Assert.Equal(b.Id, Assert.Single(sent.Peers).PeerId);
        Assert.Equal(content.Length, Assert.Single(received.Peers).ReceivedBytes);
    }

    [Fact]
    public async Task Pictures_from_a_contact_download_by_themselves_to_show_in_the_conversation()
    {
        string offerId = await SendAsync(a, [WriteFile(a, "photo.jpg", RandomNumberGenerator.GetBytes(40_000)), WriteFile(a, "shot.png", [1, 2, 3])], b.Id);

        ReceivedOffer offer = await WaitForOfferAsync(b, offerId);
        await WaitUntil(() => b.Inbox.Get(new OfferKey(offer.SenderId, offer.OfferId)) is { State: InboxState.Completed });
    }

    [Fact]
    public async Task Recalled_pictures_leave_both_conversations_and_the_recipients_folder()
    {
        string offerId = await SendAsync(a, [WriteFile(a, "photo.jpg", [1, 2, 3]), WriteFile(a, "shot.png", [4, 5, 6])], b.Id);
        var key = new OfferKey(a.Id, offerId);
        await WaitUntil(() => b.Inbox.Get(key) is { State: InboxState.Completed });
        string[] downloaded = [.. b.Inbox.Get(key)!.Files.Select(f => f.FinalPath!)];

        Assert.True(await a.Chat.RecallOfferAsync(b.Id, offerId, Ct));

        Assert.True(a.Offers.GetOffers().Single().Recalled);
        await WaitUntil(() => b.Inbox.Get(key) is { Recalled: true });
        // Marked recalled before its files go (so no small copy comes back in between): they leave a moment later.
        await WaitUntil(() => downloaded.All(path => !File.Exists(path)));
    }

    [Fact]
    public async Task Recalled_files_the_recipient_downloaded_stay_with_it()
    {
        string offerId = await SendAsync(a, [WriteFile(a, "report.pdf", [1, 2, 3])], b.Id);
        ReceivedOffer done = await DownloadAsync(b, await WaitForOfferAsync(b, offerId));

        Assert.True(await a.Chat.RecallOfferAsync(b.Id, offerId, Ct));

        await WaitUntil(() => b.Inbox.Get(new OfferKey(a.Id, offerId)) is { Recalled: true, State: InboxState.Completed });
        Assert.True(File.Exists(done.Files.Single().FinalPath));
    }

    [Fact]
    public async Task Files_can_be_taken_back_only_within_five_minutes_of_sending()
    {
        var time = new OffsetTime();
        await using TestNode sender = await TestNode.StartAsync("Sender", services: s => s.AddSingleton<TimeProvider>(time));
        await sender.ConnectAsync(b);
        string offerId = await SendAsync(sender, [WriteFile(sender, "report.pdf", [1, 2, 3])], b.Id);
        await WaitForOfferAsync(b, offerId);
        // B can have the offer before the sender hears back; while it is still pending it can be taken back at any time.
        await WaitUntil(() => sender.Offers.GetOffers().Single().Recipients.Single().State != RecipientState.Pending);

        time.Offset = ChatService.RecallWindow + TimeSpan.FromSeconds(1);

        Assert.False(await sender.Chat.RecallOfferAsync(b.Id, offerId, Ct));
        Assert.False(sender.Offers.GetOffers().Single().Recalled);
    }

    [Fact]
    public async Task Pictures_not_downloaded_show_small_copies_until_the_offer_goes()
    {
        await using TestNode sender = await TestNode.StartAsync("Sender", services: s => s.AddSingleton<IThumbnailMaker>(new SmallCopies()));
        await using TestNode c = await TestNode.StartAsync("C", "\"chatAutoDownloadPictures\": false");
        await sender.ConnectAsync(c);

        string offerId = await SendAsync(sender, [WriteFile(sender, "photo.jpg", [1, 2, 3]), WriteFile(sender, "shot.png", [4, 5, 6])], c.Id);
        var key = new OfferKey(sender.Id, offerId);

        await WaitUntil(() => c.Inbox.Get(key) is { } offer && offer.Files.All(f => f.PreviewPath is not null));
        ReceivedOffer shown = c.Inbox.Get(key)!;
        string photo = shown.Files.Single(f => f.RelativePath == "photo.jpg").PreviewPath!;
        Assert.Equal(SmallCopies.Of([1, 2, 3]), await File.ReadAllBytesAsync(photo, Ct));
        Assert.Equal("photo.jpg", Path.GetFileName(photo));
        Assert.All(shown.Files, f => Assert.True(c.Inbox.IsPreview(f.PreviewPath!)));
        // Seeing them is not downloading them.
        Assert.Equal(InboxState.New, shown.State);
        Assert.False(Directory.Exists(c.DownloadDirectory) && Directory.EnumerateFiles(c.DownloadDirectory, "*", SearchOption.AllDirectories).Any());
        await WaitUntil(() => sender.Offers.GetOffers().Single().Recipients.Single().State != RecipientState.Pending);
        Assert.Equal(RecipientState.Delivered, sender.Offers.GetOffers().Single().Recipients.Single().State);

        await c.Inbox.RemoveAsync([key], deleteFiles: false);

        Assert.All(shown.Files, f => Assert.False(File.Exists(f.PreviewPath)));
        // Nothing of them is left, not even a folder for the sender.
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(photo))))!));
    }

    [Fact]
    public async Task Small_copies_go_when_the_pictures_are_taken_back_and_only_recipients_get_them()
    {
        await using TestNode sender = await TestNode.StartAsync("Sender", services: s => s.AddSingleton<IThumbnailMaker>(new SmallCopies()));
        await using TestNode c = await TestNode.StartAsync("C", "\"chatAutoDownloadPictures\": false");
        await sender.ConnectAsync(c);
        await sender.ConnectAsync(b);
        string offerId = await SendAsync(sender, [WriteFile(sender, "photo.jpg", [1, 2, 3])], c.Id);
        var key = new OfferKey(sender.Id, offerId);
        await WaitUntil(() => c.Inbox.Get(key) is { Files: [{ PreviewPath: not null }] });
        InboxFile file = c.Inbox.Get(key)!.Files.Single();

        // A contact of the sender's the offer was not sent to.
        using (HttpResponseMessage response = await b.Client.SendAsync(
            sender.Id, u => new HttpRequestMessage(HttpMethod.Get, new Uri(u, $"offers/{offerId}/files/{file.FileId}/thumbnail")), TimeSpan.FromSeconds(10), Ct))
        {
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        }

        Assert.True(await sender.Chat.RecallOfferAsync(c.Id, offerId, Ct));

        await WaitUntil(() => c.Inbox.Get(key) is { Recalled: true });
        Assert.Null(c.Inbox.Get(key)!.Files.Single().PreviewPath);
        // The small copy goes a moment after the offer is marked recalled.
        await WaitUntil(() => !File.Exists(file.PreviewPath));
    }

    [Fact]
    public async Task Other_files_and_senders_that_cannot_make_small_copies_show_none()
    {
        await using TestNode c = await TestNode.StartAsync("C", "\"chatAutoDownloadPictures\": false");
        await a.ConnectAsync(c);

        // A has no IThumbnailMaker (like an older version); "report.pdf" is no picture.
        string pictures = await SendAsync(a, [WriteFile(a, "photo.jpg", [1, 2, 3])], c.Id);
        string other = await SendAsync(a, [WriteFile(a, "photo2.jpg", [1]), WriteFile(a, "report.pdf", [1])], c.Id);

        await WaitForOfferAsync(c, pictures);
        await WaitForOfferAsync(c, other);
        await Task.Delay(500, Ct);
        Assert.All(c.Inbox.GetOffers().SelectMany(o => o.Files), f => Assert.Null(f.PreviewPath));
    }

    [Theory]
    [InlineData("report.pdf", 1000, true)]
    [InlineData("big.jpg", InboxService.ChatPictureMaxBytes + 1, true)]
    [InlineData("photo.jpg", 1000, false)]
    public async Task Other_offers_wait_for_the_recipient(string name, long size, bool settingOn)
    {
        await using TestNode c = await TestNode.StartAsync("C", settingOn ? null : "\"chatAutoDownloadPictures\": false");
        await a.ConnectAsync(c);

        string offerId = await SendAsync(a, [WriteFile(a, name, new byte[size])], c.Id);

        await WaitForOfferAsync(c, offerId);
        await Task.Delay(500, Ct);
        Assert.Equal(InboxState.New, c.Inbox.GetOffers().Single(o => o.OfferId == offerId).State);
    }

    [Theory]
    [InlineData(@"\..\..\x1")]
    [InlineData("../../x1")]
    [InlineData("short")]
    public async Task An_offer_id_that_could_name_a_file_elsewhere_is_refused(string offerId)
    {
        var manifest = new OfferManifest(
            offerId, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddHours(1), null, 3, [new OfferFileEntry("f1", "a.txt", 3, null)]);

        using HttpResponseMessage response = await a.Client.SendAsync(
            b.Id, u => new HttpRequestMessage(HttpMethod.Post, new Uri(u, "inbox/offers")) { Content = JsonContent.Create(manifest) },
            TimeSpan.FromSeconds(10), Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(b.Inbox.GetOffers());
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task ExecuteAsync(TestNode node, string sql)
    {
        await using SqliteConnection connection = await node.Get<SqliteDatabase>().OpenAsync(Ct);
        await connection.ExecuteAsync(sql);
    }

    private static async Task<int> CountAsync(TestNode node, string sql)
    {
        await using SqliteConnection connection = await node.Get<SqliteDatabase>().OpenAsync(Ct);
        return await connection.ExecuteScalarAsync<int>(sql);
    }

    private static string WriteFile(TestNode node, string name, byte[] content)
    {
        string path = Path.Combine(node.WorkDirectory, name);
        File.WriteAllBytes(path, content);
        return path;
    }

    private static Task<string> SendAsync(TestNode sender, string[] paths, DeviceId recipient, string? note = null) =>
        sender.Offers.CreateAsync(OfferService.Prepare(paths), [recipient], note, snapshotLocked: false, groupId: null, Ct);

    private static async Task<ReceivedOffer> WaitForOfferAsync(TestNode recipient, string offerId)
    {
        ReceivedOffer? offer = null;
        await WaitUntil(() => (offer = recipient.Inbox.GetOffers().FirstOrDefault(o => o.OfferId == offerId)) is not null);
        return offer!;
    }

    private static async Task<ReceivedOffer> DownloadAsync(TestNode recipient, ReceivedOffer offer)
    {
        var key = new OfferKey(offer.SenderId, offer.OfferId);
        recipient.Inbox.Download(key);
        ReceivedOffer? done = null;
        await WaitUntil(() => (done = recipient.Inbox.Get(key)) is { State: not (InboxState.New or InboxState.Downloading) }, TimeSpan.FromSeconds(30));
        return done!;
    }

    private static async Task WaitUntil(Func<bool> condition, TimeSpan? timeout = null)
    {
        DateTime deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(10));
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Condition not met in time.");
            await Task.Delay(50, Ct);
        }
    }
}
