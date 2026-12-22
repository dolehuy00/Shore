using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Dapper;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Shore.Core.Identity;
using Shore.Core.Localization;
using Shore.Core.Platform;
using Shore.Core.Settings;
using Shore.Core.Transfers;
using Shore.Core.Trust;
using Shore.Engine.Api;
using Shore.Engine.Monitoring;
using Shore.Engine.Settings;
using Shore.Engine.Storage;
using Shore.Engine.Trust;

namespace Shore.Engine.Transfers;

public sealed record OfferKey(DeviceId SenderId, string OfferId);

/// <summary>
/// Receiving side (docs/06-file-transfer.md): offers land in the inbox; the user decides whether to download.
/// Downloads resume within the reconnect window, are checked against the sender's SHA-256, never overwrite
/// an existing file and are marked as coming from another computer.
/// </summary>
public sealed class InboxService(
    SqliteDatabase database,
    PeerClient client,
    TrustStore trust,
    FileDownloader downloader,
    SettingsService settings,
    AppPaths paths,
    IFileTagger fileTagger,
    IPolicyProvider policy,
    UsageStatsService usage,
    AuditLog audit,
    TimeProvider timeProvider,
    ILogger<InboxService> logger)
{
    /// <summary>Pictures from a contact up to this size in all download by themselves (docs/15-chat.md §6.3).</summary>
    public const long ChatPictureMaxBytes = 20L << 20;

    public const int ParallelFiles = 4;

    private const long FreeSpaceMargin = 1024L * 1024 * 1024;
    private static readonly TimeSpan HistoryRetention = TimeSpan.FromDays(90);
    private static readonly TimeSpan ProgressEvery = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan HashWait = TimeSpan.FromMinutes(10);

    /// <summary>What came of a file is kept this long to go on from.</summary>
    private static readonly TimeSpan PartialRetention = TimeSpan.FromDays(7);

    /// <summary>A small copy bigger than this is not one (the sender makes them at most 640 px, tens of KB).</summary>
    private const long PreviewMaxBytes = 1L << 20;
    private static readonly TimeSpan PreviewTimeout = TimeSpan.FromSeconds(20);

    /// <summary>Small copies the sender could not give are asked for again after this long, not each time a card shows.</summary>
    private static readonly TimeSpan PreviewRetry = TimeSpan.FromMinutes(1);

    private readonly Lock gate = new();
    private readonly Dictionary<OfferKey, Item> items = [];
    private readonly HashSet<OfferKey> previewing = [];
    private readonly Dictionary<OfferKey, DateTimeOffset> previewTried = [];

    /// <summary>A new offer arrived (for the "file đến" popup).</summary>
    public event EventHandler<ReceivedOffer>? OfferArrived;

    /// <summary>Raised whenever an offer's state or progress changes.</summary>
    public event EventHandler<OfferKey>? Changed;

    public async Task LoadAsync(CancellationToken cancellationToken)
    {
        long since = (timeProvider.GetUtcNow() - HistoryRetention).ToUnixTimeMilliseconds();
        await using SqliteConnection connection = await database.OpenAsync(cancellationToken);

        // Running when the app went (docs/06-file-transfer.md §5): these go on below, with the files picked then.
        var interrupted = (await connection.QueryAsync<(string SenderId, string OfferId, string FileId)>(
            """
            SELECT SenderId, OfferId, FileId FROM InboxFiles JOIN InboxOffers USING (SenderId, OfferId)
            WHERE InboxOffers.State = 'downloading' AND InboxFiles.State = 'downloading';
            """)).ToLookup(f => new OfferKey(DeviceId.Parse(f.SenderId), f.OfferId), f => f.FileId);
        await connection.ExecuteAsync("UPDATE InboxOffers SET State = 'failed' WHERE State = 'downloading';");

        var offerRows = await connection.QueryAsync<InboxOfferRow>(
            "SELECT SenderId, OfferId, Note, TotalBytes, ReceivedAt, SentAt, ExpiresAt, State, Recalled, ChatPicture, GroupId, ServerId FROM InboxOffers WHERE ReceivedAt >= @since;", new { since });
        var fileRows = (await connection.QueryAsync<InboxFileRow>(
            "SELECT SenderId, OfferId, FileId, RelativePath, Size, ModifiedAt, State, FinalPath, Error, Sha256 FROM InboxFiles;"))
            .ToLookup(f => (f.SenderId, f.OfferId));

        lock (gate)
        {
            foreach (InboxOfferRow row in offerRows)
            {
                var key = new OfferKey(DeviceId.Parse(row.SenderId), row.OfferId);
                var item = new Item(
                    key, row.Note, DateTimeOffset.FromUnixTimeMilliseconds(row.ReceivedAt), DateTimeOffset.FromUnixTimeMilliseconds(row.SentAt ?? row.ReceivedAt),
                    DateTimeOffset.FromUnixTimeMilliseconds(row.ExpiresAt))
                {
                    State = Enum.Parse<InboxState>(row.State, true),
                    Recalled = row.Recalled != 0,
                    ChatPicture = row.ChatPicture != 0,
                    GroupId = row.GroupId,
                    Server = row.ServerId is null ? null : DeviceId.Parse(row.ServerId),
                };
                foreach (InboxFileRow file in fileRows[(row.SenderId, row.OfferId)])
                {
                    if (RelativePath.TrySanitize(file.RelativePath, out string[]? segments, out bool isDirectory))
                    {
                        item.Files.Add(new FileItem(file.FileId, file.RelativePath, segments, file.Size, isDirectory,
                            file.ModifiedAt is { } ms ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : null)
                        {
                            State = Enum.Parse<InboxFileState>(file.State, true),
                            FinalPath = file.FinalPath,
                            Error = file.Error,
                            BytesReceived = file.State == "completed" ? file.Size : 0,
                            SignedSha256 = row.ServerId is null ? null : file.Sha256,
                        });
                    }
                }

                if (item.State == InboxState.Failed)
                {
                    // A file that failed has its reason; with none, the app went while it downloaded.
                    item.Error = ReasonOf(item, L.T("App đã tắt khi đang tải."));
                }

                items[key] = item;
            }
        }

        DeleteLeftoverPartialFiles();
        LoadPreviews();
        foreach (IGrouping<OfferKey, string> offer in interrupted)
        {
            Download(offer.Key, [.. offer]);
        }
    }

    public IReadOnlyList<ReceivedOffer> GetOffers()
    {
        lock (gate)
        {
            return [.. items.Values.OrderByDescending(i => i.ReceivedAt).Select(i => i.ToSnapshot())];
        }
    }

    public ReceivedOffer? Get(OfferKey key)
    {
        lock (gate)
        {
            return items.TryGetValue(key, out Item? item) ? item.ToSnapshot() : null;
        }
    }

    // ───────────── User actions ─────────────

    /// <summary>
    /// Downloads (or retries) the files not received yet; <paramref name="fileIds"/> limits it to the files the
    /// user picked ("Chọn file…"). Returns immediately.
    /// </summary>
    public void Download(OfferKey key, IReadOnlyCollection<string>? fileIds = null)
    {
        Item? item;
        lock (gate)
        {
            if (!items.TryGetValue(key, out item)
                || item.State is not (InboxState.New or InboxState.Partial or InboxState.Failed or InboxState.Cancelled)
                || item.ExpiresAt <= timeProvider.GetUtcNow())
            {
                return;
            }

            item.State = InboxState.Downloading;
            item.Error = null;
            item.Cancellation = new CancellationTokenSource();
        }

        HashSet<string>? selection = fileIds is null ? null : new HashSet<string>(fileIds, StringComparer.Ordinal);
        _ = Task.Run(() => DownloadOfferAsync(item, selection, item.Cancellation.Token));
    }

    public void Cancel(OfferKey key)
    {
        lock (gate)
        {
            if (items.TryGetValue(key, out Item? item))
            {
                item.Cancellation?.Cancel();
            }
        }
    }

    public async Task DeclineAsync(OfferKey key)
    {
        Item? item;
        lock (gate)
        {
            if (!items.TryGetValue(key, out item) || item.State != InboxState.New)
            {
                return;
            }

            item.State = InboxState.Declined;
        }

        await SaveOfferStateAsync(key, InboxState.Declined);
        AuditDeclined(key);
        await SendReceiptAsync(item, ReceiptStatus.Declined);
    }

    /// <summary>
    /// "Xóa" (docs/06-file-transfer.md §12): takes offers out of the inbox. With <paramref name="deleteFiles"/> the files
    /// received for them go too, with the folders that are left empty (never the download folder itself). An offer not
    /// answered yet is declined first, so the sender knows; one still downloading is left alone (cancel it first).
    /// </summary>
    /// <returns>The offers removed, and the received files that could not be deleted.</returns>
    public async Task<(int Removed, int FilesKept)> RemoveAsync(IReadOnlyCollection<OfferKey> keys, bool deleteFiles)
    {
        List<Item> removed = [];
        lock (gate)
        {
            foreach (OfferKey key in keys)
            {
                if (items.TryGetValue(key, out Item? item) && item.State != InboxState.Downloading)
                {
                    items.Remove(key);
                    removed.Add(item);
                }
            }
        }

        int kept = 0;
        foreach (Item item in removed)
        {
            await using (SqliteConnection connection = await database.OpenAsync())
            {
                await connection.ExecuteAsync(
                    "DELETE FROM InboxOffers WHERE SenderId = @sender AND OfferId = @offerId;",
                    new { sender = item.Key.SenderId.Value, offerId = item.Key.OfferId });
            }

            DeletePreviews(item.Key);
            DeletePartialFiles(item);

            if (item.State == InboxState.New && item.ExpiresAt > timeProvider.GetUtcNow())
            {
                AuditDeclined(item.Key);
                _ = SendReceiptAsync(item, ReceiptStatus.Declined);
            }

            if (deleteFiles)
            {
                kept += DeleteReceivedFiles(item);
            }

            logger.LogInformation("Inbox offer {Offer} from {Sender} removed{Files}", item.Key.OfferId, item.Key.SenderId, deleteFiles ? " with its files" : "");
            Changed?.Invoke(this, item.Key);
        }

        return (removed.Count, kept);
    }

    /// <returns>How many files are still there.</returns>
    private int DeleteReceivedFiles(Item item)
    {
        string downloads = Path.GetFullPath(settings.Current.DownloadDirectory);
        string senderRoot = Path.GetFullPath(DestinationRoot(item.Key.SenderId));
        int kept = 0;
        HashSet<string> folders = [];
        foreach (FileItem file in item.Files.Where(f => !f.IsDirectory && f.FinalPath is not null))
        {
            try
            {
                File.Delete(file.FinalPath!);
                folders.Add(Path.GetDirectoryName(Path.GetFullPath(file.FinalPath!))!);
            }
            catch (DirectoryNotFoundException)
            {
                // Its folder is gone already, and the file with it.
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(ex, "Could not delete {Path}", file.FinalPath);
                kept++;
            }
        }

        // Deepest first, so a folder emptied by its subfolders goes too.
        foreach (string folder in folders.OrderByDescending(f => f.Length))
        {
            for (string? dir = folder;
                dir is not null && dir.StartsWith(downloads + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(dir, senderRoot, StringComparison.OrdinalIgnoreCase);
                dir = Path.GetDirectoryName(dir))
            {
                try
                {
                    if (!Directory.Exists(dir) || Directory.EnumerateFileSystemEntries(dir).Any())
                    {
                        break;
                    }

                    Directory.Delete(dir);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    break;
                }
            }
        }

        return kept;
    }

    /// <summary>Marks offers past their expiry so the inbox stops offering to download them.</summary>
    public async Task ExpireAsync()
    {
        DateTimeOffset now = timeProvider.GetUtcNow();
        OfferKey[] expired;
        lock (gate)
        {
            expired = [.. items.Values.Where(i => (i.State is InboxState.New or InboxState.Partial or InboxState.Failed or InboxState.Cancelled) && i.ExpiresAt <= now).Select(i => i.Key)];
            foreach (OfferKey key in expired)
            {
                items[key].State = InboxState.Expired;
            }
        }

        foreach (OfferKey key in expired)
        {
            DeletePartialFiles(key);
            await SaveOfferStateAsync(key, InboxState.Expired);
        }
    }

    // ───────────── Called by the API ─────────────

    internal Task<bool> HandleOfferAsync(DeviceId sender, OfferManifest manifest) => TakeOfferAsync(sender, manifest, null, null, history: false);

    /// <summary>
    /// Files that <paramref name="author"/> sent to the whole group, to download from its group server
    /// (docs/23-group-server.md §5.4): the author's signed list, which the caller checked, says what each file must hash to.
    /// </summary>
    /// <param name="history">Sent before we joined: shown, and neither told of nor downloaded by itself.</param>
    internal Task HandleServerOfferAsync(DeviceId server, string groupId, DeviceId author, GroupOfferBody offer, bool history) =>
        TakeOfferAsync(author, offer.ToManifest(groupId), server, offer.Files.Where(f => f.Sha256 is not null).ToDictionary(f => f.FileId, f => f.Sha256!), history);

    private async Task<bool> TakeOfferAsync(DeviceId sender, OfferManifest manifest, DeviceId? server, Dictionary<string, string>? hashes, bool history)
    {
        if (!TryValidate(manifest, out List<FileItem>? files))
        {
            return false;
        }

        var key = new OfferKey(sender, manifest.OfferId);
        // Text alone ("Gửi văn bản") has nothing to download: it is received with the offer.
        DateTimeOffset now = timeProvider.GetUtcNow();
        // As for messages: a sender's clock ahead of ours does not put the offer after what comes next.
        var item = new Item(key, manifest.Note, now, manifest.CreatedAt < now ? manifest.CreatedAt : now, manifest.ExpiresAt)
        {
            State = files.Count == 0 ? InboxState.Completed : manifest.ExpiresAt <= now ? InboxState.Expired : InboxState.New,
            GroupId = manifest.GroupId,
            Server = server,
        };
        item.Files.AddRange(files);
        foreach (FileItem file in files)
        {
            file.SignedSha256 = hashes?.GetValueOrDefault(file.FileId);
        }

        lock (gate)
        {
            // Delivery is retried by the sender; the second copy is simply acknowledged.
            if (!items.TryAdd(key, item))
            {
                return true;
            }
        }

        // "Tự nhận file" for this contact (docs/06-file-transfer.md §10), or pictures to show in the conversation, the
        // group's one too (docs/16-group-chat.md §6.3), but only from a contact. Only the latter go again if the sender
        // takes them back: the person did not choose to keep them.
        bool autoAccept = false;
        if (item.State == InboxState.New && !history && trust.Get(sender) is { TrustLevel: TrustLevel.Trusted } contact)
        {
            autoAccept = contact.AutoAcceptMaxBytes is { } limit && item.TotalBytes <= (limit == TrustStore.FollowSettingsLimit ? settings.Current.AutoAcceptMaxBytes : limit);
            item.ChatPicture = !autoAccept && settings.Current.ChatAutoDownloadPictures && item.TotalBytes <= ChatPictureMaxBytes
                && files.All(f => !f.IsDirectory && StorageReport.IsPicture(f.RelativePath));
        }

        await InsertAsync(item);
        logger.LogInformation("Offer {Offer} received from {Sender}: {Files} entries, {Bytes} bytes", key.OfferId, sender, files.Count, item.TotalBytes);
        audit.Write(AuditEvent.OfferReceived, () => new JsonObject
        {
            ["offer"] = key.OfferId,
            ["group"] = audit.GroupInfo(item.GroupId),
            ["from"] = audit.Peer(sender),
            ["files"] = files.Count(f => !f.IsDirectory),
            ["bytes"] = item.TotalBytes,
            ["text"] = item.Note is not null,
        });

        if (autoAccept || item.ChatPicture)
        {
            Download(key);
        }
        else
        {
            FetchPreviews(key);
        }

        if (!history && item.State != InboxState.Expired)
        {
            OfferArrived?.Invoke(this, item.ToSnapshot());
        }

        Changed?.Invoke(this, key);
        return true;
    }

    internal async Task HandleWithdrawnAsync(DeviceId sender, string offerId)
    {
        var key = new OfferKey(sender, offerId);
        lock (gate)
        {
            if (!items.TryGetValue(key, out Item? item) || item.State is InboxState.Completed or InboxState.Declined)
            {
                return;
            }

            item.State = InboxState.Withdrawn;
            item.Cancellation?.Cancel();
        }

        DeletePartialFiles(key);
        await SaveOfferStateAsync(key, InboxState.Withdrawn);
    }

    /// <summary>
    /// The sender took these offers back from the conversation ("Thu hồi", docs/15-chat.md §6.3): downloads stop, pictures
    /// that downloaded by themselves for it are deleted, and files the person downloaded stay where they are.
    /// </summary>
    internal async Task HandleRecalledAsync(DeviceId sender, IReadOnlyCollection<string> offerIds)
    {
        foreach (string offerId in offerIds)
        {
            var key = new OfferKey(sender, offerId);
            List<string> delete = [];
            InboxState state;
            lock (gate)
            {
                if (!items.TryGetValue(key, out Item? item) || item.Recalled)
                {
                    continue;
                }

                item.Recalled = true;
                item.Cancellation?.Cancel();
                foreach (FileItem file in item.Files)
                {
                    file.PreviewPath = null;
                }
                if (item.ChatPicture)
                {
                    delete.AddRange(item.Files.Where(f => f.State == InboxFileState.Completed && f.FinalPath is not null).Select(f => f.FinalPath!));
                    item.State = InboxState.Withdrawn;
                }
                else if (item.State is not (InboxState.Completed or InboxState.Partial or InboxState.Declined))
                {
                    item.State = InboxState.Withdrawn;
                }

                state = item.State;
            }

            DeletePreviews(key);
            DeletePartialFiles(key);
            foreach (string file in delete)
            {
                try
                {
                    File.Delete(file);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Open in a viewer: it stays, like a file the person downloaded.
                    logger.LogDebug(ex, "Recalled picture {File} not deleted", file);
                }
            }

            await using (SqliteConnection connection = await database.OpenAsync())
            {
                await connection.ExecuteAsync(
                    "UPDATE InboxOffers SET Recalled = 1, State = @state WHERE SenderId = @sender AND OfferId = @offerId;",
                    new { state = Name(state), sender = sender.Value, offerId });
            }

            Changed?.Invoke(this, key);
        }
    }

    // ───────────── Small copies of pictures (docs/19-transfers-preview.md §7) ─────────────

    /// <summary>
    /// Fetches the small copies of an offer of pictures not downloaded, to show in the conversation: from a contact, or
    /// through a group from any member; never from anyone else. Does nothing while it runs, when every picture has one or
    /// is here, or within <see cref="PreviewRetry"/> of the last try. Returns immediately.
    /// </summary>
    public void FetchPreviews(OfferKey key)
    {
        lock (gate)
        {
            if (!items.TryGetValue(key, out Item? item) || !WantsPreviews(item)
                || (previewTried.TryGetValue(key, out DateTimeOffset tried) && timeProvider.GetUtcNow() - tried < PreviewRetry)
                || !previewing.Add(key))
            {
                return;
            }
        }

        _ = FetchPreviewsAsync(key);
    }

    /// <summary>A small copy shown in place of a picture not downloaded, in the app's own folder (never the download folder).</summary>
    public bool IsPreview(string path) =>
        path.StartsWith(paths.PreviewsDirectory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    /// <summary>Pictures only, not all here, not taken back, not downloading by themselves, from someone allowed to show them.</summary>
    private bool WantsPreviews(Item item) =>
        !item.Recalled && !item.ChatPicture
        && item.State is InboxState.New or InboxState.Partial or InboxState.Failed or InboxState.Cancelled
        && IsPictures(item)
        && item.Files.Any(f => f.PreviewPath is null && f.State != InboxFileState.Completed)
        && (item.GroupId is not null || trust.Get(item.Key.SenderId) is { TrustLevel: TrustLevel.Trusted });

    private static bool IsPictures(Item item) =>
        item.Files.Count > 0 && item.Files.All(f => !f.IsDirectory && StorageReport.IsPicture(f.RelativePath));

    private async Task FetchPreviewsAsync(OfferKey key)
    {
        try
        {
            List<(string FileId, string Path)> wanted;
            DeviceId source = key.SenderId;
            lock (gate)
            {
                source = items.GetValueOrDefault(key)?.Source ?? source;
                wanted = items.TryGetValue(key, out Item? item)
                    ? [.. item.Files.Where(f => f.PreviewPath is null && f.State != InboxFileState.Completed).Select(f => (f.FileId, PreviewPathOf(key, f)))]
                    : [];
            }

            foreach ((string fileId, string path) in wanted)
            {
                byte[] jpeg;
                try
                {
                    using HttpResponseMessage response = await client.SendAsync(
                        source, b => new HttpRequestMessage(HttpMethod.Get, new Uri(b, $"offers/{key.OfferId}/files/{fileId}/thumbnail")),
                        PreviewTimeout, CancellationToken.None);
                    await PeerClient.EnsureSuccessAsync(response, CancellationToken.None);
                    if (response.Content.Headers.ContentLength is > PreviewMaxBytes)
                    {
                        continue;
                    }

                    jpeg = await response.Content.ReadAsByteArrayAsync();
                }
                catch (PeerApiException ex) when (ex.Status == (int)HttpStatusCode.NotFound)
                {
                    // None for this one (too big, or a kind the sender cannot read); the others may have one.
                    continue;
                }
                catch (Exception ex) when (ex is PeerUnreachableException or PeerApiException or HttpRequestException or TaskCanceledException)
                {
                    // Offline, the offer closed, or a version without small copies: asked again later.
                    logger.LogDebug(ex, "No small copies of offer {Offer} from {Sender}", key.OfferId, key.SenderId);
                    break;
                }

                if (jpeg.Length is 0 or > (int)PreviewMaxBytes)
                {
                    continue;
                }

                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    await File.WriteAllBytesAsync(path, jpeg);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    logger.LogWarning(ex, "Could not keep a small copy at {Path}", path);
                    break;
                }

                bool kept = false;
                lock (gate)
                {
                    if (items.TryGetValue(key, out Item? item) && !item.Recalled && item.Files.FirstOrDefault(f => f.FileId == fileId) is { } file)
                    {
                        file.PreviewPath = path;
                        kept = true;
                    }
                }

                if (!kept)
                {
                    // Removed or taken back meanwhile.
                    DeletePreviews(key);
                    return;
                }

                Changed?.Invoke(this, key);
            }
        }
        finally
        {
            lock (gate)
            {
                previewing.Remove(key);
                previewTried[key] = timeProvider.GetUtcNow();
            }
        }
    }

    private string PreviewFolderOf(OfferKey key) => Path.Combine(paths.PreviewsDirectory, key.SenderId.Value, key.OfferId);

    /// <summary>Under the file's own name, which the viewer shows; the file id may hold anything, so a hash of it names the folder.</summary>
    private string PreviewPathOf(OfferKey key, FileItem file) => Path.Combine(
        PreviewFolderOf(key), Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(file.FileId)))[..16], file.Segments[^1]);

    private void DeletePreviews(OfferKey key)
    {
        string folder = PreviewFolderOf(key);
        try
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }

            // The sender's folder too, once its last offer went.
            string sender = Path.GetDirectoryName(folder)!;
            if (Directory.Exists(sender) && !Directory.EnumerateFileSystemEntries(sender).Any())
            {
                Directory.Delete(sender);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Open in the viewer: it goes with the next start.
            logger.LogDebug(ex, "Small copies in {Folder} not deleted", folder);
        }
    }

    /// <summary>At start: the small copies of offers still here show again; those of the others (removed, too old) go.</summary>
    private void LoadPreviews()
    {
        if (!Directory.Exists(paths.PreviewsDirectory))
        {
            return;
        }

        HashSet<string> kept = new(StringComparer.OrdinalIgnoreCase);
        lock (gate)
        {
            foreach (Item item in items.Values)
            {
                kept.Add(PreviewFolderOf(item.Key));
                if (!IsPictures(item))
                {
                    continue;
                }

                foreach (FileItem file in item.Files)
                {
                    string path = PreviewPathOf(item.Key, file);
                    if (File.Exists(path))
                    {
                        file.PreviewPath = path;
                    }
                }
            }
        }

        try
        {
            foreach (string folder in Directory.EnumerateDirectories(paths.PreviewsDirectory).SelectMany(Directory.EnumerateDirectories).ToList())
            {
                if (!kept.Contains(folder))
                {
                    Directory.Delete(folder, recursive: true);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug(ex, "Old small copies not all deleted");
        }
    }

    // ───────────── Downloading ─────────────

    private async Task DownloadOfferAsync(Item item, HashSet<string>? selection, CancellationToken cancellationToken)
    {
        Changed?.Invoke(this, item.Key);
        await SaveOfferStateAsync(item.Key, InboxState.Downloading);
        try
        {
            string root = DestinationRoot(item.Key.SenderId);
            Directory.CreateDirectory(root);
            List<FileItem> wanted = [.. item.Files.Where(f => f.State != InboxFileState.Completed && (selection is null || selection.Contains(f.FileId)))];
            await SaveWantedAsync(item.Key, wanted);
            EnsureFreeSpace(root, wanted.Sum(f => f.Size) - wanted.Where(f => !f.IsDirectory).Sum(f => LengthOf(PartialPathOf(item.Key, root, f))));
            await SendReceiptAsync(item, ReceiptStatus.Downloading);

            // Folders of picked files are created on the way; empty folders only come with a full download.
            foreach (FileItem dir in wanted.Where(f => f.IsDirectory))
            {
                Directory.CreateDirectory(SafeCombine(root, dir.Segments));
                await SetFileResultAsync(item, dir, InboxFileState.Completed, null, null);
            }

            await Parallel.ForEachAsync(
                wanted.Where(f => !f.IsDirectory).ToList(),
                new ParallelOptions { MaxDegreeOfParallelism = ParallelFiles, CancellationToken = cancellationToken },
                (file, ct) => new ValueTask(DownloadFileAsync(item, root, file, ct)));
        }
        catch (DownloadFailedException ex)
        {
            item.Error = ex.Message;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            item.Error = L.F("Không tạo được thư mục nhận: {0}", ex.Message);
        }

        InboxState final;
        lock (gate)
        {
            int done = item.Files.Count(f => f.State == InboxFileState.Completed);
            bool pickedAllArrived = selection is not null
                && item.Files.Where(f => selection.Contains(f.FileId)).All(f => f.State == InboxFileState.Completed);
            final = item.State == InboxState.Withdrawn ? InboxState.Withdrawn
                : done == item.Files.Count ? InboxState.Completed
                : cancellationToken.IsCancellationRequested ? InboxState.Cancelled
                : pickedAllArrived ? InboxState.Partial
                : InboxState.Failed;
            if (final == InboxState.Failed && item.Error is null)
            {
                item.Error = ReasonOf(item);
            }

            item.State = final;
            item.ReconnectingUntil = null;
            item.Cancellation?.Dispose();
            item.Cancellation = null;
        }

        if (final is InboxState.Cancelled or InboxState.Withdrawn)
        {
            DeletePartialFiles(item);
        }

        await SaveOfferStateAsync(item.Key, final);
        await SaveWantedAsync(item.Key, []);
        await SendReceiptAsync(item, final switch
        {
            InboxState.Completed => ReceiptStatus.Completed,
            InboxState.Partial => ReceiptStatus.Partial,
            _ => ReceiptStatus.Failed,
        });
        logger.LogInformation("Offer {Offer} from {Sender}: {State}", item.Key.OfferId, item.Key.SenderId, final);
    }

    /// <summary>Why a download failed. One file: its own reason. Several: how many arrived, then the first reason.</summary>
    private static string? ReasonOf(Item item, string? otherwise = null)
    {
        string? reason = item.Files.FirstOrDefault(f => f.Error is not null)?.Error ?? otherwise;
        int files = item.Files.Count(f => !f.IsDirectory);
        int filesDone = item.Files.Count(f => !f.IsDirectory && f.State == InboxFileState.Completed);
        return files == 1 ? reason : L.F("{0}/{1} file đã nhận. {2}", filesDone, files, reason);
    }

    private async Task DownloadFileAsync(Item item, string root, FileItem file, CancellationToken cancellationToken)
    {
        string target = SafeCombine(root, file.Segments);
        string folder = Path.GetDirectoryName(target)!;
        string temp = PartialPathOf(item.Key, root, file);
        file.State = InboxFileState.Downloading;
        file.Error = null;
        file.BytesReceived = 0;
        Changed?.Invoke(this, item.Key);

        try
        {
            Directory.CreateDirectory(folder);
            var progress = new SyncProgress(p =>
            {
                file.BytesReceived = p.BytesReceived;
                item.ReconnectingUntil = p.ReconnectingUntil;
                ReportProgress(item);
            });
            string hash = await downloader.DownloadAsync(
                (offset, ifRange, ct) => RequestRangeAsync(item, file.FileId, offset, ifRange, ct),
                temp, file.Size, settings.Current.ReconnectWindow, progress, cancellationToken);

            string expected = item.Server is null ? await WaitForHashAsync(item.Key, file.FileId, cancellationToken) : file.SignedSha256 ?? "";
            if (!string.Equals(hash, expected, StringComparison.OrdinalIgnoreCase))
            {
                throw new DownloadFailedException(L.T("Dữ liệu bị hỏng khi truyền (checksum không khớp)."));
            }

            string final = UniquePath(target);
            File.Move(temp, final);
            if (file.ModifiedAt is { } modified)
            {
                File.SetLastWriteTimeUtc(final, modified.UtcDateTime);
            }

            if (policy.GetBoolean(PolicyNames.ApplyMarkOfTheWeb) != false)
            {
                fileTagger.MarkAsDownloaded(final);
            }

            await SetFileResultAsync(item, file, InboxFileState.Completed, final, null, hash);
            audit.Write(AuditEvent.FileReceived, () => new JsonObject
            {
                ["offer"] = item.Key.OfferId,
                ["group"] = audit.GroupInfo(item.GroupId),
                ["from"] = audit.Peer(item.Key.SenderId),
                ["file"] = file.RelativePath,
                ["savedTo"] = final,
                ["size"] = file.Size,
                ["sha256"] = hash,
            });
        }
        catch (Exception ex) when (ex is DownloadFailedException or OperationCanceledException or IOException or UnauthorizedAccessException)
        {
            if (ex is not DownloadFailedException { ConnectionLost: true } || LengthOf(temp) == 0)
            {
                TryDelete(temp);
            }

            await SetFileResultAsync(item, file, InboxFileState.Failed, null, ex is OperationCanceledException ? null : ex.Message);
            if (ex is OperationCanceledException)
            {
                throw;
            }
        }
    }

    private Task<HttpResponseMessage> RequestRangeAsync(Item item, string fileId, long offset, EntityTagHeaderValue? ifRange, CancellationToken cancellationToken) =>
        client.SendAsync(
            item.Source,
            baseUri =>
            {
                var request = new HttpRequestMessage(HttpMethod.Get, new Uri(baseUri, $"offers/{item.Key.OfferId}/files/{fileId}"));
                if (offset > 0)
                {
                    request.Headers.Range = new RangeHeaderValue(offset, null);
                    request.Headers.IfRange = ifRange is null ? null : new RangeConditionHeaderValue(ifRange);
                }

                return request;
            },
            TimeSpan.FromSeconds(15),
            cancellationToken,
            HttpCompletionOption.ResponseHeadersRead);

    /// <summary>The sender hashes in the background; ask until it is ready.</summary>
    private async Task<string> WaitForHashAsync(OfferKey key, string fileId, CancellationToken cancellationToken)
    {
        DateTimeOffset giveUpAt = timeProvider.GetUtcNow() + HashWait;
        while (true)
        {
            try
            {
                using HttpResponseMessage response = await client.SendAsync(
                    key.SenderId, b => new HttpRequestMessage(HttpMethod.Get, new Uri(b, $"offers/{key.OfferId}/files/{fileId}/hash")),
                    TimeSpan.FromSeconds(15), cancellationToken);
                if (response.StatusCode != HttpStatusCode.Accepted)
                {
                    return (await PeerClient.ReadAsync<FileHashResponse>(response, cancellationToken)).Sha256;
                }
            }
            catch (PeerUnreachableException) when (timeProvider.GetUtcNow() < giveUpAt)
            {
            }
            catch (PeerApiException ex)
            {
                throw new DownloadFailedException(ex.Code == ApiErrorCodes.SourceChanged ? L.T("File gốc đã bị thay đổi.") : L.T("Không lấy được checksum từ người gửi."), ex);
            }

            if (timeProvider.GetUtcNow() >= giveUpAt)
            {
                throw new DownloadFailedException(L.T("Không lấy được checksum từ người gửi."));
            }

            await Task.Delay(TimeSpan.FromSeconds(1), timeProvider, cancellationToken);
        }
    }

    private void AuditDeclined(OfferKey key) => audit.Write(AuditEvent.OfferDeclined, () => new JsonObject
    {
        ["offer"] = key.OfferId,
        ["from"] = audit.Peer(key.SenderId),
    });

    private async Task SendReceiptAsync(Item item, string status)
    {
        try
        {
            using HttpResponseMessage response = await client.SendAsync(
                item.Source,
                b => new HttpRequestMessage(HttpMethod.Post, new Uri(b, $"offers/{item.Key.OfferId}/receipts")) { Content = JsonContent.Create(new OfferReceipt(status)) },
                TimeSpan.FromSeconds(5),
                CancellationToken.None);
        }
        catch (PeerUnreachableException)
        {
            // Informational only.
        }
    }

    // ───────────── Helpers ─────────────

    private string DestinationRoot(DeviceId sender)
    {
        string root = settings.Current.DownloadDirectory;
        if (!settings.Current.CreateSenderSubfolders)
        {
            return root;
        }

        string name = trust.Get(sender)?.ShownName ?? sender.ShortForm;
        return RelativePath.TrySanitize(name.Replace('/', '-'), out string[]? segments, out _) ? Path.Combine(root, segments[0]) : root;
    }

    private static void EnsureFreeSpace(string root, long needed)
    {
        DriveInfo drive = DiskSpace.DriveOf(root);
        if (drive.AvailableFreeSpace < needed + FreeSpaceMargin)
        {
            throw new DownloadFailedException(L.F("Không đủ dung lượng trống trên ổ {0} (cần {1:N0} MB và chừa 1 GB).", drive.Name, needed / (1024 * 1024)));
        }
    }

    /// <summary>Joins sanitized segments and double-checks the result stays inside the download folder.</summary>
    private static string SafeCombine(string root, string[] segments)
    {
        string fullRoot = Path.GetFullPath(root);
        string path = Path.GetFullPath(Path.Combine([fullRoot, .. segments]));
        if (!path.StartsWith(Path.TrimEndingDirectorySeparator(fullRoot) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            throw new DownloadFailedException(L.T("Đường dẫn file không hợp lệ."));
        }

        return path;
    }

    /// <summary>Never overwrite: "app.zip" becomes "app (1).zip" when taken.</summary>
    private static string UniquePath(string path)
    {
        string dir = Path.GetDirectoryName(path)!;
        string stem = Path.GetFileNameWithoutExtension(path);
        string extension = Path.GetExtension(path);
        string candidate = path;
        for (int i = 1; File.Exists(candidate) || Directory.Exists(candidate); i++)
        {
            candidate = Path.Combine(dir, $"{stem} ({i}){extension}");
        }

        return candidate;
    }

    /// <summary>
    /// Letters, digits, '-' and '_' (ours are 32 hex digits): the id names the partial file next to the download, so a
    /// '' or ".." from the sender could put it outside the download folder.
    /// </summary>
    private static bool IsOfferId(string? id) =>
        id is { Length: >= 8 and <= 64 } && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    internal static bool IsValid(OfferManifest manifest) => TryValidate(manifest, out _);

    private static bool TryValidate(OfferManifest manifest, out List<FileItem> files)
    {
        files = [];
        if (!IsOfferId(manifest.OfferId)
            || manifest.Files is not { Count: <= OfferService.MaxEntries }
            || (manifest.Files.Count == 0 && string.IsNullOrWhiteSpace(manifest.Note))
            || manifest.Files.Count(f => !f.RelativePath.EndsWith('/')) > OfferService.MaxFiles
            || manifest.Note is { Length: > OfferService.MaxNoteLength })
        {
            return false;
        }

        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (OfferFileEntry entry in manifest.Files)
        {
            if (entry.FileId is not { Length: > 0 and <= 32 }
                || !ids.Add(entry.FileId)
                || entry.Size < 0
                || !RelativePath.TrySanitize(entry.RelativePath, out string[]? segments, out bool isDirectory)
                || (isDirectory && entry.Size != 0))
            {
                return false;
            }

            files.Add(new FileItem(entry.FileId, entry.RelativePath, segments, entry.Size, isDirectory, entry.ModifiedAt));
        }

        return true;
    }

    /// <summary>Where a file downloads to until it is whole.</summary>
    private static string PartialPathOf(OfferKey key, string root, FileItem file) => $"{SafeCombine(root, file.Segments)}.{key.OfferId[..8]}.skpart";

    private static long LengthOf(string path) => new FileInfo(path) is { Exists: true } file ? file.Length : 0;

    private void DeletePartialFiles(OfferKey key)
    {
        Item? item;
        lock (gate)
        {
            // One downloading right now deletes its own when it ends.
            if (!items.TryGetValue(key, out item) || item.Cancellation is not null)
            {
                return;
            }
        }

        DeletePartialFiles(item);
    }

    /// <summary>What came of the files not here in full, once they will not be gone on with.</summary>
    private void DeletePartialFiles(Item item)
    {
        string root = DestinationRoot(item.Key.SenderId);
        foreach (string partial in item.Files.Where(f => !f.IsDirectory && f.State != InboxFileState.Completed).Select(f => PartialPathOf(item.Key, root, f)))
        {
            if (File.Exists(partial))
            {
                TryDelete(partial);
            }
        }
    }

    /// <summary>At start: only what a download can still go on from stays.</summary>
    private void DeleteLeftoverPartialFiles()
    {
        string root = settings.Current.DownloadDirectory;
        if (!Directory.Exists(root))
        {
            return;
        }

        HashSet<string> kept;
        lock (gate)
        {
            kept = new HashSet<string>(
                items.Values.Where(i => i.State is InboxState.New or InboxState.Partial or InboxState.Failed && i.ExpiresAt > timeProvider.GetUtcNow())
                    .SelectMany(i => i.Files.Where(f => !f.IsDirectory && f.State is InboxFileState.Failed or InboxFileState.Downloading)
                        .Select(f => PartialPathOf(i.Key, DestinationRoot(i.Key.SenderId), f))),
                StringComparer.OrdinalIgnoreCase);
        }

        DateTime tooOld = timeProvider.GetUtcNow().UtcDateTime - PartialRetention;
        try
        {
            foreach (string partial in Directory.EnumerateFiles(Path.GetFullPath(root), "*.skpart", SearchOption.AllDirectories))
            {
                if (!kept.Contains(partial) || File.GetLastWriteTimeUtc(partial) < tooOld)
                {
                    TryDelete(partial);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not clean up partial downloads in {Root}", root);
        }
    }

    private void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not delete {Path}", path);
        }
    }

    private void ReportProgress(Item item)
    {
        DateTimeOffset now = timeProvider.GetUtcNow();
        lock (gate)
        {
            if (now - item.LastProgress < ProgressEvery)
            {
                return;
            }

            item.LastProgress = now;
        }

        Changed?.Invoke(this, item.Key);
    }

    private async Task SetFileResultAsync(Item item, FileItem file, InboxFileState state, string? finalPath, string? error, string? hash = null)
    {
        file.State = state;
        file.FinalPath = finalPath;
        file.Error = error;
        if (state == InboxFileState.Completed)
        {
            file.BytesReceived = file.Size;
            if (!file.IsDirectory)
            {
                usage.AddReceived(item.Key.SenderId, file.Size, 1);
            }
        }

        await using (SqliteConnection connection = await database.OpenAsync())
        {
            await connection.ExecuteAsync(
                "UPDATE InboxFiles SET State = @state, FinalPath = @finalPath, Error = @error, Sha256 = COALESCE(@hash, Sha256) WHERE SenderId = @sender AND OfferId = @offerId AND FileId = @fileId;",
                new { state = Name(state), finalPath, error, hash, sender = item.Key.SenderId.Value, offerId = item.Key.OfferId, fileId = file.FileId });
        }

        Changed?.Invoke(this, item.Key);
    }

    /// <summary>Remembers which files this download is for, to go on with them if the app goes meanwhile.</summary>
    private async Task SaveWantedAsync(OfferKey key, List<FileItem> wanted)
    {
        await using SqliteConnection connection = await database.OpenAsync();
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync();
        await connection.ExecuteAsync(
            "UPDATE InboxFiles SET State = 'available' WHERE SenderId = @sender AND OfferId = @offerId AND State = 'downloading';",
            new { sender = key.SenderId.Value, offerId = key.OfferId }, transaction);
        await connection.ExecuteAsync(
            "UPDATE InboxFiles SET State = 'downloading' WHERE SenderId = @sender AND OfferId = @offerId AND FileId = @FileId;",
            wanted.Select(f => new { sender = key.SenderId.Value, offerId = key.OfferId, f.FileId }), transaction);
        await transaction.CommitAsync();
    }

    private async Task SaveOfferStateAsync(OfferKey key, InboxState state)
    {
        await using (SqliteConnection connection = await database.OpenAsync())
        {
            await connection.ExecuteAsync(
                "UPDATE InboxOffers SET State = @state WHERE SenderId = @sender AND OfferId = @offerId;",
                new { state = Name(state), sender = key.SenderId.Value, offerId = key.OfferId });
        }

        Changed?.Invoke(this, key);
    }

    private async Task InsertAsync(Item item)
    {
        await using SqliteConnection connection = await database.OpenAsync();
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync();
        await connection.ExecuteAsync(
            """
            INSERT INTO InboxOffers (SenderId, OfferId, Note, TotalBytes, ReceivedAt, SentAt, ExpiresAt, State, ChatPicture, GroupId, ServerId)
            VALUES (@sender, @offerId, @note, @total, @receivedAt, @sentAt, @expiresAt, @state, @chatPicture, @groupId, @server);
            """,
            new
            {
                sender = item.Key.SenderId.Value, offerId = item.Key.OfferId, note = item.Note, total = item.TotalBytes,
                receivedAt = item.ReceivedAt.ToUnixTimeMilliseconds(), sentAt = item.SentAt.ToUnixTimeMilliseconds(), expiresAt = item.ExpiresAt.ToUnixTimeMilliseconds(),
                state = Name(item.State), chatPicture = item.ChatPicture, groupId = item.GroupId, server = item.Server?.Value,
            },
            transaction);
        await connection.ExecuteAsync(
            """
            INSERT INTO InboxFiles (SenderId, OfferId, FileId, RelativePath, Size, ModifiedAt, State, Sha256)
            VALUES (@sender, @offerId, @FileId, @RelativePath, @Size, @modifiedAt, 'available', @SignedSha256);
            """,
            item.Files.Select(f => new
            {
                sender = item.Key.SenderId.Value, offerId = item.Key.OfferId, f.FileId, f.RelativePath, f.Size,
                modifiedAt = f.ModifiedAt?.ToUnixTimeMilliseconds(), f.SignedSha256,
            }),
            transaction);
        await transaction.CommitAsync();
    }

    private static string Name<T>(T value)
        where T : struct, Enum => value.ToString().ToLowerInvariant();

    private sealed class Item(OfferKey key, string? note, DateTimeOffset receivedAt, DateTimeOffset sentAt, DateTimeOffset expiresAt)
    {
        public OfferKey Key { get; } = key;

        public string? Note { get; } = note;

        public DateTimeOffset ReceivedAt { get; } = receivedAt;

        public DateTimeOffset SentAt { get; } = sentAt;

        /// <summary>Taken back by the sender from the conversation.</summary>
        public bool Recalled { get; set; }

        /// <summary>Downloaded by itself to show in the conversation, not by the person's choice.</summary>
        public bool ChatPicture { get; set; }

        /// <summary>Sent through this group: its card shows in the group's conversation.</summary>
        public string? GroupId { get; init; }

        /// <summary>The group server that has the files; null when the sender itself does.</summary>
        public DeviceId? Server { get; init; }

        public DeviceId Source => Server ?? Key.SenderId;

        public DateTimeOffset ExpiresAt { get; } = expiresAt;

        public List<FileItem> Files { get; } = [];

        public InboxState State { get; set; }

        public string? Error { get; set; }

        public DateTimeOffset? ReconnectingUntil { get; set; }

        public DateTimeOffset LastProgress { get; set; }

        public CancellationTokenSource? Cancellation { get; set; }

        public long TotalBytes => Files.Sum(f => f.Size);

        public ReceivedOffer ToSnapshot() => new(
            Key.SenderId, Key.OfferId, Note, TotalBytes, ReceivedAt, ExpiresAt, State,
            Files.Sum(f => f.BytesReceived), ReconnectingUntil, Error,
            [.. Files.Select(f => new InboxFile(f.FileId, f.RelativePath, f.Size, f.IsDirectory, f.State, f.FinalPath, f.Error, f.PreviewPath))], SentAt, Recalled, GroupId, Server);
    }

    private sealed class FileItem(string fileId, string relativePath, string[] segments, long size, bool isDirectory, DateTimeOffset? modifiedAt)
    {
        public string FileId { get; } = fileId;

        public string RelativePath { get; } = relativePath;

        public string[] Segments { get; } = segments;

        public long Size { get; } = size;

        public bool IsDirectory { get; } = isDirectory;

        public DateTimeOffset? ModifiedAt { get; } = modifiedAt;

        public InboxFileState State { get; set; } = InboxFileState.Available;

        public string? FinalPath { get; set; }

        public string? Error { get; set; }

        public long BytesReceived { get; set; }

        /// <summary>From a group server: what its author signed that it hashes to.</summary>
        public string? SignedSha256 { get; set; }

        /// <summary>Its small copy, when it is a picture whose copy came.</summary>
        public string? PreviewPath { get; set; }
    }

    private sealed class SyncProgress(Action<DownloadProgress> report) : IProgress<DownloadProgress>
    {
        public void Report(DownloadProgress value) => report(value);
    }

    private sealed class InboxOfferRow
    {
        public string SenderId { get; init; } = "";

        public string OfferId { get; init; } = "";

        public string? Note { get; init; }

        public long TotalBytes { get; init; }

        public long ReceivedAt { get; init; }

        public long? SentAt { get; init; }

        public long ExpiresAt { get; init; }

        public string State { get; init; } = "";

        public long Recalled { get; init; }

        public long ChatPicture { get; init; }

        public string? GroupId { get; init; }

        public string? ServerId { get; init; }
    }

    private sealed class InboxFileRow
    {
        public string SenderId { get; init; } = "";

        public string OfferId { get; init; } = "";

        public string FileId { get; init; } = "";

        public string RelativePath { get; init; } = "";

        public long Size { get; init; }

        public long? ModifiedAt { get; init; }

        public string State { get; init; } = "";

        public string? FinalPath { get; init; }

        public string? Error { get; init; }

        public string? Sha256 { get; init; }
    }
}
