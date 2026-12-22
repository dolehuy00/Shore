using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Shore.Core.Identity;
using Shore.Engine.Api;
using Shore.Engine.Chat;
using Shore.Engine.Groups;
using Shore.Engine.Monitoring;
using Shore.Engine.Settings;
using Shore.Engine.Storage;

namespace Shore.Engine.Transfers;

/// <summary>
/// On a group server: files sent to a whole group, kept for its members to download (docs/23-group-server.md §5.4). The
/// author sends them up in parts, each from where the last one ended, then its signed list with their hashes; when what
/// is here matches, the list goes into the group's log and members download from here, each request checked against the
/// member list as it is then. They stay for the days, and within the size for each group, that IT allows.
/// </summary>
public sealed class GroupServerFiles : IDisposable
{
    /// <summary>One part of a file, well within what one request may carry (<see cref="MiniHttpServer.MaxBodyBytes"/>).</summary>
    public const int PartBytes = 2 * 1024 * 1024;

    /// <summary>Downloads at once, over all groups; more are told to try again in a moment.</summary>
    private const int MaxStreams = 128;

    /// <summary>A small copy of a picture bigger than this is not one.</summary>
    private const int MaxThumbnailBytes = 1 << 20;

    private const long FreeSpaceMargin = 1L << 30;

    /// <summary>How long an offer that is gone is remembered, to say so to whoever asks.</summary>
    private static readonly TimeSpan GoneKept = TimeSpan.FromDays(90);

    private readonly SqliteDatabase database;
    private readonly GroupStore groups;
    private readonly GroupServerLog log;
    private readonly SettingsService settings;
    private readonly AppPaths paths;
    private readonly AuditLog audit;
    private readonly TimeProvider timeProvider;
    private readonly ILogger<GroupServerFiles> logger;

    /// <summary>One change of an offer's state at a time.</summary>
    private readonly SemaphoreSlim gate = new(1);

    /// <summary>Files that are partly here. Not kept over a restart: such a file starts over, those that are whole do not.</summary>
    private readonly ConcurrentDictionary<(string OfferId, string FileId), Upload> uploads = new();

    /// <summary>Offers with a file taken up from disk after a restart.</summary>
    private readonly ConcurrentDictionary<string, byte> resumed = new();
    private int streams;

    public GroupServerFiles(
        SqliteDatabase database, GroupStore groups, GroupServerLog log, SettingsService settings, AppPaths paths, AuditLog audit,
        TimeProvider timeProvider, ILogger<GroupServerFiles> logger)
    {
        this.database = database;
        this.groups = groups;
        this.log = log;
        this.settings = settings;
        this.paths = paths;
        this.audit = audit;
        this.timeProvider = timeProvider;
        this.logger = logger;
        groups.GroupChanged += (_, change) =>
        {
            // Closed: its rows went with it.
            if (change is { After: null, Before: { Role: GroupRole.Host, IsOnServer: true } closed })
            {
                DeleteDirectory(Path.Combine(paths.GroupFilesDirectory, closed.Id));
            }
        };
    }

    public void Dispose() => gate.Dispose();

    /// <summary>We are the group server of this group.</summary>
    internal bool IsServerOf(string? groupId) => groupId is not null && groups.Get(groupId) is { Role: GroupRole.Host, IsOnServer: true };

    // ───────────── From the author ─────────────

    /// <summary>A member offers files to the whole group, or offers them again to go on: what is here of them.</summary>
    internal async Task<PeerResponse> HandleOfferAsync(DeviceId author, OfferManifest manifest)
    {
        string groupId = manifest.GroupId!;
        if (!groups.IsMember(groupId, author))
        {
            return PeerResponse.Problem(HttpStatusCode.Forbidden, ApiErrorCodes.NotMember);
        }

        // As the author's app makes them, and as a recall takes them. An encrypted group's never come readable.
        if (groups.Get(groupId) is { Encrypted: true } || !Guid.TryParseExact(manifest.OfferId, "N", out _) || !InboxService.IsValid(manifest))
        {
            return Invalid();
        }

        await gate.WaitAsync();
        try
        {
            await using SqliteConnection connection = await database.OpenAsync();
            if (await FindAsync(connection, manifest.OfferId) is not { } offer)
            {
                return await AddAsync(connection, author, manifest) is { } refusal
                    ? PeerResponse.Problem(HttpStatusCode.InsufficientStorage, refusal)
                    : PeerResponse.Json(new GroupUploadState(false));
            }

            if (offer.GroupId != groupId || offer.AuthorId != author.Value)
            {
                return Invalid();
            }

            switch (offer.State)
            {
                case OfferRow.Gone:
                    return Closed();
                case OfferRow.Kept:
                    // Members may not have been told, if we stopped right then.
                    await log.AddOfferAsync(groupId, author, offer.List);
                    return PeerResponse.Json(new GroupUploadState(true, offer.Expires));
                default:
                    var received = (await connection.QueryAsync<(string FileId, long Size)>(
                        "SELECT FileId, Size FROM ServerOfferFiles WHERE OfferId = @OfferId AND Sha256 IS NOT NULL;", new { offer.OfferId }))
                        .ToDictionary(f => f.FileId, f => f.Size);
                    foreach (var (key, upload) in uploads.Where(u => u.Key.OfferId == offer.OfferId && u.Value.Opened))
                    {
                        received.TryAdd(key.FileId, upload.Length);
                    }

                    // From before we restarted; not begun is left out.
                    string folder = FolderOf(groupId, offer.OfferId);
                    foreach (FileRow file in await FilesAsync(connection, offer.OfferId))
                    {
                        if (File.Exists(Path.Combine(folder, $"{file.Place}")))
                        {
                            received.TryAdd(file.FileId, LengthToGoOnFrom(Path.Combine(folder, $"{file.Place}"), file.Size));
                        }
                    }

                    return PeerResponse.Json(new GroupUploadState(false, Received: received));
            }
        }
        finally
        {
            gate.Release();
        }
    }

    /// <returns>Why it cannot be taken; null when it can, and its files may come.</returns>
    private async Task<string?> AddAsync(SqliteConnection connection, DeviceId author, OfferManifest manifest)
    {
        DateTimeOffset now = timeProvider.GetUtcNow();
        long total = manifest.Files.Sum(f => f.Size);
        long here = await connection.ExecuteScalarAsync<long>(
            "SELECT COALESCE(SUM(TotalBytes), 0) FROM ServerOffers WHERE GroupId = @GroupId AND State <> 'gone' AND ExpiresAt > @now;",
            new { manifest.GroupId, now = now.ToUnixTimeMilliseconds() });
        if (total > settings.Current.GroupServerFileQuotaBytes - here)
        {
            logger.LogWarning("Group {Group} is at its file quota: {Here} bytes here, {Bytes} more refused", manifest.GroupId, here, total);
            return ApiErrorCodes.QuotaExceeded;
        }

        string folder = FolderOf(manifest.GroupId!, manifest.OfferId);
        Directory.CreateDirectory(paths.GroupFilesDirectory);
        if (DiskSpace.DriveOf(folder).AvailableFreeSpace < total + FreeSpaceMargin)
        {
            logger.LogWarning("No room for {Bytes} bytes of files to group {Group}", total, manifest.GroupId);
            return ApiErrorCodes.ServerFull;
        }

        await using (SqliteTransaction transaction = connection.BeginTransaction())
        {
            await connection.ExecuteAsync(
                """
                INSERT INTO ServerOffers (OfferId, GroupId, AuthorId, TotalBytes, State, CreatedAt, ExpiresAt)
                VALUES (@OfferId, @GroupId, @author, @total, 'uploading', @now, @expires);
                """,
                new
                {
                    manifest.OfferId, manifest.GroupId, author = author.Value, total, now = now.ToUnixTimeMilliseconds(),
                    // An upload never finished goes as files do.
                    expires = Expiry(now).ToUnixTimeMilliseconds(),
                },
                transaction);
            await connection.ExecuteAsync(
                "INSERT INTO ServerOfferFiles (OfferId, FileId, Place, RelativePath, Size) VALUES (@OfferId, @FileId, @place, @RelativePath, @Size);",
                manifest.Files.Select((f, place) => (f, place)).Where(x => !x.f.RelativePath.EndsWith('/'))
                    .Select(x => new { manifest.OfferId, x.f.FileId, x.place, x.f.RelativePath, x.f.Size }),
                transaction);
            await transaction.CommitAsync();
        }

        Directory.CreateDirectory(folder);
        logger.LogInformation("Files {Offer} of {Author} to group {Group}: {Bytes} bytes to come", manifest.OfferId, author, manifest.GroupId, total);
        return null;
    }

    /// <summary>The bytes of a file from <paramref name="at"/>, when that is where it ended; either way, where it ends now.</summary>
    internal async Task<PeerResponse> HandlePartAsync(DeviceId author, string offerId, string fileId, long at, Stream body, CancellationToken cancellationToken)
    {
        FileRow? file;
        await using (SqliteConnection connection = await database.OpenAsync(cancellationToken))
        {
            file = await FindFileAsync(connection, offerId, fileId);
        }

        if (Refusal(file, author, OfferRow.Uploading) is { } refusal)
        {
            return refusal;
        }

        if (file!.Sha256 is not null)
        {
            return PeerResponse.Json(new GroupUploadPart(file.Size));
        }

        Upload upload = uploads.GetOrAdd((offerId, fileId), _ => new Upload());
        byte[] buffer = ArrayPool<byte>.Shared.Rent(PartBytes);
        await upload.Gate.WaitAsync(cancellationToken);
        try
        {
            if (upload.Closed)
            {
                return Closed();
            }

            string path = Path.Combine(FolderOf(file.GroupId, offerId), $"{file.Place}");
            if (!upload.Opened)
            {
                // Not cancelled with the call: of a large file it may take longer, and the author's next try finds it done.
                await OpenAsync(upload, offerId, path, file.Size);
            }

            if (at != upload.Length || upload.Done)
            {
                return PeerResponse.Json(new GroupUploadPart(upload.Length));
            }

            int count = await body.ReadAtLeastAsync(buffer.AsMemory(0, PartBytes), PartBytes, throwOnEndOfStream: false, cancellationToken);
            if (count > file.Size - at || await body.ReadAsync(new byte[1], cancellationToken) > 0)
            {
                return Invalid();
            }

            try
            {
                await using var target = new FileStream(
                    path, at == 0 ? FileMode.Create : FileMode.Open, FileAccess.Write, FileShare.Read | FileShare.Delete);
                target.Position = at;
                await target.WriteAsync(buffer.AsMemory(0, count), cancellationToken);
            }
            catch (IOException ex)
            {
                logger.LogError(ex, "Could not keep a file of {Offer}", offerId);
                return PeerResponse.Problem(HttpStatusCode.InsufficientStorage, ApiErrorCodes.ServerFull);
            }

            upload.Hash.AppendData(buffer, 0, count);
            upload.Length += count;
            if (upload.Length == file.Size)
            {
                await using SqliteConnection connection = await database.OpenAsync(CancellationToken.None);
                await connection.ExecuteAsync(
                    "UPDATE ServerOfferFiles SET Sha256 = @hash WHERE OfferId = @offerId AND FileId = @fileId;",
                    new { offerId, fileId, hash = Convert.ToHexStringLower(upload.Hash.GetHashAndReset()) });
                upload.Done = true;
                uploads.TryRemove((offerId, fileId), out _);
            }

            return PeerResponse.Json(new GroupUploadPart(upload.Length));
        }
        finally
        {
            upload.Gate.Release();
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>Takes up a file partly here from before we restarted: its hash goes on from the bytes on disk.</summary>
    private async Task OpenAsync(Upload upload, string offerId, string path, long size)
    {
        long length = File.Exists(path) ? LengthToGoOnFrom(path, size) : 0;
        if (length > 0)
        {
            resumed.TryAdd(offerId, 0);
            byte[] buffer = ArrayPool<byte>.Shared.Rent(PartBytes);
            try
            {
                await using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 0, useAsync: true);
                for (long at = 0; at < length; at += PartBytes)
                {
                    await source.ReadExactlyAsync(buffer.AsMemory(0, PartBytes));
                    upload.Hash.AppendData(buffer, 0, PartBytes);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(ex, "Could not go on with a file of {Offer}, starting it over", offerId);
                upload.Hash.GetHashAndReset();
                length = 0;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        upload.Length = length;
        upload.Opened = true;
    }

    /// <summary>The whole parts here of a file; never all of it, as its last part is what finishes it.</summary>
    private static long LengthToGoOnFrom(string path, long size) =>
        Math.Max(0, Math.Min(new FileInfo(path).Length, size - 1)) / PartBytes * PartBytes;

    /// <summary>The small copy of a picture, made by the author's app: a server decodes nothing.</summary>
    internal async Task<PeerResponse> HandleThumbnailAsync(DeviceId author, string offerId, string fileId, Stream body, CancellationToken cancellationToken)
    {
        await using SqliteConnection connection = await database.OpenAsync(cancellationToken);
        FileRow? file = await FindFileAsync(connection, offerId, fileId);
        if (Refusal(file, author, OfferRow.Uploading) is { } refusal)
        {
            return refusal;
        }

        byte[] jpeg = new byte[MaxThumbnailBytes + 1];
        int count = await body.ReadAtLeastAsync(jpeg, jpeg.Length, throwOnEndOfStream: false, cancellationToken);
        if (count is 0 or > MaxThumbnailBytes)
        {
            return Invalid();
        }

        await File.WriteAllBytesAsync(Path.Combine(FolderOf(file!.GroupId, offerId), $"{file.Place}.jpg"), jpeg.AsMemory(0, count), cancellationToken);
        return PeerResponse.Empty(HttpStatusCode.NoContent);
    }

    /// <summary>The author's signed list, after the last file: when it is of what is here, members are told.</summary>
    internal async Task<PeerResponse> HandleSignedAsync(DeviceId author, string offerId, GroupOfferBody list)
    {
        await gate.WaitAsync();
        try
        {
            await using SqliteConnection connection = await database.OpenAsync();
            OfferRow? offer = await FindAsync(connection, offerId);
            if (offer is null || offer.AuthorId != author.Value || !groups.IsMember(offer.GroupId, author))
            {
                return NotFound();
            }

            if (offer.State == OfferRow.Kept)
            {
                return PeerResponse.Json(new GroupUploadState(true, offer.Expires));
            }

            if (offer.State == OfferRow.Gone)
            {
                return Closed();
            }

            var here = (await FilesAsync(connection, offerId)).ToDictionary(f => f.FileId);
            List<GroupOfferFile> listed = [.. (list.Files ?? []).Where(f => f is { RelativePath: { } path } && !path.EndsWith('/'))];
            if (list.OfferId != offerId || !GroupChatSignature.VerifyOffer(offer.GroupId, author, list) || !InboxService.IsValid(list.ToManifest(offer.GroupId))
                || listed.Count != here.Count
                || !listed.TrueForAll(f => here.TryGetValue(f.FileId, out FileRow? file) && file.RelativePath == f.RelativePath && file.Size == f.Size))
            {
                return Invalid();
            }

            if (here.Values.Any(f => f.Sha256 is null))
            {
                // Not all here, whatever the author thinks: it asks again what is missing.
                return PeerResponse.Problem(HttpStatusCode.Conflict, ApiErrorCodes.Busy);
            }

            if (!listed.TrueForAll(f => f.Sha256 == here[f.FileId].Sha256))
            {
                if (resumed.TryRemove(offerId, out _))
                {
                    // Taken up from disk after the computer went down, which may have lost the last of it: once more, from the start.
                    logger.LogWarning("Files {Offer} of {Author} were damaged on disk, starting them over", offerId, author);
                    DeleteDirectory(FolderOf(offer.GroupId, offerId));
                    Directory.CreateDirectory(FolderOf(offer.GroupId, offerId));
                    await connection.ExecuteAsync("UPDATE ServerOfferFiles SET Sha256 = NULL WHERE OfferId = @offerId;", new { offerId });
                    return PeerResponse.Problem(HttpStatusCode.Conflict, ApiErrorCodes.Busy);
                }

                logger.LogWarning("Files {Offer} of {Author} did not arrive as they were sent", offerId, author);
                await DropAsync(connection, offer);
                return PeerResponse.Problem(HttpStatusCode.Conflict, ApiErrorCodes.HashMismatch);
            }

            DateTimeOffset expires = Expiry(timeProvider.GetUtcNow());
            offer.Body = JsonSerializer.Serialize(list with { ExpiresAt = expires }, PeerJson.Options);
            await connection.ExecuteAsync(
                "UPDATE ServerOffers SET State = 'kept', ExpiresAt = @expires, Body = @Body WHERE OfferId = @offerId;",
                new { offerId, expires = expires.ToUnixTimeMilliseconds(), offer.Body });
            logger.LogInformation("Files {Offer} of {Author} are here for group {Group} until {Expires}", offerId, author, offer.GroupId, expires);
            foreach (GroupOfferFile file in listed)
            {
                Audit(AuditEvent.FileReceived, offer.GroupId, offerId, file.RelativePath, file.Size, file.Sha256!, "from", author);
            }

            await log.AddOfferAsync(offer.GroupId, author, offer.List);
            return PeerResponse.Json(new GroupUploadState(true, expires));
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>"Ngừng chia sẻ": the files go now.</summary>
    internal Task WithdrawAsync(DeviceId author, string offerId) => RemoveAsync(author, offerId, recall: null);

    /// <summary>"Thu hồi" on the card in the conversation: the files go, and members' cards become a note.</summary>
    /// <returns>False when it is not signed by its author.</returns>
    internal async Task<bool> RecallAsync(string groupId, DeviceId author, GroupChatRecall recall)
    {
        if (!recall.IsOfferRecallOf(groupId, author))
        {
            return false;
        }

        await RemoveAsync(author, recall.Id, recall, groupId);
        return true;
    }

    private async Task RemoveAsync(DeviceId author, string offerId, GroupChatRecall? recall, string? groupId = null)
    {
        await gate.WaitAsync();
        try
        {
            await using SqliteConnection connection = await database.OpenAsync();
            if (await FindAsync(connection, offerId) is not { } offer || offer.AuthorId != author.Value || (groupId is not null && offer.GroupId != groupId))
            {
                return;
            }

            if (offer.State != OfferRow.Gone)
            {
                await DropAsync(connection, offer);
                logger.LogInformation("Files {Offer} removed by {Author}", offerId, author);
            }

            await log.RemoveOfferAsync(offer.GroupId, author, offerId, recall);
        }
        finally
        {
            gate.Release();
        }
    }

    // ───────────── To members ─────────────

    /// <returns>Null when this is not one of the offers here.</returns>
    internal async Task<PeerResponse?> ServeFileAsync(DeviceId caller, string offerId, string fileId)
    {
        if (await FindForAsync(offerId, fileId) is not { } file)
        {
            return null;
        }

        if (Refusal(file, caller, OfferRow.Kept) is { } refusal)
        {
            return refusal;
        }

        if (Interlocked.Increment(ref streams) > MaxStreams)
        {
            Interlocked.Decrement(ref streams);
            return Busy();
        }

        try
        {
            var stream = new FileStream(
                Path.Combine(FolderOf(file.GroupId, offerId), $"{file.Place}"), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 1024 * 1024,
                FileOptions.SequentialScan | FileOptions.Asynchronous);
            return PeerResponse.File(
                new CountingStream(
                    stream, file.Size,
                    _ =>
                    {
                        // Asked again at each read: whoever is removed gets nothing more, however large the file.
                        if (!groups.IsMember(file.GroupId, caller))
                        {
                            logger.LogInformation("Stopped sending a file of {Offer}: {Caller} is no longer in group {Group}", offerId, caller, file.GroupId);
                            throw new OperationCanceledException("No longer a member.");
                        }
                    },
                    () => Audit(AuditEvent.FileSent, file.GroupId, offerId, file.RelativePath, file.Size, file.Sha256!, "to", caller),
                    () => Interlocked.Decrement(ref streams)),
                "application/octet-stream", eTag: $"\"{file.Sha256}\"");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Interlocked.Decrement(ref streams);
            logger.LogError(ex, "A file of {Offer} cannot be read", offerId);
            return ex is FileNotFoundException or DirectoryNotFoundException ? NotFound() : Busy();
        }
    }

    /// <returns>Null when this is not one of the offers here.</returns>
    internal async Task<PeerResponse?> ServeThumbnailAsync(DeviceId caller, string offerId, string fileId)
    {
        if (await FindForAsync(offerId, fileId) is not { } file)
        {
            return null;
        }

        if (Refusal(file, caller, OfferRow.Kept) is { } refusal)
        {
            return refusal;
        }

        string path = Path.Combine(FolderOf(file.GroupId, offerId), $"{file.Place}.jpg");
        return File.Exists(path) ? PeerResponse.File(new MemoryStream(await File.ReadAllBytesAsync(path), writable: false), "image/jpeg") : NotFound();
    }

    /// <summary>A member says how its download went: its author hears of one that has them all.</summary>
    /// <returns>Null when this is not one of the offers here.</returns>
    internal async Task<PeerResponse?> HandleReceiptAsync(DeviceId caller, string offerId, OfferReceipt receipt)
    {
        OfferRow? offer;
        await using (SqliteConnection connection = await database.OpenAsync())
        {
            offer = await FindAsync(connection, offerId);
        }

        if (offer is null)
        {
            return null;
        }

        if (!groups.IsMember(offer.GroupId, caller))
        {
            return PeerResponse.Problem(HttpStatusCode.Forbidden, ApiErrorCodes.NotTrusted);
        }

        if (receipt.Status == ReceiptStatus.Completed && offer.AuthorId != caller.Value)
        {
            await log.TakenAsync(offer.GroupId, DeviceId.Parse(offer.AuthorId), caller, offerId);
        }

        return PeerResponse.Empty(HttpStatusCode.NoContent);
    }

    // ───────────── Housekeeping ─────────────

    /// <summary>Deletes files whose time is over, uploads never finished, and folders nothing here is about any more.</summary>
    public async Task ExpireAsync()
    {
        await gate.WaitAsync();
        try
        {
            // Listed first: a folder that comes meanwhile has its row by then.
            List<string> folders = Directory.Exists(paths.GroupFilesDirectory)
                ? [.. Directory.EnumerateDirectories(paths.GroupFilesDirectory).SelectMany(Directory.EnumerateDirectories)]
                : [];
            DateTimeOffset now = timeProvider.GetUtcNow();
            await using SqliteConnection connection = await database.OpenAsync();
            foreach (OfferRow offer in (await connection.QueryAsync<OfferRow>(
                $"{OfferRow.Select} WHERE State <> 'gone' AND ExpiresAt <= @now;", new { now = now.ToUnixTimeMilliseconds() })).ToList())
            {
                await DropAsync(connection, offer);
                logger.LogInformation("Files {Offer} of group {Group} expired", offer.OfferId, offer.GroupId);
            }

            await connection.ExecuteAsync(
                "DELETE FROM ServerOffers WHERE State = 'gone' AND CreatedAt < @before;", new { before = (now - GoneKept).ToUnixTimeMilliseconds() });
            HashSet<string> kept = [.. (await connection.QueryAsync<(string GroupId, string OfferId)>("SELECT GroupId, OfferId FROM ServerOffers WHERE State <> 'gone';"))
                .Select(o => FolderOf(o.GroupId, o.OfferId))];
            foreach (string folder in folders.Where(f => !kept.Contains(f)))
            {
                DeleteDirectory(folder);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>The files go; that they were here stays.</summary>
    private async Task DropAsync(SqliteConnection connection, OfferRow offer)
    {
        await connection.ExecuteAsync(
            """
            UPDATE ServerOffers SET State = 'gone', Body = NULL WHERE OfferId = @OfferId;
            UPDATE ServerOfferFiles SET Sha256 = NULL WHERE OfferId = @OfferId;
            """,
            new { offer.OfferId });
        foreach (var key in uploads.Keys.Where(k => k.OfferId == offer.OfferId))
        {
            if (uploads.TryRemove(key, out Upload? upload))
            {
                await upload.Gate.WaitAsync();
                upload.Closed = true;
                upload.Gate.Release();
            }
        }

        DeleteDirectory(FolderOf(offer.GroupId, offer.OfferId));
    }

    private void DeleteDirectory(string folder)
    {
        try
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Tried again within the hour.
            logger.LogWarning(ex, "Could not delete {Folder}", folder);
        }
    }

    // ───────────── Helpers ─────────────

    /// <summary>What <paramref name="caller"/> may not have of a file: not a member now, or it is not in the state it is asked for in.</summary>
    private PeerResponse? Refusal(FileRow? file, DeviceId caller, string state) =>
        file is null ? NotFound()
        : !groups.IsMember(file.GroupId, caller) ? PeerResponse.Problem(HttpStatusCode.Forbidden, ApiErrorCodes.NotTrusted)
        : state == OfferRow.Uploading && file.AuthorId != caller.Value ? NotFound()
        : file.State == OfferRow.Gone || (state == OfferRow.Kept && file.ExpiresAt <= timeProvider.GetUtcNow().ToUnixTimeMilliseconds()) ? Closed()
        : file.State == state ? null
        : NotFound();

    private static PeerResponse Invalid() => PeerResponse.Problem(HttpStatusCode.BadRequest, ApiErrorCodes.InvalidRequest);

    private static PeerResponse NotFound() => PeerResponse.Problem(HttpStatusCode.NotFound, ApiErrorCodes.NotFound);

    private static PeerResponse Closed() => PeerResponse.Problem(HttpStatusCode.Gone, ApiErrorCodes.OfferClosed);

    private static PeerResponse Busy() => PeerResponse.Problem(HttpStatusCode.ServiceUnavailable, ApiErrorCodes.Busy);

    private DateTimeOffset Expiry(DateTimeOffset now) => now + TimeSpan.FromDays(settings.Current.GroupServerFileDays);

    /// <summary>Both ids are 32 hex digits, checked where they came in.</summary>
    private string FolderOf(string groupId, string offerId) => Path.Combine(paths.GroupFilesDirectory, groupId, offerId);

    private void Audit(AuditEvent what, string groupId, string offerId, string path, long size, string sha256, string side, DeviceId peer) =>
        audit.Write(what, () => new JsonObject
        {
            ["offer"] = offerId,
            ["group"] = audit.GroupInfo(groupId),
            [side] = audit.Peer(peer),
            ["file"] = path,
            ["size"] = size,
            ["sha256"] = sha256,
        });

    private static Task<OfferRow?> FindAsync(SqliteConnection connection, string offerId) =>
        connection.QueryFirstOrDefaultAsync<OfferRow>($"{OfferRow.Select} WHERE OfferId = @offerId;", new { offerId });

    private static Task<IEnumerable<FileRow>> FilesAsync(SqliteConnection connection, string offerId) => connection.QueryAsync<FileRow>(
        "SELECT FileId, Place, RelativePath, Size, Sha256 FROM ServerOfferFiles WHERE OfferId = @offerId;", new { offerId });

    private async Task<FileRow?> FindForAsync(string offerId, string fileId)
    {
        await using SqliteConnection connection = await database.OpenAsync();
        return await FindFileAsync(connection, offerId, fileId);
    }

    private static Task<FileRow?> FindFileAsync(SqliteConnection connection, string offerId, string fileId) =>
        connection.QueryFirstOrDefaultAsync<FileRow>(
            """
            SELECT o.GroupId, o.AuthorId, o.State, o.ExpiresAt, f.FileId, f.Place, f.RelativePath, f.Size, f.Sha256
            FROM ServerOfferFiles f JOIN ServerOffers o ON o.OfferId = f.OfferId WHERE f.OfferId = @offerId AND f.FileId = @fileId;
            """,
            new { offerId, fileId });

    /// <summary>A file partly here.</summary>
    private sealed class Upload
    {
        public SemaphoreSlim Gate { get; } = new(1);

        public IncrementalHash Hash { get; } = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        public long Length { get; set; }

        /// <summary>What was on disk of it is counted in.</summary>
        public bool Opened { get; set; }

        /// <summary>All of it is here, for a part that waited while the last one came.</summary>
        public bool Done { get; set; }

        /// <summary>The offer is gone.</summary>
        public bool Closed { get; set; }
    }

    private sealed class OfferRow
    {
        public const string Uploading = "uploading";
        public const string Kept = "kept";
        public const string Gone = "gone";
        public const string Select = "SELECT OfferId, GroupId, AuthorId, State, ExpiresAt, Body FROM ServerOffers";

        public string OfferId { get; init; } = "";

        public string GroupId { get; init; } = "";

        public string AuthorId { get; init; } = "";

        public string State { get; init; } = "";

        public long ExpiresAt { get; init; }

        public string? Body { get; set; }

        public DateTimeOffset Expires => DateTimeOffset.FromUnixTimeMilliseconds(ExpiresAt);

        public GroupOfferBody List => JsonSerializer.Deserialize<GroupOfferBody>(Body!, PeerJson.Options)!;
    }

    private sealed class FileRow
    {
        public string GroupId { get; init; } = "";

        public string AuthorId { get; init; } = "";

        public string State { get; init; } = "";

        public long ExpiresAt { get; init; }

        public string FileId { get; init; } = "";

        public long Place { get; init; }

        public string RelativePath { get; init; } = "";

        public long Size { get; init; }

        public string? Sha256 { get; init; }
    }
}

internal static class GroupOfferBodies
{
    public static OfferManifest ToManifest(this GroupOfferBody offer, string groupId) => new(
        offer.OfferId, offer.CreatedAt, offer.ExpiresAt ?? DateTimeOffset.MaxValue, offer.Note, offer.Files.Sum(f => f.Size),
        [.. offer.Files.Select(f => new OfferFileEntry(f.FileId, f.RelativePath, f.Size, f.ModifiedAt))], groupId);

    /// <summary>"Thu hồi" of files that went through a group server: stands on its own, as members may never have had them.</summary>
    public static bool IsOfferRecallOf(this GroupChatRecall recall, string groupId, DeviceId author) =>
        recall is { Id: not null, Sig: not null, Key: not null, SentAt: { } sentAt }
        && GroupChatSignature.VerifyRecall(recall.Key, recall.Sig, groupId, recall.Id, author, sentAt.ToUnixTimeMilliseconds());
}
