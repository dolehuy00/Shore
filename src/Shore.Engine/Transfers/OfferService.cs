using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Dapper;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Shore.Core.Identity;
using Shore.Core.Localization;
using Shore.Core.Platform;
using Shore.Engine.Api;
using Shore.Engine.Discovery;
using Shore.Engine.Groups;
using Shore.Engine.Monitoring;
using Shore.Engine.Settings;
using Shore.Engine.Storage;

namespace Shore.Engine.Transfers;

/// <summary>
/// Sending side (docs/06-file-transfer.md): the sender owns the offer and picks the recipients;
/// recipients pull the files over HTTPS with Range requests. Offers stay open until withdrawn,
/// expired or finished by everyone, and survive app restarts.
/// </summary>
public sealed partial class OfferService(
    SqliteDatabase database,
    ShoreEngine engine,
    PeerClient client,
    PeerDirectory directory,
    GroupStore groups,
    FileHasher hasher,
    SettingsService settings,
    AppPaths paths,
    IExternalFileSource external,
    IThumbnailMaker thumbnailMaker,
    UsageStatsService usage,
    AuditLog audit,
    TimeProvider timeProvider,
    ILogger<OfferService> logger)
{
    /// <summary>Files per offer (docs/05-protocol.md §5).</summary>
    public const int MaxFiles = 10_000;

    /// <summary>Files plus folders, which bounds the manifest size.</summary>
    public const int MaxEntries = 20_000;

    /// <summary>
    /// The note, which is also how text is sent ("Gửi văn bản": an offer with a note and no files), e.g. a link or a
    /// pasted paragraph.
    /// </summary>
    public const int MaxNoteLength = 20_000;
    public const int MaxConcurrentStreams = 16;

    /// <summary>The longer side of the small copy of a picture a recipient sees before downloading (docs/19-transfers-preview.md §7).</summary>
    public const int ThumbnailSize = 640;

    /// <summary>A bigger picture gets no small copy: decoding it would take too long and too much memory.</summary>
    private const long ThumbnailSourceMaxBytes = 100L << 20;

    /// <summary>Small copies kept for the next recipient; all of them go when there are more.</summary>
    private const int ThumbnailsKept = 256;

    /// <summary>How long a hash request waits for the background hash before answering 202 (must stay below the client timeout).</summary>
    private static readonly TimeSpan HashWait = TimeSpan.FromSeconds(10);

    /// <summary>How long the audit log waits for the hash of a file read to its end (a very large file).</summary>
    private static readonly TimeSpan AuditHashWait = TimeSpan.FromMinutes(30);

    /// <summary>Files named in the audit log's "offer sent"; each one sent is logged on its own anyway.</summary>
    private const int AuditListed = 100;

    private static readonly TimeSpan HistoryRetention = TimeSpan.FromDays(90);
    private static readonly TimeSpan ProgressEvery = TimeSpan.FromMilliseconds(250);
    private static readonly HashSet<string> SkippedNames = new(StringComparer.OrdinalIgnoreCase) { "desktop.ini", "Thumbs.db" };

    private readonly Lock gate = new();
    private readonly Dictionary<string, Offer> offers = [];
    private readonly HashSet<(string, DeviceId)> delivering = [];
    private readonly Dictionary<string, DateTimeOffset> lastProgress = [];
    private readonly ConcurrentDictionary<(string OfferId, string FileId), Task<byte[]?>> thumbnails = new();

    /// <summary>Decoding a photo takes a lot of memory: two at a time.</summary>
    private static readonly SemaphoreSlim ThumbnailSlots = new(2);
    private int activeStreams;

    /// <summary>Raised with the offer id whenever it changes (state, recipients, progress).</summary>
    public event EventHandler<string>? Changed;

    public async Task LoadAsync(CancellationToken cancellationToken)
    {
        long since = (timeProvider.GetUtcNow() - HistoryRetention).ToUnixTimeMilliseconds();
        await using SqliteConnection connection = await database.OpenAsync(cancellationToken);
        var offerRows = await connection.QueryAsync<OfferRow>(
            "SELECT OfferId, GroupId, Note, TotalBytes, State, CreatedAt, ExpiresAt, Recalled, ServerId, Error FROM Offers WHERE CreatedAt >= @since;", new { since });
        var fileRows = (await connection.QueryAsync<OfferFileRow>(
            "SELECT OfferId, FileId, RelativePath, Size, ModifiedAt, SourcePath, SnapshotPath, Changed FROM OfferFiles;")).ToLookup(f => f.OfferId);
        var recipientRows = (await connection.QueryAsync<RecipientRow>(
            "SELECT OfferId, DeviceId, State FROM OfferRecipients;")).ToLookup(r => r.OfferId);

        lock (gate)
        {
            foreach (OfferRow row in offerRows)
            {
                var offer = new Offer(row.OfferId, FromMs(row.CreatedAt), FromMs(row.ExpiresAt), row.Note, Enum.Parse<OfferState>(row.State, true))
                {
                    GroupId = row.GroupId,
                    Files = [.. fileRows[row.OfferId].Select(f => f.ToFile())],
                    Recalled = row.Recalled != 0,
                    Server = row.ServerId is null ? null : DeviceId.Parse(row.ServerId),
                    Error = row.Error,
                };
                foreach (RecipientRow r in recipientRows[row.OfferId])
                {
                    offer.Recipients[DeviceId.Parse(r.DeviceId)] = new Recipient { State = Enum.Parse<RecipientState>(r.State, true) };
                }

                offers[offer.Id] = offer;
            }
        }

        // Snapshots of offers that are no longer open are just leftovers.
        foreach (string dir in Directory.Exists(paths.SnapshotsDirectory) ? Directory.GetDirectories(paths.SnapshotsDirectory) : [])
        {
            bool open;
            lock (gate)
            {
                open = offers.TryGetValue(Path.GetFileName(dir), out Offer? o) && o.State == OfferState.Open;
            }

            if (!open)
            {
                TryDeleteDirectory(dir);
            }
        }

        directory.Changed += (_, change) =>
        {
            if (change.Kind != PeerChangeKind.Removed && change.Peer.State == PeerState.Online)
            {
                _ = DeliverPendingAsync(change.Peer.DeviceId, CancellationToken.None);
            }
        };
    }

    public IReadOnlyList<SentOffer> GetOffers()
    {
        lock (gate)
        {
            return [.. offers.Values.OrderByDescending(o => o.CreatedAt).Select(o => o.ToSnapshot())];
        }
    }

    // ───────────── Creating ─────────────

    /// <summary>Lists what would be sent: folders are expanded, links and system clutter skipped, locked files flagged.</summary>
    /// <param name="external">Reads locations that are not paths, such as Android <c>content://</c> URIs.</param>
    /// <exception cref="InvalidOperationException">More than <see cref="MaxFiles"/> files or <see cref="MaxEntries"/> entries.</exception>
    public static PreparedOffer Prepare(IEnumerable<string> selectedPaths, IExternalFileSource? external = null)
    {
        var files = new List<PreparedFile>();
        var unreadable = new List<string>();
        int fileCount = 0;
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string selected in selectedPaths)
        {
            if (external?.Owns(selected) == true)
            {
                if (external.Describe(selected) is { } info)
                {
                    files.Add(new PreparedFile(Unique(info.Name), selected, info.Size, ToMsPrecision(info.ModifiedAt.UtcDateTime), IsDirectory: false, IsLocked: false));
                    fileCount++;
                }
                else
                {
                    unreadable.Add(selected);
                }

                CheckLimits();
                continue;
            }

            string full = Path.GetFullPath(selected);
            if (Directory.Exists(full))
            {
                var root = new DirectoryInfo(full);
                AddDirectory(root, Unique(root.Name + "/"));
            }
            else if (File.Exists(full))
            {
                var file = new FileInfo(full);
                AddFile(file, Unique(file.Name));
            }
            else
            {
                unreadable.Add(selected);
            }

            CheckLimits();
        }

        return new PreparedOffer(files, unreadable);

        void CheckLimits()
        {
            if (files.Count > MaxEntries || fileCount > MaxFiles)
            {
                throw new InvalidOperationException(L.F("Quá nhiều file: tối đa {0:N0} file mỗi lần gửi.", MaxFiles));
            }
        }

        void AddDirectory(DirectoryInfo dir, string relative)
        {
            files.Add(new PreparedFile(relative, dir.FullName, 0, ToMsPrecision(dir.LastWriteTimeUtc), IsDirectory: true, IsLocked: false));
            IEnumerable<FileSystemInfo> entries;
            try
            {
                entries = [.. dir.EnumerateFileSystemInfos()];
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                unreadable.Add(dir.FullName);
                return;
            }

            foreach (FileSystemInfo entry in entries)
            {
                // Junctions and symlinks could loop or point outside what the user chose.
                if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint) || SkippedNames.Contains(entry.Name))
                {
                    continue;
                }

                if (entry is DirectoryInfo sub)
                {
                    AddDirectory(sub, relative + sub.Name + "/");
                }
                else if (entry is FileInfo file)
                {
                    AddFile(file, relative + file.Name);
                }

                CheckLimits();
            }
        }

        void AddFile(FileInfo file, string relative)
        {
            try
            {
                files.Add(new PreparedFile(relative, file.FullName, file.Length, ToMsPrecision(file.LastWriteTimeUtc), IsDirectory: false, IsLocked(file.FullName)));
                fileCount++;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                unreadable.Add(file.FullName);
            }
        }

        // Two selected items with the same name ("a.txt" from two folders) must not collide at the recipient.
        string Unique(string name)
        {
            bool directory = name.EndsWith('/');
            string bare = directory ? name[..^1] : name;
            string candidate = bare;
            for (int i = 1; !usedNames.Add(candidate); i++)
            {
                candidate = directory ? $"{bare} ({i})" : $"{Path.GetFileNameWithoutExtension(bare)} ({i}){Path.GetExtension(bare)}";
            }

            return directory ? candidate + "/" : candidate;
        }
    }

    /// <summary>Creates the offer and starts delivering it.</summary>
    /// <param name="snapshotLocked">Send locked files as a temporary copy; otherwise they are left out.</param>
    /// <param name="groupId">Sent to members of this group, who need not be contacts (docs/07-groups.md §1).</param>
    public async Task<string> CreateAsync(
        PreparedOffer prepared, IReadOnlyList<DeviceId> recipients, string? note, bool snapshotLocked, string? groupId, CancellationToken cancellationToken)
    {
        if (recipients.Count == 0)
        {
            throw new ArgumentException("At least one recipient is required.", nameof(recipients));
        }

        if (note?.Trim().Length > MaxNoteLength)
        {
            throw new ArgumentException($"The note is longer than {MaxNoteLength} characters.", nameof(note));
        }

        DateTimeOffset now = timeProvider.GetUtcNow();
        var offer = new Offer(Guid.NewGuid().ToString("N"), now, now + settings.Current.OfferLifetime, string.IsNullOrWhiteSpace(note) ? null : note.Trim(), OfferState.Open)
        {
            GroupId = groupId,
            Server = ServerFor(groupId, recipients),
        };
        bool snapshotAll = settings.Current.AlwaysSnapshotBeforeSend;

        foreach (PreparedFile file in prepared.Files)
        {
            if (file.IsLocked && !snapshotLocked)
            {
                continue;
            }

            var entry = new OfferFile($"f{offer.Files.Count}", file.RelativePath, file.Size, file.ModifiedAt, file.SourcePath, null, file.IsDirectory, false);
            if (!file.IsDirectory && (snapshotAll || file.IsLocked) && !external.Owns(file.SourcePath))
            {
                entry = await SnapshotAsync(offer.Id, entry, cancellationToken);
            }

            offer.Files.Add(entry);
        }

        if (offer.Files.Count == 0 && offer.Note is null)
        {
            throw new ArgumentException("Nothing to send: no files and no text.", nameof(prepared));
        }

        foreach (DeviceId recipient in offer.Server is { } server ? [server] : recipients.Distinct())
        {
            offer.Recipients[recipient] = new Recipient { State = RecipientState.Pending };
        }

        await InsertAsync(offer, cancellationToken);
        lock (gate)
        {
            offers[offer.Id] = offer;
        }

        logger.LogInformation("Offer {Offer} created: {Files} entries, {Bytes} bytes, {Recipients} recipients",
            offer.Id, offer.Files.Count, offer.TotalBytes, offer.Recipients.Count);
        audit.Write(AuditEvent.OfferSent, () =>
        {
            OfferFile[] files = [.. offer.Files.Where(f => !f.IsDirectory)];
            return new JsonObject
            {
                ["offer"] = offer.Id,
                ["group"] = audit.GroupInfo(offer.GroupId),
                ["to"] = new JsonArray([.. offer.Recipients.Keys.Select(r => audit.Peer(r))]),
                ["files"] = files.Length,
                ["bytes"] = offer.TotalBytes,
                ["text"] = offer.Note is not null,
                ["list"] = new JsonArray([.. files.Take(AuditListed).Select(f => new JsonObject { ["path"] = f.RelativePath, ["size"] = f.Size })]),
            };
        });
        Changed?.Invoke(this, offer.Id);
        foreach (DeviceId recipient in offer.Recipients.Keys)
        {
            _ = DeliverAsync(offer, recipient, CancellationToken.None);
        }

        return offer.Id;
    }

    public async Task WithdrawAsync(string offerId)
    {
        DeviceId[] notify;
        Offer? offer;
        lock (gate)
        {
            if (!offers.TryGetValue(offerId, out offer) || !(offer.State == OfferState.Open || offer.IsKeptByServer))
            {
                return;
            }

            offer.State = OfferState.Withdrawn;
            // Pending included: the offer may have just arrived while its delivery response is still on the way.
            notify = [.. offer.Recipients.Where(r => r.Value.State != RecipientState.Declined).Select(r => r.Key)];
        }

        await SetOfferStateAsync(offerId, OfferState.Withdrawn);
        if (offer.Server is { } server)
        {
            // Taken back from the conversation, the signed recall goes to it instead.
            if (!offer.Recalled)
            {
                await TellWithdrawnAsync(offer, server, CancellationToken.None);
            }

            return;
        }

        foreach (DeviceId recipient in notify)
        {
            try
            {
                using HttpResponseMessage response = await client.SendAsync(
                    recipient, b => new HttpRequestMessage(HttpMethod.Post, new Uri(b, $"inbox/offers/{offerId}/withdrawn")), TimeSpan.FromSeconds(5), CancellationToken.None);
            }
            catch (PeerUnreachableException)
            {
                // It learns when it next tries to download (410).
            }
        }
    }

    /// <summary>
    /// "Thu hồi" from a conversation (docs/15-chat.md §6.3): withdrawn like "Ngừng chia sẻ", and its card becomes a note.
    /// The recipients are told by <see cref="Chat.ChatService.RecallOfferAsync"/>, which also checks the time allowed.
    /// </summary>
    internal async Task RecallAsync(string offerId)
    {
        lock (gate)
        {
            if (!offers.TryGetValue(offerId, out Offer? offer) || offer.Recalled)
            {
                return;
            }

            offer.Recalled = true;
        }

        await ExecuteAsync("UPDATE Offers SET Recalled = 1 WHERE OfferId = @offerId;", new { offerId });
        await WithdrawAsync(offerId);
        Changed?.Invoke(this, offerId);
    }

    /// <summary>
    /// "Xóa khỏi lịch sử" (docs/06-file-transfer.md §12): takes offers out of "Đã gửi". The files sent are the user's
    /// own and are never touched; an offer still open is withdrawn first, so recipients stop downloading it. One that is on
    /// a group server stays there for the group, until its time is over.
    /// </summary>
    /// <returns>How many offers were removed.</returns>
    public async Task<int> RemoveAsync(IReadOnlyCollection<string> offerIds)
    {
        foreach (string offerId in offerIds)
        {
            bool open;
            lock (gate)
            {
                open = offers.TryGetValue(offerId, out Offer? offer) && offer.State == OfferState.Open;
            }

            if (open)
            {
                await WithdrawAsync(offerId);
            }
        }

        List<string> removed = [];
        lock (gate)
        {
            foreach (string offerId in offerIds)
            {
                if (offers.Remove(offerId))
                {
                    removed.Add(offerId);
                }
            }
        }

        foreach (string offerId in removed)
        {
            await ExecuteAsync("DELETE FROM Offers WHERE OfferId = @offerId;", new { offerId });
            TryDeleteDirectory(Path.Combine(paths.SnapshotsDirectory, offerId));
            logger.LogInformation("Offer {Offer} removed from history", offerId);
            Changed?.Invoke(this, offerId);
        }

        return removed.Count;
    }

    // ───────────── Background work ─────────────

    /// <summary>Delivers offers to recipients that were offline. <paramref name="onlyTo"/> limits it to one peer.</summary>
    public async Task DeliverPendingAsync(DeviceId? onlyTo, CancellationToken cancellationToken)
    {
        List<(Offer Offer, DeviceId Recipient)> pending;
        List<Offer> toServer;
        lock (gate)
        {
            pending = [.. offers.Values
                .Where(o => o.State == OfferState.Open && o.Server is null)
                .SelectMany(o => o.Recipients.Where(r => r.Value.State == RecipientState.Pending && (onlyTo is null || r.Key == onlyTo)).Select(r => (o, r.Key)))];
            toServer = [.. offers.Values.Where(o => o.Server is { } server && (onlyTo is null || server == onlyTo) && o.WaitsForServer)];
        }

        // Going up takes as long as the files are big: the others do not wait for it.
        foreach (Offer offer in toServer)
        {
            _ = DeliverAsync(offer, offer.Server!.Value, cancellationToken);
        }

        foreach ((Offer offer, DeviceId recipient) in pending)
        {
            await DeliverAsync(offer, recipient, cancellationToken);
        }
    }

    public async Task ExpireAsync()
    {
        DateTimeOffset now = timeProvider.GetUtcNow();
        string[] expired;
        lock (gate)
        {
            expired = [.. offers.Values.Where(o => (o.State == OfferState.Open || o.IsKeptByServer) && o.ExpiresAt <= now).Select(o => o.Id)];
            foreach (string id in expired)
            {
                offers[id].State = OfferState.Expired;
            }
        }

        foreach (string id in expired)
        {
            await SetOfferStateAsync(id, OfferState.Expired);
        }
    }

    private async Task DeliverAsync(Offer offer, DeviceId recipient, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (!delivering.Add((offer.Id, recipient)))
            {
                return;
            }
        }

        try
        {
            if (offer.Server == recipient)
            {
                await (offer.State == OfferState.Withdrawn
                    ? TellWithdrawnAsync(offer, recipient, cancellationToken)
                    : UploadAsync(offer, recipient, cancellationToken));
                return;
            }

            OfferManifest manifest = ManifestOf(offer);
            using HttpResponseMessage response = await client.SendAsync(
                recipient,
                b => new HttpRequestMessage(HttpMethod.Post, new Uri(b, "inbox/offers")) { Content = JsonContent.Create(manifest) },
                TimeSpan.FromSeconds(15),
                cancellationToken);
            await PeerClient.EnsureSuccessAsync(response, cancellationToken);
            // Text alone travels in the offer itself: delivered is received.
            await SetRecipientStateAsync(
                offer.Id, recipient, offer.Files.Count == 0 ? RecipientState.Completed : RecipientState.Delivered, onlyIf: RecipientState.Pending);
        }
        catch (PeerUnreachableException)
        {
            logger.LogDebug("Offer {Offer} not delivered yet to {Peer} (offline)", offer.Id, recipient);
        }
        catch (PeerApiException ex)
        {
            logger.LogWarning("Offer {Offer} refused by {Peer}: {Code}", offer.Id, recipient, ex.Code);
            await SetRecipientStateAsync(offer.Id, recipient, RecipientState.Failed);
        }
        finally
        {
            lock (gate)
            {
                delivering.Remove((offer.Id, recipient));
            }
        }
    }

    private static OfferManifest ManifestOf(Offer offer) => new(
        offer.Id, offer.CreatedAt, offer.ExpiresAt, offer.Note, offer.TotalBytes,
        [.. offer.Files.Select(f => new OfferFileEntry(f.FileId, f.RelativePath, f.Size, f.IsDirectory ? null : f.ModifiedAt))],
        offer.GroupId);

    // ───────────── Serving (called by the API) ─────────────

    internal PeerResponse ServeFile(DeviceId caller, string offerId, string fileId)
    {
        (PeerResponse? error, (Offer, OfferFile, Recipient)? found) = Find(caller, offerId, fileId);
        if (error is not null)
        {
            return error;
        }

        (Offer offer, OfferFile file, Recipient recipient) = found!.Value;
        if (!IsUnchanged(file))
        {
            MarkChanged(offer, file);
            return PeerResponse.Problem(HttpStatusCode.PreconditionFailed, ApiErrorCodes.SourceChanged);
        }

        if (Interlocked.Increment(ref activeStreams) > MaxConcurrentStreams)
        {
            Interlocked.Decrement(ref activeStreams);
            return PeerResponse.Problem(HttpStatusCode.ServiceUnavailable, ApiErrorCodes.Busy);
        }

        Stream stream;
        try
        {
            stream = Open(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Interlocked.Decrement(ref activeStreams);
            return PeerResponse.Problem(HttpStatusCode.ServiceUnavailable, ApiErrorCodes.Busy);
        }

        hasher.Start(file.ServePath, file.Size, file.ModifiedAt);
        if (recipient.State is RecipientState.Pending or RecipientState.Delivered)
        {
            _ = SetRecipientStateAsync(offerId, caller, RecipientState.Downloading);
        }

        var counting = new CountingStream(stream, file.Size, read =>
        {
            // Asked again at each read: whoever is removed or disconnected gets nothing more, however large the file.
            if (!groups.CanExchangeFiles(caller, offer.GroupId))
            {
                logger.LogInformation("Stopped sending a file of {Offer}: {Caller} may no longer have it", offerId, caller);
                throw new OperationCanceledException("No longer allowed.");
            }

            Interlocked.Add(ref recipient.BytesServed, read);
            usage.AddSent(caller, read, 0);
            ReportProgress(offerId);
        }, () =>
        {
            usage.AddSent(caller, 0, 1);
            _ = AuditFileSentAsync(offer, file, caller);
        }, () => Interlocked.Decrement(ref activeStreams));
        return PeerResponse.File(counting, "application/octet-stream", file.ModifiedAt, ETagFor(file));
    }

    /// <summary>
    /// The small copy of a picture (docs/19-transfers-preview.md §7), for whoever may download it: made when first asked
    /// and kept for the next recipient. Reading it is not downloading: the recipient's state stays as it was.
    /// </summary>
    internal async Task<PeerResponse> ServeThumbnailAsync(DeviceId caller, string offerId, string fileId)
    {
        (PeerResponse? error, (Offer, OfferFile, Recipient)? found) = Find(caller, offerId, fileId);
        if (error is not null)
        {
            return error;
        }

        (Offer offer, OfferFile file, _) = found!.Value;
        if (!StorageReport.IsPicture(file.RelativePath) || file.Size > ThumbnailSourceMaxBytes)
        {
            return PeerResponse.Problem(HttpStatusCode.NotFound, ApiErrorCodes.NotFound);
        }

        if (!IsUnchanged(file))
        {
            MarkChanged(offer, file);
            return PeerResponse.Problem(HttpStatusCode.PreconditionFailed, ApiErrorCodes.SourceChanged);
        }

        if (thumbnails.Count > ThumbnailsKept)
        {
            thumbnails.Clear();
        }

        Task<byte[]?> making = thumbnails.GetOrAdd((offerId, fileId), _ => MakeThumbnailAsync(file));
        byte[]? jpeg = await making;
        if (jpeg is null)
        {
            // Maybe open elsewhere for a moment: tried again next time.
            thumbnails.TryRemove(new KeyValuePair<(string, string), Task<byte[]?>>((offerId, fileId), making));
            return PeerResponse.Problem(HttpStatusCode.NotFound, ApiErrorCodes.NotFound);
        }

        return PeerResponse.File(new MemoryStream(jpeg, writable: false), "image/jpeg");
    }

    /// <summary>FileShare.Read: other programs can read but not modify the file while it is being sent.</summary>
    private Stream Open(OfferFile file) => external.Owns(file.ServePath)
        ? external.OpenRead(file.ServePath)
        : new FileStream(file.ServePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 1024 * 1024, FileOptions.SequentialScan | FileOptions.Asynchronous);

    private async Task<byte[]?> MakeThumbnailAsync(OfferFile file)
    {
        await ThumbnailSlots.WaitAsync();
        try
        {
            return await Task.Run(() =>
            {
                try
                {
                    using Stream stream = external.Owns(file.ServePath)
                        ? external.OpenRead(file.ServePath)
                        : new FileStream(file.ServePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                    return thumbnailMaker.Make(stream, ThumbnailSize);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    logger.LogDebug(ex, "No small copy of {Path}", file.ServePath);
                    return null;
                }
            });
        }
        finally
        {
            ThumbnailSlots.Release();
        }
    }

    internal async Task<PeerResponse> GetHashAsync(DeviceId caller, string offerId, string fileId, CancellationToken cancellationToken)
    {
        (PeerResponse? error, (Offer, OfferFile, Recipient)? found) = Find(caller, offerId, fileId);
        if (error is not null)
        {
            return error;
        }

        (Offer offer, OfferFile file, _) = found!.Value;
        if (!IsUnchanged(file))
        {
            MarkChanged(offer, file);
            return PeerResponse.Problem(HttpStatusCode.PreconditionFailed, ApiErrorCodes.SourceChanged);
        }

        string? hash = await hasher.TryGetAsync(file.ServePath, file.Size, file.ModifiedAt, HashWait, cancellationToken);
        return hash is null ? PeerResponse.Empty(HttpStatusCode.Accepted) : PeerResponse.Json(new FileHashResponse(hash));
    }

    internal async Task<PeerResponse> HandleReceiptAsync(DeviceId caller, string offerId, OfferReceipt receipt)
    {
        RecipientState? state = receipt.Status switch
        {
            ReceiptStatus.Downloading => RecipientState.Downloading,
            ReceiptStatus.Completed => RecipientState.Completed,
            ReceiptStatus.Partial => RecipientState.Partial,
            ReceiptStatus.Failed => RecipientState.Failed,
            ReceiptStatus.Declined => RecipientState.Declined,
            _ => null,
        };

        lock (gate)
        {
            if (state is null || !offers.TryGetValue(offerId, out Offer? offer) || !offer.Recipients.ContainsKey(caller))
            {
                return PeerResponse.Problem(HttpStatusCode.NotFound, ApiErrorCodes.NotFound);
            }
        }

        await SetRecipientStateAsync(offerId, caller, state.Value);
        return PeerResponse.Empty(HttpStatusCode.NoContent);
    }

    /// <summary>A recipient read the file to its end. Its hash started when the download did, and is usually ready.</summary>
    private async Task AuditFileSentAsync(Offer offer, OfferFile file, DeviceId recipient)
    {
        if (!audit.IsOn)
        {
            return;
        }

        string? sha256 = await hasher.TryGetAsync(file.ServePath, file.Size, file.ModifiedAt, AuditHashWait, CancellationToken.None);
        audit.Write(AuditEvent.FileSent, () => new JsonObject
        {
            ["offer"] = offer.Id,
            ["group"] = audit.GroupInfo(offer.GroupId),
            ["to"] = audit.Peer(recipient),
            ["file"] = file.RelativePath,
            ["size"] = file.Size,
            ["sha256"] = sha256,
        });
    }

    private (PeerResponse? Error, (Offer, OfferFile, Recipient)? Found) Find(DeviceId caller, string offerId, string fileId)
    {
        lock (gate)
        {
            if (!offers.TryGetValue(offerId, out Offer? offer))
            {
                return (PeerResponse.Problem(HttpStatusCode.NotFound, ApiErrorCodes.NotFound), null);
            }

            if (!offer.Recipients.TryGetValue(caller, out Recipient? recipient))
            {
                return (PeerResponse.Problem(HttpStatusCode.Forbidden, ApiErrorCodes.NotRecipient), null);
            }

            // Still in the group the offer was sent to, contact or not (removed members lose access); else still a contact.
            if (!groups.CanExchangeFiles(caller, offer.GroupId))
            {
                return (PeerResponse.Problem(HttpStatusCode.Forbidden, ApiErrorCodes.NotTrusted), null);
            }

            if (offer.State != OfferState.Open || offer.ExpiresAt <= timeProvider.GetUtcNow())
            {
                return (PeerResponse.Problem(HttpStatusCode.Gone, ApiErrorCodes.OfferClosed), null);
            }

            OfferFile? file = offer.Files.FirstOrDefault(f => f.FileId == fileId && !f.IsDirectory);
            return file is null
                ? (PeerResponse.Problem(HttpStatusCode.NotFound, ApiErrorCodes.NotFound), null)
                : (null, (offer, file, recipient));
        }
    }

    // ───────────── Helpers ─────────────

    private static bool IsLocked(string path)
    {
        try
        {
            using var probe = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return false;
        }
        catch (IOException ex) when (ex.HResult == unchecked((int)0x80070020))
        {
            // ERROR_SHARING_VIOLATION: someone has it open for writing.
            return true;
        }
    }

    private bool IsUnchanged(OfferFile file)
    {
        if (external.Owns(file.ServePath))
        {
            return external.Describe(file.ServePath) is { } shared
                && shared.Size == file.Size && ToMsPrecision(shared.ModifiedAt.UtcDateTime) == file.ModifiedAt;
        }

        var info = new FileInfo(file.ServePath);
        return info.Exists && info.Length == file.Size && ToMsPrecision(info.LastWriteTimeUtc) == file.ModifiedAt;
    }

    private static string ETagFor(OfferFile file) =>
        $"\"{file.Size:x}-{file.ModifiedAt.ToUnixTimeMilliseconds():x}\"";

    private async Task<OfferFile> SnapshotAsync(string offerId, OfferFile file, CancellationToken cancellationToken)
    {
        string dir = Path.Combine(paths.SnapshotsDirectory, offerId);
        Directory.CreateDirectory(dir);
        string target = Path.Combine(dir, file.FileId);

        // ReadWrite sharing: the point is to copy a file another program is still writing.
        await using (var source = new FileStream(file.SourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1024 * 1024, FileOptions.Asynchronous))
        await using (var copy = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None, 1024 * 1024, FileOptions.Asynchronous))
        {
            await source.CopyToAsync(copy, cancellationToken);
        }

        File.SetLastWriteTimeUtc(target, file.ModifiedAt.UtcDateTime);
        var info = new FileInfo(target);
        return file with { SnapshotPath = target, Size = info.Length, ModifiedAt = ToMsPrecision(info.LastWriteTimeUtc) };
    }

    private void MarkChanged(Offer offer, OfferFile file)
    {
        lock (gate)
        {
            if (file.Changed)
            {
                return;
            }

            int index = offer.Files.IndexOf(file);
            offer.Files[index] = file with { Changed = true };
        }

        _ = ExecuteAsync("UPDATE OfferFiles SET Changed = 1 WHERE OfferId = @offerId AND FileId = @fileId;", new { offerId = offer.Id, fileId = file.FileId });
        Changed?.Invoke(this, offer.Id);
    }

    private async Task SetRecipientStateAsync(string offerId, DeviceId recipient, RecipientState state, RecipientState? onlyIf = null)
    {
        bool done;
        lock (gate)
        {
            if (!offers.TryGetValue(offerId, out Offer? offer) || !offer.Recipients.TryGetValue(recipient, out Recipient? r) || (onlyIf is not null && r.State != onlyIf))
            {
                return;
            }

            r.State = state;
            done = offer.State == OfferState.Open && offer.Recipients.Values.All(x => x.State is RecipientState.Completed or RecipientState.Declined);
            if (done)
            {
                offer.State = OfferState.Done;
            }
        }

        await ExecuteAsync(
            "UPDATE OfferRecipients SET State = @state, UpdatedAt = @now, DeliveredAt = COALESCE(DeliveredAt, CASE WHEN @state <> 'pending' THEN @now END) WHERE OfferId = @offerId AND DeviceId = @deviceId;",
            new { state = Name(state), now = NowMs(), offerId, deviceId = recipient.Value });
        if (done)
        {
            await SetOfferStateAsync(offerId, OfferState.Done);
        }
        else
        {
            Changed?.Invoke(this, offerId);
        }
    }

    private async Task SetOfferStateAsync(string offerId, OfferState state)
    {
        await ExecuteAsync("UPDATE Offers SET State = @state, ClosedAt = @now WHERE OfferId = @offerId;", new { state = Name(state), now = NowMs(), offerId });
        if (state != OfferState.Open)
        {
            TryDeleteDirectory(Path.Combine(paths.SnapshotsDirectory, offerId));
            logger.LogInformation("Offer {Offer} closed: {State}", offerId, state);
        }

        Changed?.Invoke(this, offerId);
    }

    private async Task InsertAsync(Offer offer, CancellationToken cancellationToken)
    {
        await using SqliteConnection connection = await database.OpenAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        await connection.ExecuteAsync(
            """
            INSERT INTO Offers (OfferId, GroupId, Note, TotalBytes, State, CreatedAt, ExpiresAt, ServerId)
            VALUES (@Id, @GroupId, @Note, @TotalBytes, 'open', @createdAt, @expiresAt, @server);
            """,
            new
            {
                offer.Id, offer.GroupId, offer.Note, offer.TotalBytes, createdAt = offer.CreatedAt.ToUnixTimeMilliseconds(),
                expiresAt = offer.ExpiresAt.ToUnixTimeMilliseconds(), server = offer.Server?.Value,
            },
            transaction);
        await connection.ExecuteAsync(
            """
            INSERT INTO OfferFiles (OfferId, FileId, RelativePath, Size, ModifiedAt, SourcePath, SnapshotPath)
            VALUES (@OfferId, @FileId, @RelativePath, @Size, @ModifiedAt, @SourcePath, @SnapshotPath);
            """,
            offer.Files.Select(f => new { OfferId = offer.Id, f.FileId, f.RelativePath, f.Size, ModifiedAt = f.ModifiedAt.ToUnixTimeMilliseconds(), f.SourcePath, f.SnapshotPath }),
            transaction);
        await connection.ExecuteAsync(
            "INSERT INTO OfferRecipients (OfferId, DeviceId, State) VALUES (@OfferId, @DeviceId, 'pending');",
            offer.Recipients.Keys.Select(r => new { OfferId = offer.Id, DeviceId = r.Value }),
            transaction);
        await transaction.CommitAsync(cancellationToken);
    }

    private async Task ExecuteAsync(string sql, object parameters)
    {
        await using SqliteConnection connection = await database.OpenAsync();
        await connection.ExecuteAsync(sql, parameters);
    }

    private void ReportProgress(string offerId)
    {
        DateTimeOffset now = timeProvider.GetUtcNow();
        lock (gate)
        {
            if (lastProgress.TryGetValue(offerId, out DateTimeOffset last) && now - last < ProgressEvery)
            {
                return;
            }

            lastProgress[offerId] = now;
        }

        Changed?.Invoke(this, offerId);
    }

    private long NowMs() => timeProvider.GetUtcNow().ToUnixTimeMilliseconds();

    private static string Name<T>(T value)
        where T : struct, Enum => value.ToString().ToLowerInvariant();

    private static DateTimeOffset FromMs(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms);

    /// <summary>The database keeps milliseconds; compare file times at that precision.</summary>
    internal static DateTimeOffset ToMsPrecision(DateTime utc) => FromMs(new DateTimeOffset(utc, TimeSpan.Zero).ToUnixTimeMilliseconds());

    private void TryDeleteDirectory(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
        catch (IOException ex)
        {
            logger.LogWarning(ex, "Could not delete {Directory}", dir);
        }
    }

    private sealed class Offer(string id, DateTimeOffset createdAt, DateTimeOffset expiresAt, string? note, OfferState state)
    {
        public string Id { get; } = id;

        public DateTimeOffset CreatedAt { get; } = createdAt;

        /// <summary>On a group server, when the server deletes it, once it is there.</summary>
        public DateTimeOffset ExpiresAt { get; set; } = expiresAt;

        public string? Note { get; } = note;

        public string? GroupId { get; init; }

        /// <summary>The group server it goes to, for the whole group.</summary>
        public DeviceId? Server { get; init; }

        /// <summary>Why the server did not take it.</summary>
        public string? Error { get; set; }

        /// <summary>Files that members can still download from the server.</summary>
        public bool IsKeptByServer => Server is not null && State == OfferState.Done && Files.Count > 0;

        /// <summary>Not up yet, also when it began before a restart; or stopped, and the server does not know.</summary>
        public bool WaitsForServer => !Recalled && Recipients[Server!.Value].State switch
        {
            RecipientState.Pending => State is OfferState.Open or OfferState.Withdrawn,
            RecipientState.Downloading => State == OfferState.Open,
            _ => false,
        };

        public OfferState State { get; set; } = state;

        public List<OfferFile> Files { get; init; } = [];

        public Dictionary<DeviceId, Recipient> Recipients { get; } = [];

        public bool Recalled { get; set; }

        public long TotalBytes => Files.Sum(f => f.Size);

        public SentOffer ToSnapshot() => new(
            Id, CreatedAt, ExpiresAt, Note, TotalBytes,
            [.. Files.Where(f => !f.RelativePath.Contains('/') || f.RelativePath.IndexOf('/') == f.RelativePath.Length - 1).Select(f => f.RelativePath)],
            State,
            Files.Any(f => f.Changed),
            [.. Recipients.Select(r => new SentRecipient(r.Key, r.Value.State, Interlocked.Read(ref r.Value.BytesServed)))],
            GroupId,
            [.. Files.Where(f => !f.IsDirectory).Select(f => f.SnapshotPath ?? f.SourcePath)],
            Recalled, Server, Error);
    }

    /// <param name="SnapshotPath">Temporary copy served instead of the original, if any.</param>
    private sealed record OfferFile(
        string FileId, string RelativePath, long Size, DateTimeOffset ModifiedAt, string SourcePath, string? SnapshotPath, bool IsDirectory, bool Changed)
    {
        public string ServePath => SnapshotPath ?? SourcePath;
    }

    private sealed class Recipient
    {
        public long BytesServed;

        public RecipientState State { get; set; }
    }

    private sealed class OfferRow
    {
        public string OfferId { get; init; } = "";

        public string? GroupId { get; init; }

        public string? Note { get; init; }

        public long TotalBytes { get; init; }

        public string State { get; init; } = "";

        public long CreatedAt { get; init; }

        public long ExpiresAt { get; init; }

        public long Recalled { get; init; }

        public string? ServerId { get; init; }

        public string? Error { get; init; }
    }

    private sealed class OfferFileRow
    {
        public string OfferId { get; init; } = "";

        public string FileId { get; init; } = "";

        public string RelativePath { get; init; } = "";

        public long Size { get; init; }

        public long ModifiedAt { get; init; }

        public string SourcePath { get; init; } = "";

        public string? SnapshotPath { get; init; }

        public long Changed { get; init; }

        public OfferFile ToFile() =>
            new(FileId, RelativePath, Size, FromMs(ModifiedAt), SourcePath, SnapshotPath, RelativePath.EndsWith('/'), Changed != 0);
    }

    private sealed class RecipientRow
    {
        public string OfferId { get; init; } = "";

        public string DeviceId { get; init; } = "";

        public string State { get; init; } = "";
    }
}

/// <summary>
/// Counts bytes read (sender progress), tells when the file was read to its end (<paramref name="size"/> bytes, wherever
/// a range started), and runs a callback when the response is done with it.
/// </summary>
internal sealed class CountingStream(Stream inner, long size, Action<int> onRead, Action onEnd, Action onDispose) : Stream
{
    private int disposed;
    private long position = -1;
    private bool ended;

    public override bool CanRead => true;

    public override bool CanSeek => inner.CanSeek;

    public override bool CanWrite => false;

    public override long Length => inner.Length;

    public override long Position { get => inner.Position; set => position = inner.Position = value; }

    public override int Read(byte[] buffer, int offset, int count) => Counted(inner.Read(buffer, offset, count));

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        Counted(await inner.ReadAsync(buffer, cancellationToken));

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override long Seek(long offset, SeekOrigin origin) => position = inner.Seek(offset, origin);

    public override void Flush()
    {
    }

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing && Interlocked.Exchange(ref disposed, 1) == 0)
        {
            inner.Dispose();
            onDispose();
        }

        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) == 0)
        {
            await inner.DisposeAsync();
            onDispose();
        }

        await base.DisposeAsync();
    }

    private int Counted(int read)
    {
        if (read > 0)
        {
            onRead(read);
        }

        if (position < 0)
        {
            position = inner.CanSeek ? inner.Position - read : 0;
        }

        position += read;
        if (!ended && (read == 0 || position >= size))
        {
            ended = true;
            onEnd();
        }

        return read;
    }
}
