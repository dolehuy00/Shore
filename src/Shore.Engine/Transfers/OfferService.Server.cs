using System.Buffers;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Dapper;
using Microsoft.Extensions.Logging;
using Shore.Core.Identity;
using Shore.Engine.Api;
using Shore.Engine.Chat;
using Shore.Engine.Groups;
using Shore.Engine.Monitoring;

namespace Shore.Engine.Transfers;

/// <summary>
/// An offer to everyone in a group on a group server goes to the server once, and members download it from there
/// (docs/23-group-server.md §5.4), so this device may go once it is up. The server is then the offer's recipient;
/// members join it in <see cref="Offer.Recipients"/> as the server tells that they have the files.
/// </summary>
public sealed partial class OfferService
{
    private static readonly TimeSpan UploadTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan WithdrawTimeout = TimeSpan.FromSeconds(5);

    /// <summary>A hash that takes longer after the file went up is asked for again with the next try.</summary>
    private static readonly TimeSpan SignWait = TimeSpan.FromMinutes(2);

    /// <summary>
    /// The group server the offer goes to: when it is for everyone in a group on one. To some of them, it goes straight to
    /// each; so does any in an encrypted group until files are encrypted (docs/24-group-e2e.md §11, G7c).
    /// </summary>
    private DeviceId? ServerFor(string? groupId, IReadOnlyList<DeviceId> recipients) =>
        groupId is not null && groups.Get(groupId) is { IsOnServer: true, Encrypted: false, Role: not GroupRole.Host } group
        && group.People.Where(p => p.DeviceId != engine.Identity.DeviceId).All(p => recipients.Contains(p.DeviceId))
            ? group.HostId
            : null;

    /// <summary>
    /// Sends up what the server does not have yet, then the signed list. Cut off anywhere, it goes on from there the next
    /// time; it is over once the server says members can have it, or refuses it for good.
    /// </summary>
    private async Task UploadAsync(Offer offer, DeviceId server, CancellationToken cancellationToken)
    {
        try
        {
            GroupUploadState state = await PostAsync<GroupUploadState>(server, "inbox/offers", () => JsonContent.Create(ManifestOf(offer)), cancellationToken);
            if (!state.Done)
            {
                await SetRecipientStateAsync(offer.Id, server, RecipientState.Downloading);
                Recipient recipient = offer.Recipients[server];
                Interlocked.Exchange(ref recipient.BytesServed, state.Received?.Values.Sum() ?? 0);
                List<OfferFile> files = [.. offer.Files.Where(f => !f.IsDirectory)];
                await Parallel.ForEachAsync(
                    files,
                    new ParallelOptions { MaxDegreeOfParallelism = InboxService.ParallelFiles, CancellationToken = cancellationToken },
                    async (file, ct) => await UploadFileAsync(offer, file, server, recipient, state.Received?.GetValueOrDefault(file.FileId, -1) ?? -1, ct));
                GroupOfferBody list = await SignAsync(offer, cancellationToken);
                state = await PostAsync<GroupUploadState>(server, $"offers/{offer.Id}/signed", () => JsonContent.Create(list), cancellationToken);
            }

            if (state.ExpiresAt is { } expires)
            {
                lock (gate)
                {
                    offer.ExpiresAt = expires;
                }

                await ExecuteAsync("UPDATE Offers SET ExpiresAt = @at WHERE OfferId = @Id;", new { offer.Id, at = expires.ToUnixTimeMilliseconds() });
            }

            await SetRecipientStateAsync(offer.Id, server, RecipientState.Completed);
            logger.LogInformation("Offer {Offer} is on group server {Server}", offer.Id, server);
        }
        catch (UploadStoppedException)
        {
            // It was told, but maybe before it had heard of the offer at all.
            await TellWithdrawnAsync(offer, server, CancellationToken.None);
        }
        catch (Exception ex) when (ex is PeerUnreachableException or HttpRequestException or OperationCanceledException or TimeoutException
            || ex is PeerApiException { Code: ApiErrorCodes.Busy or ApiErrorCodes.Internal or ApiErrorCodes.RateLimited })
        {
            logger.LogDebug(ex, "Offer {Offer} waits for group server {Server}", offer.Id, server);
            await SetRecipientStateAsync(offer.Id, server, RecipientState.Pending);
        }
        catch (Exception ex) when (ex is PeerApiException or IOException or UnauthorizedAccessException)
        {
            string code = (ex as PeerApiException)?.Code ?? ApiErrorCodes.SourceChanged;
            logger.LogWarning(ex, "Offer {Offer} did not get to group server {Server}: {Code}", offer.Id, server, code);
            lock (gate)
            {
                offer.Error = code;
            }

            await ExecuteAsync("UPDATE Offers SET Error = @code WHERE OfferId = @Id;", new { offer.Id, code });
            await SetRecipientStateAsync(offer.Id, server, RecipientState.Failed);
        }
    }

    /// <param name="received">How much of it the server has; -1 when it has not begun, so an empty file goes too.</param>
    private async Task UploadFileAsync(Offer offer, OfferFile file, DeviceId server, Recipient recipient, long received, CancellationToken cancellationToken)
    {
        if (received >= file.Size)
        {
            return;
        }

        if (!IsUnchanged(file))
        {
            MarkChanged(offer, file);
            throw new IOException($"{file.SourcePath} changed.");
        }

        hasher.Start(file.ServePath, file.Size, file.ModifiedAt);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(GroupServerFiles.PartBytes);
        try
        {
            await using Stream source = Open(file);
            long at = Math.Max(received, 0);
            long position = 0;
            do
            {
                lock (gate)
                {
                    if (offer.State != OfferState.Open)
                    {
                        throw new UploadStoppedException();
                    }
                }

                if (position != at)
                {
                    source.Position = at;
                }

                int count = (int)Math.Min(GroupServerFiles.PartBytes, file.Size - at);
                await source.ReadExactlyAsync(buffer.AsMemory(0, count), cancellationToken);
                position = at + count;

                long from = at;
                GroupUploadPart part = await PostAsync<GroupUploadPart>(
                    server, $"offers/{offer.Id}/files/{file.FileId}/parts?at={from}", () => Bytes(buffer, count), cancellationToken);
                // Where the server says, also when that is not where we thought: it may have started over.
                at = part.Received;
                Interlocked.Add(ref recipient.BytesServed, at - from);
                usage.AddSent(server, count, 0);
                ReportProgress(offer.Id);
            }
            while (at < file.Size);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        usage.AddSent(server, 0, 1);
        await UploadThumbnailAsync(offer, file, server, cancellationToken);
        _ = AuditFileSentAsync(offer, file, server);
    }

    /// <summary>Members see a picture before downloading it: made here, as the server decodes nothing. Not worth failing for.</summary>
    private async Task UploadThumbnailAsync(Offer offer, OfferFile file, DeviceId server, CancellationToken cancellationToken)
    {
        if (!StorageReport.IsPicture(file.RelativePath) || file.Size > ThumbnailSourceMaxBytes || await MakeThumbnailAsync(file) is not { } jpeg)
        {
            return;
        }

        try
        {
            using HttpResponseMessage response = await client.SendAsync(
                server,
                b => new HttpRequestMessage(HttpMethod.Post, new Uri(b, $"offers/{offer.Id}/files/{file.FileId}/thumbnail")) { Content = Bytes(jpeg, jpeg.Length) },
                UploadTimeout, cancellationToken);
        }
        catch (PeerUnreachableException ex)
        {
            logger.LogDebug(ex, "No small copy of {Path} on the group server", file.RelativePath);
        }
    }

    /// <summary>What we sent, each file with its hash, signed: members trust this and not the server.</summary>
    private async Task<GroupOfferBody> SignAsync(Offer offer, CancellationToken cancellationToken)
    {
        List<GroupOfferFile> files = [];
        DateTimeOffset giveUpAt = timeProvider.GetUtcNow() + SignWait;
        foreach (OfferFile file in offer.Files)
        {
            string? sha256 = null;
            while (!file.IsDirectory && sha256 is null)
            {
                if (!IsUnchanged(file))
                {
                    MarkChanged(offer, file);
                    throw new IOException($"{file.SourcePath} changed.");
                }

                sha256 = await hasher.TryGetAsync(file.ServePath, file.Size, file.ModifiedAt, HashWait, cancellationToken);
                if (sha256 is null && timeProvider.GetUtcNow() >= giveUpAt)
                {
                    throw new TimeoutException($"{file.SourcePath} is not hashed yet.");
                }
            }

            files.Add(new GroupOfferFile(file.FileId, file.RelativePath, file.Size, file.IsDirectory ? null : file.ModifiedAt, sha256));
        }

        X509Certificate2 certificate = engine.Identity.Certificate;
        var list = new GroupOfferBody(offer.Id, offer.CreatedAt, offer.Note, files, certificate.PublicKey.ExportSubjectPublicKeyInfo(), []);
        using ECDsa key = certificate.GetECDsaPrivateKey()!;
        return list with { Sig = GroupChatSignature.SignOffer(key, offer.GroupId!, engine.Identity.DeviceId, list) };
    }

    /// <summary>"Ngừng chia sẻ": the server deletes the files, now or when we next reach it (until then the server's state is pending).</summary>
    private async Task TellWithdrawnAsync(Offer offer, DeviceId server, CancellationToken cancellationToken)
    {
        try
        {
            using HttpResponseMessage response = await client.SendAsync(
                server, b => new HttpRequestMessage(HttpMethod.Post, new Uri(b, $"inbox/offers/{offer.Id}/withdrawn")), WithdrawTimeout, cancellationToken);
            if (!offer.Recalled)
            {
                await SetRecipientStateAsync(offer.Id, server, RecipientState.Completed);
            }
        }
        catch (PeerUnreachableException)
        {
            await SetRecipientStateAsync(offer.Id, server, RecipientState.Pending);
        }
    }

    /// <summary>The server tells that <paramref name="member"/> has all of the files.</summary>
    internal async Task TakenAsync(string offerId, DeviceId member)
    {
        lock (gate)
        {
            if (!offers.TryGetValue(offerId, out Offer? offer) || offer.Server is null || offer.Server == member)
            {
                return;
            }

            offer.Recipients[member] = new Recipient { State = RecipientState.Completed };
        }

        await ExecuteAsync(
            """
            INSERT INTO OfferRecipients (OfferId, DeviceId, State, DeliveredAt, UpdatedAt) VALUES (@offerId, @member, 'completed', @now, @now)
            ON CONFLICT (OfferId, DeviceId) DO NOTHING;
            """,
            new { offerId, member = member.Value, now = NowMs() });
        Changed?.Invoke(this, offerId);
    }

    private async Task<T> PostAsync<T>(DeviceId server, string path, Func<HttpContent> content, CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await client.SendAsync(
            server, b => new HttpRequestMessage(HttpMethod.Post, new Uri(b, path)) { Content = content() }, UploadTimeout, cancellationToken);
        return await PeerClient.ReadAsync<T>(response, cancellationToken);
    }

    private static ByteArrayContent Bytes(byte[] buffer, int count) =>
        new(buffer, 0, count) { Headers = { ContentType = new MediaTypeHeaderValue("application/octet-stream") } };

    /// <summary>The offer is no longer open: withdrawn, taken back or removed while it went up.</summary>
    private sealed class UploadStoppedException : Exception;
}
