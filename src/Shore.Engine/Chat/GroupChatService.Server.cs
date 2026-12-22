using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Dapper;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Shore.Core.Identity;
using Shore.Engine.Api;
using Shore.Engine.Groups;
using Shore.Engine.Transfers;

namespace Shore.Engine.Chat;

/// <summary>Messages of one author that the group server did not give us (docs/23-group-server.md §5.3).</summary>
public sealed record GroupMissing(DeviceId Author, int Count);

/// <summary>
/// Groups on a group server (docs/23-group-server.md §5.3). A member sends what it writes to the server only, and takes
/// everyone's from the server's log, told by its long poll of the group that there is something new. Each message has its
/// author's own number, given when it is first sent and signed with it, so members notice one the server leaves out.
/// </summary>
public sealed partial class GroupChatService
{
    /// <summary>A number skipped is worth saying only after this: a message taken back on its way fills it a moment later.</summary>
    public static readonly TimeSpan MissingGrace = TimeSpan.FromMinutes(1);

    /// <summary>Numbers noted as skipped at once: an author's number could be anything.</summary>
    private const int MaxMissing = 1000;

    private static readonly TimeSpan PurgeEvery = TimeSpan.FromHours(1);

    /// <summary>Numbering our messages against changing them: what is signed is what is sent.</summary>
    private readonly SemaphoreSlim numbering = new(1);

    /// <summary>One look at a server's log at a time.</summary>
    private readonly SemaphoreSlim fetching = new(1);

    /// <summary>We are the group server of this group.</summary>
    private bool IsServerOf(string groupId) => groups.Get(groupId) is { Role: GroupRole.Host, IsOnServer: true };

    /// <summary>We are a member of a group on a group server: messages come from there, not from other members.</summary>
    private bool IsOnServer(string groupId) => groups.Get(groupId) is { Role: not GroupRole.Host, IsOnServer: true };

    // ───────────── On the group server ─────────────

    /// <summary>A checked message, edit, recall or reaction of <paramref name="caller"/> for the log.</summary>
    private static PeerResponse Answer(GroupLogResult result) => result switch
    {
        GroupLogResult.Done => PeerResponse.Empty(HttpStatusCode.NoContent),
        GroupLogResult.NumberTaken => PeerResponse.Problem(HttpStatusCode.Conflict, ApiErrorCodes.NumberTaken),
        _ => PeerResponse.Problem(HttpStatusCode.BadRequest, ApiErrorCodes.InvalidRequest),
    };

    private async Task<PeerResponse> TakeRecallsAsync(DeviceId caller, string groupId, IReadOnlyList<GroupChatRecall> recalls)
    {
        GroupLogResult worst = GroupLogResult.Done;
        foreach (GroupChatRecall recall in recalls)
        {
            GroupLogResult result = await log.RecallAsync(groupId, caller, recall);
            worst = result == GroupLogResult.Done ? worst : result;
        }

        return Answer(worst);
    }

    internal async Task<PeerResponse> HandleReadAsync(DeviceId caller, string groupId, GroupReadBody body)
    {
        if (!IsServerOf(groupId))
        {
            return PeerResponse.Problem(HttpStatusCode.NotFound, ApiErrorCodes.NotFound);
        }

        if (Refusal(caller, groupId) is { } refusal)
        {
            return refusal;
        }

        await log.ReadAsync(groupId, caller, body.Seq);
        return PeerResponse.Empty(HttpStatusCode.NoContent);
    }

    internal async Task<PeerResponse> HandleFeedAsync(DeviceId caller, string groupId, long after)
    {
        if (!IsServerOf(groupId) || groups.Get(groupId) is not { } group)
        {
            return PeerResponse.Problem(HttpStatusCode.NotFound, ApiErrorCodes.NotFound);
        }

        return Refusal(caller, groupId) ?? PeerResponse.Json(await log.GetAsync(group, caller, Math.Max(0, after)));
    }

    // ───────────── On a member: sending ─────────────

    /// <summary>
    /// Gives our message its number and signs it so, right before it first goes to the server: one that is never sent
    /// leaves no number out. The row as it is then, with the words it has by now.
    /// </summary>
    private async Task<DeliveryRow?> NumberAsync(DeliveryRow row, byte[]? audio, CancellationToken cancellationToken)
    {
        await numbering.WaitAsync(cancellationToken);
        try
        {
            await using SqliteConnection connection = await database.OpenAsync(cancellationToken);
            // Changed, taken back or deleted since it was picked.
            if ((await connection.QueryAsync<DeliveryRow>(
                    $"{DeliveryRow.Select} WHERE d.GroupId = @GroupId AND d.Id = @Id AND d.State = 'pending' AND m.Kind <> 'recalled';",
                    new { row.GroupId, row.Id })).ToList() is not [var now])
            {
                return null;
            }

            if (now.Number > 0)
            {
                return now;
            }

            await using SqliteTransaction transaction = connection.BeginTransaction();
            long number = 1 + await connection.ExecuteScalarAsync<long>(
                "SELECT LastNumber FROM ChatGroups WHERE GroupId = @GroupId;", new { row.GroupId }, transaction);
            GroupChatContent content = now.Content(audio) with { Number = number };
            using ECDsa key = engine.Identity.Certificate.GetECDsaPrivateKey()!;
            byte[] sig = GroupChatSignature.SignMessage(key, content);
            byte[]? editSig = now.EditSig is null ? null : GroupChatSignature.SignEdit(key, content, now.EditedAt ?? 0);
            await connection.ExecuteAsync(
                """
                UPDATE ChatGroups SET LastNumber = @number WHERE GroupId = @GroupId;
                UPDATE ChatGroupMessages SET Number = @number, Sig = @sig, EditSig = @editSig WHERE GroupId = @GroupId AND Id = @Id;
                """,
                new { number, sig, editSig, row.GroupId, row.Id },
                transaction);
            await transaction.CommitAsync(cancellationToken);
            return (await connection.QueryAsync<DeliveryRow>(
                $"{DeliveryRow.Select} WHERE d.GroupId = @GroupId AND d.Id = @Id AND d.State = 'pending';", new { row.GroupId, row.Id })).FirstOrDefault();
        }
        finally
        {
            numbering.Release();
        }
    }

    /// <summary>The server has our newest numbers already, from before this device was put back to an earlier copy: go on after them.</summary>
    private async Task RenumberAsync(DeviceId server, string groupId, CancellationToken cancellationToken)
    {
        await FetchAsync(server, groupId, cancellationToken);
        await numbering.WaitAsync(cancellationToken);
        try
        {
            await WriteAsync(
                """
                UPDATE ChatGroupMessages SET Number = 0
                WHERE GroupId = @groupId AND Outgoing = 1 AND Number > 0 AND ServerSeq = 0
                  AND EXISTS (SELECT 1 FROM ChatGroupDeliveries d WHERE d.GroupId = @groupId AND d.Id = ChatGroupMessages.Id AND d.State = 'pending');
                """,
                new { groupId },
                cancellationToken);
        }
        finally
        {
            numbering.Release();
        }
    }

    /// <summary>
    /// What became of our message at the server: there, it is on its way to every member; refused, it failed for all of
    /// them, and its number goes to the next one.
    /// </summary>
    private async Task SetTakenAsync(string groupId, string id, bool taken, long seq = 0)
    {
        bool counted;
        await using (SqliteConnection connection = await database.OpenAsync())
        {
            counted = await connection.ExecuteAsync(
                """
                DELETE FROM ChatGroupDeliveries WHERE GroupId = @groupId AND Id = @id AND State = 'pending'
                  AND EXISTS (SELECT 1 FROM ChatGroupMessages m WHERE m.GroupId = @groupId AND m.Id = @id AND m.Outgoing = 1);
                """,
                new { groupId, id }) > 0 && taken;
            await connection.ExecuteAsync(
                taken
                    ? """
                      UPDATE ChatGroupDeliveries SET State = 'sent' WHERE GroupId = @groupId AND Id = @id AND State IN ('queued', 'failed');
                      UPDATE ChatGroupMessages SET ServerSeq = MAX(ServerSeq, @seq) WHERE GroupId = @groupId AND Id = @id;
                      """
                    : """
                      UPDATE ChatGroupDeliveries SET State = 'failed' WHERE GroupId = @groupId AND Id = @id AND State = 'queued';
                      UPDATE ChatGroups SET LastNumber = LastNumber - 1
                      WHERE GroupId = @groupId AND LastNumber > 0
                        AND LastNumber = (SELECT Number FROM ChatGroupMessages WHERE GroupId = @groupId AND Id = @id);
                      UPDATE ChatGroupMessages SET Number = 0 WHERE GroupId = @groupId AND Id = @id;
                      """,
                new { groupId, id, seq });
        }

        if (counted && groups.Get(groupId) is { } group)
        {
            usage.AddMessage(group.HostId, sent: true);
        }

        Changed?.Invoke(this, groupId);
    }

    /// <summary>"Gửi lại" of a message the server refused: to the server again, for every member.</summary>
    private async Task RetryOnServerAsync(Group group, string id, CancellationToken cancellationToken)
    {
        await using (SqliteConnection connection = await database.OpenAsync(cancellationToken))
        {
            if (await connection.ExecuteAsync(
                    "UPDATE ChatGroupDeliveries SET State = 'queued' WHERE GroupId = @Id AND Id = @id AND State = 'failed';", new { group.Id, id }) == 0)
            {
                return;
            }

            await connection.ExecuteAsync(
                "INSERT OR REPLACE INTO ChatGroupDeliveries (GroupId, Id, PeerId, State) VALUES (@Id, @id, @server, 'pending');",
                new { group.Id, id, server = group.HostId.Value });
        }

        Changed?.Invoke(this, group.Id);
        Kick(group.HostId);
    }

    private async Task TellReadAsync(DeviceId server, CancellationToken cancellationToken)
    {
        List<(string GroupId, long ReadSeq)> read;
        await using (SqliteConnection connection = await database.OpenAsync(cancellationToken))
        {
            read = [.. await connection.QueryAsync<(string, long)>("SELECT GroupId, ReadSeq FROM ChatGroups WHERE ReadSeq > ReadTold;")];
        }

        foreach ((string groupId, long seq) in read.Where(r => IsOnServer(r.GroupId) && groups.Get(r.GroupId)?.HostId == server))
        {
            if ((await PostAsync(server, $"chat/groups/{groupId}/read", new GroupReadBody(seq), cancellationToken)).Taken is not null)
            {
                await WriteAsync("UPDATE ChatGroups SET ReadTold = @seq WHERE GroupId = @groupId;", new { groupId, seq }, cancellationToken);
            }
        }
    }

    // ───────────── On a member: taking from the server's log ─────────────

    /// <summary>How far we have the server's log of the group.</summary>
    internal async Task<long> GetServerCursorAsync(string groupId)
    {
        await using SqliteConnection connection = await database.OpenAsync();
        return await connection.ExecuteScalarAsync<long>("SELECT COALESCE(MAX(ServerCursor), 0) FROM ChatGroups WHERE GroupId = @groupId;", new { groupId });
    }

    /// <summary>The server answered our poll: what waits for it goes, and what its log has for us comes.</summary>
    /// <exception cref="PeerUnreachableException">The server went away since.</exception>
    /// <exception cref="PeerApiException">The server refused.</exception>
    internal async Task OnServerAnsweredAsync(Group group, bool news, CancellationToken cancellationToken)
    {
        Kick(group.HostId);
        if (news)
        {
            await FetchAsync(group.HostId, group.Id, cancellationToken);
        }
    }

    private async Task FetchAsync(DeviceId server, string groupId, CancellationToken cancellationToken)
    {
        await fetching.WaitAsync(cancellationToken);
        try
        {
            bool more = true;
            while (more)
            {
                long after = await GetServerCursorAsync(groupId);
                using HttpResponseMessage response = await client.SendAsync(
                    server,
                    b => new HttpRequestMessage(HttpMethod.Get, new Uri(b, string.Create(CultureInfo.InvariantCulture, $"chat/groups/{groupId}/feed?after={after}"))),
                    RequestTimeout,
                    cancellationToken);
                GroupFeedResponse feed = await PeerClient.ReadAsync<GroupFeedResponse>(response, cancellationToken);
                await TakeAsync(server, groupId, after, feed);
                more = feed.More && feed.Next > after;
            }
        }
        finally
        {
            fetching.Release();
        }
    }

    private async Task TakeAsync(DeviceId server, string groupId, long after, GroupFeedResponse feed)
    {
        if (feed.Floor > after)
        {
            // It no longer has all we missed, by age or because we joined later: numbers start over from here.
            await WriteAsync(
                """
                INSERT INTO ChatGroups (GroupId, Name, ServerFloor) VALUES (@groupId, @name, @Floor)
                  ON CONFLICT (GroupId) DO UPDATE SET ServerFloor = excluded.ServerFloor;
                DELETE FROM ChatGroupNumbers WHERE GroupId = @groupId;
                DELETE FROM ChatGroupMissing WHERE GroupId = @groupId;
                """,
                new { groupId, name = groups.Get(groupId)?.Name ?? groupId, feed.Floor },
                CancellationToken.None);
        }

        bool changed = false;
        foreach (GroupFeedEntry entry in feed.Entries)
        {
            if (DeviceId.TryParse(entry.Author, out DeviceId author))
            {
                changed |= await TakeAsync(server, groupId, author, entry, history: entry.Seq <= feed.Joined);
            }
        }

        await WriteAsync(
            """
            INSERT INTO ChatGroups (GroupId, Name, ServerCursor, LastNumber) VALUES (@groupId, @name, @Next, @Number)
              ON CONFLICT (GroupId) DO UPDATE SET ServerCursor = excluded.ServerCursor, LastNumber = MAX(LastNumber, excluded.LastNumber);
            """,
            new { groupId, name = groups.Get(groupId)?.Name ?? groupId, feed.Next, feed.Number },
            CancellationToken.None);
        if (changed)
        {
            Changed?.Invoke(this, groupId);
        }
    }

    /// <summary>
    /// One entry, checked like what comes from its author: the server passes it on, and cannot make it up. Whether the
    /// author was a member then is the server's to say: our list is of now.
    /// </summary>
    /// <param name="history">From before we joined: read already, and nothing to notify of.</param>
    /// <returns>Whether something shown changed that is not told of yet.</returns>
    private async Task<bool> TakeAsync(DeviceId server, string groupId, DeviceId author, GroupFeedEntry entry, bool history)
    {
        bool mine = author == engine.Identity.DeviceId;
        switch (entry)
        {
            case { Kind: GroupFeedKinds.Message, Message: { } message } when mine:
                return await TakeOwnAsync(groupId, message, entry.Seq);

            case { Kind: GroupFeedKinds.Message, Message: { Number: > 0 } message } when message.AuthorId == author.Value && IsValid(groupId, message, author, server):
                await StoreReceivedAsync(groupId, message, author, entry.Seq, history);
                return await SawNumberAsync(groupId, author, message.Number.Value);

            case { Kind: GroupFeedKinds.Edit, Edit: { Sig: not null, Text.Length: > 0 and <= ChatService.MaxTextLength } edit } when !mine:
                await using (SqliteConnection connection = await database.OpenAsync())
                {
                    return await ApplyEditAsync(connection, groupId, edit.Id, author, edit.Text, edit.EditedAt, edit.Sig);
                }

            case { Kind: GroupFeedKinds.Recall, Recall: { Sig: not null } recall } when !mine && recall.IsSignedBy(groupId, author):
                List<string?> files = [];
                bool recalled;
                await using (SqliteConnection connection = await database.OpenAsync())
                {
                    recalled = await ApplyRecallAsync(connection, groupId, recall.Id, author, recall.Sig, files);
                }

                DeleteFiles(files);
                return await SawNumberAsync(groupId, author, recall.Number!.Value) || recalled;

            case { Kind: GroupFeedKinds.Reaction, Reaction: { } reaction }
                when !mine && ChatReactions.IsEmoji(reaction.Emoji) && GroupChatSignature.VerifyReaction(groupId, author, reaction):
                await StoreReactionAsync(groupId, author, reaction, history);
                return false;

            case { Kind: GroupFeedKinds.Offer, Offer: { } offer } when !mine && GroupChatSignature.VerifyOffer(groupId, author, offer):
                await inbox.HandleServerOfferAsync(server, groupId, author, offer, history);
                return false;

            case { Kind: GroupFeedKinds.Withdrawn, OfferId: { } offerId } when !mine:
                await inbox.HandleWithdrawnAsync(author, offerId);
                return false;

            case { Kind: GroupFeedKinds.OfferRecall, Recall: { } recall } when !mine && recall.IsOfferRecallOf(groupId, author):
                await inbox.HandleRecalledAsync(author, [recall.Id]);
                return false;

            case { Kind: GroupFeedKinds.Taken, OfferId: { } offerId } when !mine:
                await offers.TakenAsync(offerId, author);
                return false;

            case { Kind: GroupFeedKinds.Delivered or GroupFeedKinds.Read, UpTo: { } upTo } when !mine:
                return await WriteAsync(
                    $"""
                    UPDATE ChatGroupDeliveries SET State = @state
                    WHERE GroupId = @groupId AND PeerId = @peer AND State IN ('sent'{(entry.Kind == GroupFeedKinds.Read ? ", 'delivered'" : "")})
                      AND Id IN (SELECT Id FROM ChatGroupMessages WHERE GroupId = @groupId AND Outgoing = 1 AND ServerSeq > 0 AND ServerSeq <= @upTo);
                    """,
                    new { groupId, peer = author.Value, upTo, state = entry.Kind },
                    CancellationToken.None) > 0;

            default:
                if (!mine)
                {
                    logger.LogWarning("Group server {Server} gave a {Kind} in {Group} that is not {Author}'s", server, entry.Kind, groupId, author);
                }

                return false;
        }
    }

    /// <summary>Ours in the log: it is there, also when the answer to sending it was lost. One we no longer have comes back.</summary>
    private async Task<bool> TakeOwnAsync(string groupId, GroupChatMessageBody message, long seq)
    {
        await using (SqliteConnection connection = await database.OpenAsync())
        {
            if (await connection.ExecuteScalarAsync<long>(
                    "SELECT COUNT(*) FROM ChatGroupMessages WHERE GroupId = @groupId AND Id = @Id;", new { groupId, message.Id }) > 0)
            {
                await SetTakenAsync(groupId, message.Id, taken: true, seq);
                return false;
            }
        }

        DeviceId me = engine.Identity.DeviceId;
        if (message.Kind != ChatKinds.Text || message.AuthorId != me.Value || !IsValid(groupId, message, me, me))
        {
            return false;
        }

        await StoreReceivedAsync(groupId, message, me, seq, history: true);
        return true;
    }

    /// <summary>
    /// Counts <paramref name="author"/>'s messages as they come: a number skipped is one the server did not give us,
    /// unless it comes after all.
    /// </summary>
    /// <returns>Whether what is missing changed.</returns>
    private async Task<bool> SawNumberAsync(string groupId, DeviceId author, long number)
    {
        await using SqliteConnection connection = await database.OpenAsync();
        long? last = await connection.ExecuteScalarAsync<long?>(
            """
            SELECT COALESCE(
              (SELECT Last FROM ChatGroupNumbers WHERE GroupId = @groupId AND AuthorId = @author),
              (SELECT 0 WHERE NOT EXISTS (SELECT 1 FROM ChatGroups WHERE GroupId = @groupId AND ServerFloor > 0)));
            """,
            new { groupId, author = author.Value });
        if (number <= last)
        {
            return await connection.ExecuteAsync(
                "DELETE FROM ChatGroupMissing WHERE GroupId = @groupId AND AuthorId = @author AND Number = @number;",
                new { groupId, author = author.Value, number }) > 0;
        }

        await using SqliteTransaction transaction = connection.BeginTransaction();
        await connection.ExecuteAsync(
            """
            INSERT INTO ChatGroupNumbers (GroupId, AuthorId, Last) VALUES (@groupId, @author, @number)
            ON CONFLICT (GroupId, AuthorId) DO UPDATE SET Last = excluded.Last;
            """,
            new { groupId, author = author.Value, number },
            transaction);
        // Without a last one, this is the first we are to see.
        long first = Math.Max((last ?? (number - 1)) + 1, number - MaxMissing);
        long now = timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        for (long skipped = first; skipped < number; skipped++)
        {
            await connection.ExecuteAsync(
                "INSERT OR IGNORE INTO ChatGroupMissing (GroupId, AuthorId, Number, FoundAt) VALUES (@groupId, @author, @skipped, @now);",
                new { groupId, author = author.Value, skipped, now },
                transaction);
        }

        await transaction.CommitAsync();
        if (first < number)
        {
            logger.LogWarning("Group server left out {Count} messages of {Author} in {Group}", number - first, author, groupId);
        }

        return first < number;
    }

    /// <summary>Whose messages the group server left out, for longer than <paramref name="olderThan"/> (<see cref="MissingGrace"/>).</summary>
    public async Task<IReadOnlyList<GroupMissing>> GetMissingAsync(string groupId, CancellationToken cancellationToken, TimeSpan? olderThan = null)
    {
        long before = (timeProvider.GetUtcNow() - (olderThan ?? MissingGrace)).ToUnixTimeMilliseconds();
        await using SqliteConnection connection = await database.OpenAsync(cancellationToken);
        return [.. (await connection.QueryAsync<(string Author, long Count)>(
                "SELECT AuthorId, COUNT(*) FROM ChatGroupMissing WHERE GroupId = @groupId AND FoundAt <= @before GROUP BY AuthorId;", new { groupId, before }))
            .Select(m => new GroupMissing(DeviceId.Parse(m.Author), (int)m.Count))];
    }

    /// <summary>
    /// Ours that may be at the server (they have a number) and are deleted here before it answered: taken back there, so
    /// they reach nobody and their number is not missed.
    /// </summary>
    private async Task RecallUnansweredAsync(SqliteConnection connection, string groupId, IReadOnlyCollection<string>? ids)
    {
        if (groups.Get(groupId) is not { IsOnServer: true, Role: not GroupRole.Host } group)
        {
            return;
        }

        var unanswered = (await connection.QueryAsync<(string Id, long SentAt, long Number)>(
            """
            SELECT m.Id, m.SentAt, m.Number FROM ChatGroupMessages m
            JOIN ChatGroupDeliveries d ON d.GroupId = m.GroupId AND d.Id = m.Id AND d.State = 'pending'
            WHERE m.GroupId = @groupId AND m.Outgoing = 1 AND m.Number > 0;
            """,
            new { groupId })).Where(m => ids is null || ids.Contains(m.Id)).ToList();
        using ECDsa key = engine.Identity.Certificate.GetECDsaPrivateKey()!;
        await connection.ExecuteAsync(
            "INSERT OR IGNORE INTO ChatGroupRecalls (GroupId, PeerId, Id, Sig) VALUES (@groupId, @server, @Id, @sig);",
            unanswered.Select(m => new
            {
                groupId, server = group.HostId.Value, m.Id,
                sig = GroupChatSignature.SignRecall(key, groupId, m.Id, engine.Identity.DeviceId, m.SentAt, m.Number),
            }));
    }
}
