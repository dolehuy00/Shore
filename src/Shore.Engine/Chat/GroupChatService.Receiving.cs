using System.Net;
using Dapper;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Shore.Core.Discovery;
using Shore.Core.Identity;
using Shore.Engine.Api;

namespace Shore.Engine.Chat;

public sealed partial class GroupChatService
{
    // ───────────── Receiving (called by the API) ─────────────

    /// <summary>Who may use the group routes: members of that group (docs/16-group-chat.md §2), by our member list.</summary>
    private PeerResponse? Refusal(DeviceId caller, string groupId) =>
        !settings.Current.GroupsEnabled ? PeerResponse.Problem(HttpStatusCode.NotFound, ApiErrorCodes.NotFound)
        : !groups.IsMember(groupId, caller) ? PeerResponse.Problem(HttpStatusCode.Forbidden, ApiErrorCodes.NotMember)
        : null;

    /// <summary>A member sent us directly what goes through the group server: not a way around it, e.g. for someone removed.</summary>
    private static PeerResponse FromMember() => PeerResponse.Problem(HttpStatusCode.NotFound, ApiErrorCodes.NotFound);

    internal async Task<PeerResponse> HandleMessageAsync(DeviceId caller, string groupId, GroupChatMessageBody body)
    {
        if (Refusal(caller, groupId) is { } refusal)
        {
            return refusal;
        }

        if (IsOnServer(groupId))
        {
            return FromMember();
        }

        // "Chỉ nhắn khi Host online": our member list may be behind. Recalls and receipts still come: they only take away.
        if (!groups.CanChat(groupId))
        {
            return PeerResponse.Problem(HttpStatusCode.Forbidden, ApiErrorCodes.HostOffline);
        }

        if (!chat.TakeRate(caller))
        {
            return PeerResponse.Problem(HttpStatusCode.TooManyRequests, ApiErrorCodes.RateLimited);
        }

        if (body.AuthorId != caller.Value || !IsValid(groupId, body, caller, caller))
        {
            return PeerResponse.Problem(HttpStatusCode.BadRequest, ApiErrorCodes.InvalidRequest);
        }

        if (IsServerOf(groupId))
        {
            return Answer(await log.AddMessageAsync(groupId, caller, body));
        }

        await StoreReceivedAsync(groupId, body, caller);
        return PeerResponse.Empty(HttpStatusCode.NoContent);
    }

    /// <summary>
    /// A well-formed message for this group signed by <paramref name="author"/>, that came <paramref name="from"/> them.
    /// Checked exactly as it came, kinds from newer versions included: what is checked is what the author signed.
    /// </summary>
    private bool IsValid(string groupId, GroupChatMessageBody body, DeviceId author, DeviceId from)
    {
        string? text = body.Kind == ChatKinds.Text ? body.Text?.Trim() : null;
        if (!Guid.TryParseExact(body.Id, "N", out _)
            || body.Kind is not { Length: > 0 and <= 32 } || body.Kind == ChatKinds.Recalled
            || (body.Kind == ChatKinds.Text && text is not { Length: > 0 and <= ChatService.MaxTextLength })
            || (body.Kind == ChatKinds.Voice && !ChatService.IsVoice(body.Audio, body.DurationMs ?? 0, body.Wave))
            || body.SentAt > timeProvider.GetUtcNow() + MaxAhead
            || body.AuthorKey is null || body.Sig is null
            || !ChatReplies.IsReplyTo(body.ReplyTo) || !ChatReplies.AreMentions(body.Mentions))
        {
            return false;
        }

        var content = new GroupChatContent(
            groupId, body.Id, author, body.SentAt.ToUnixTimeMilliseconds(), body.Kind, body.Text, body.DurationMs ?? 0, body.Wave, body.Audio,
            body.ReplyTo, body.Mentions, body.Number ?? 0);
        // Edited (docs/18-chat-extras.md §5): its signed edit stands for it; the message's own signature had the words before.
        if (body.EditSig is not null
                ? body.Kind != ChatKinds.Text || body.EditedAt is not { } editedAt
                  || !GroupChatSignature.VerifyEdit(body.AuthorKey, body.EditSig, content, editedAt.ToUnixTimeMilliseconds())
                : !GroupChatSignature.VerifyMessage(body.AuthorKey, body.Sig, content))
        {
            logger.LogWarning("Group message {Id} from {Peer} has no valid signature of its author {Author}", body.Id, from, author);
            return false;
        }

        return true;
    }

    /// <summary>
    /// Stores a checked message from its author, unless here already. One from before "Xóa hội thoại" only leaves its id.
    /// </summary>
    /// <param name="seq">Its place in a group server's log.</param>
    /// <param name="history">From before we joined, or ours: nothing to read or notify of.</param>
    private async Task StoreReceivedAsync(string groupId, GroupChatMessageBody body, DeviceId author, long seq = 0, bool history = false)
    {
        bool mine = author == engine.Identity.DeviceId;
        string id = Guid.ParseExact(body.Id, "N").ToString("N");
        long sentAt = body.SentAt.ToUnixTimeMilliseconds();
        long now = timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        bool voice = body.Kind == ChatKinds.Voice;
        await using SqliteConnection connection = await database.OpenAsync();
        if (await connection.ExecuteScalarAsync<long>(
                "SELECT COUNT(*) FROM ChatGroupMessages WHERE GroupId = @groupId AND Id = @id;", new { groupId, id }) > 0)
        {
            // Here already: sent again with words changed since.
            if (body.EditSig is not null && await ApplyEditAsync(connection, groupId, id, author, body.Text!, body.EditedAt!.Value, body.EditSig))
            {
                Changed?.Invoke(this, groupId);
            }

            return;
        }

        long? clearedAt = await connection.ExecuteScalarAsync<long?>(
            "SELECT ClearedAt FROM ChatGroups WHERE GroupId = @groupId;", new { groupId });
        bool cleared = sentAt <= (clearedAt ?? long.MinValue);
        string? path = null;
        if (voice && !cleared)
        {
            // Written before the row, so a stored voice message always has its file. A file of its own, never one
            // already here (the same id in another group or conversation): dropped below when not stored.
            path = ReceivedVoicePath(id);
            Directory.CreateDirectory(paths.ChatVoiceDirectory);
            await File.WriteAllBytesAsync(path, body.Audio!);
        }

        string name = body.AuthorName is { Length: > 0 } n ? n.Length > PresenceCodec.MaxNameLength ? n[..PresenceCodec.MaxNameLength] : n : author.ShortForm;
        var message = new GroupChatMessage(
            groupId, id, author, name, mine, body.Kind, cleared ? null : body.Text, body.SentAt,
            cleared || history ? ChatMessageState.Read : ChatMessageState.Unread, cleared ? 0 : body.DurationMs ?? 0, cleared ? null : body.Wave, path,
            ReplyTo: body.ReplyTo, Mentions: body.Mentions, EditedAt: body.EditSig is null ? null : body.EditedAt);
        // As it came (duration and waveform of any kind), with the signature it was checked by.
        int added = await connection.ExecuteAsync(
            $"""
            INSERT INTO ChatGroups (GroupId, Name) VALUES (@groupId, @groupName) ON CONFLICT (GroupId) DO UPDATE SET Name = excluded.Name;
            INSERT OR IGNORE INTO ChatGroupMessages
              (GroupId, Id, AuthorId, AuthorName, AuthorKey, Outgoing, Kind, Text, SentAt, ReceivedAt, State, DurationMs, Wave, VoicePath, Sig, Seq, Deleted,
               ReplyTo, Mentions, EditedAt, EditSig, Number, ServerSeq)
            VALUES (@groupId, @Id, @author, @AuthorName, @key, @mine, @Kind, @Text, @sentAt, @now, @state, @durationMs, @Wave, @VoicePath, @sig, {NextSeq}, @cleared,
                    @ReplyTo, @mentions, @editedAt, @editSig, @number, @seq);
            """,
            new
            {
                groupId, groupName = groups.Get(groupId)?.Name ?? groupId, message.Id, author = author.Value, message.AuthorName,
                key = body.AuthorKey, message.Kind, message.Text, sentAt, now, state = message.State == ChatMessageState.Read ? "read" : "unread",
                durationMs = cleared ? null : body.DurationMs, message.Wave, message.VoicePath, sig = body.Sig, cleared, message.ReplyTo,
                mentions = ChatReplies.Join(body.Mentions), editedAt = body.EditSig is null ? null : body.EditedAt?.ToUnixTimeMilliseconds(),
                editSig = body.EditSig, mine, number = body.Number ?? 0, seq,
            });

        // The first statement always changes a row; the message is new only when the second did too.
        if (added < 2 || cleared)
        {
            DeleteFiles([added < 2 ? path : null]);
            return;
        }

        Changed?.Invoke(this, groupId);
        if (!history)
        {
            usage.AddMessage(author, sent: false);
            Received?.Invoke(this, message);
        }
    }

    internal async Task<PeerResponse> HandleEditAsync(DeviceId caller, string groupId, GroupChatEditBody body)
    {
        if (Refusal(caller, groupId) is { } refusal)
        {
            return refusal;
        }

        if (!chat.TakeRate(caller))
        {
            return PeerResponse.Problem(HttpStatusCode.TooManyRequests, ApiErrorCodes.RateLimited);
        }

        string? text = body.Text?.Trim();
        if (!Guid.TryParseExact(body.Id, "N", out Guid id) || text is not { Length: > 0 and <= ChatService.MaxTextLength } || body.Sig is null)
        {
            return PeerResponse.Problem(HttpStatusCode.BadRequest, ApiErrorCodes.InvalidRequest);
        }

        if (IsServerOf(groupId))
        {
            return Answer(await log.EditAsync(groupId, caller, body with { Id = id.ToString("N") }));
        }

        if (IsOnServer(groupId))
        {
            return FromMember();
        }

        bool changed;
        await using (SqliteConnection connection = await database.OpenAsync())
        {
            // Signed over the words as they came, untrimmed.
            changed = await ApplyEditAsync(connection, groupId, id.ToString("N"), caller, body.Text!, body.EditedAt, body.Sig);
        }

        if (changed)
        {
            Changed?.Invoke(this, groupId);
        }

        return PeerResponse.Empty(HttpStatusCode.NoContent);
    }

    /// <summary>
    /// New words for a message here by its author's edit, signed with the key the message came with; false when it is not
    /// here as a text message, the edit is not the author's, or not newer than the one here. Moves up in Seq. The window
    /// is the author's to keep: clocks differ.
    /// </summary>
    private static async Task<bool> ApplyEditAsync(
        SqliteConnection connection, string groupId, string id, DeviceId author, string text, DateTimeOffset editedAt, byte[] sig)
    {
        var found = (await connection.QueryAsync<MessageRow>(
            $"SELECT {Columns} FROM ChatGroupMessages WHERE GroupId = @groupId AND Id = @id AND Outgoing = 0 AND Kind = 'text' AND Deleted = 0;",
            new { groupId, id })).ToList();
        long at = editedAt.ToUnixTimeMilliseconds();
        if (found is not [var message] || message.AuthorId != author.Value || at <= (message.EditedAt ?? long.MinValue)
            || !GroupChatSignature.VerifyEdit(message.AuthorKey, sig, new GroupChatContent(
                groupId, id, author, message.SentAt, ChatKinds.Text, text, 0, null, null, message.ReplyTo, ChatReplies.Split(message.Mentions), message.Number), at))
        {
            return false;
        }

        await connection.ExecuteAsync(
            $"UPDATE ChatGroupMessages SET Text = @text, EditedAt = @at, EditSig = @sig, Seq = {NextSeq} WHERE GroupId = @groupId AND Id = @id;",
            new { groupId, id, text, at, sig });
        return true;
    }

    /// <summary>A member's reaction to a message here: only from the member themself.</summary>
    internal async Task<PeerResponse> HandleReactionAsync(DeviceId caller, string groupId, ChatReactionBody body)
    {
        if (Refusal(caller, groupId) is { } refusal)
        {
            return refusal;
        }

        if (!chat.TakeRate(caller))
        {
            return PeerResponse.Problem(HttpStatusCode.TooManyRequests, ApiErrorCodes.RateLimited);
        }

        if (!Guid.TryParseExact(body.Id, "N", out Guid parsed) || !ChatReactions.IsEmoji(body.Emoji))
        {
            return PeerResponse.Problem(HttpStatusCode.BadRequest, ApiErrorCodes.InvalidRequest);
        }

        body = body with { Id = parsed.ToString("N") };
        if (IsServerOf(groupId))
        {
            if (!GroupChatSignature.VerifyReaction(groupId, caller, body))
            {
                return Answer(GroupLogResult.Invalid);
            }

            await log.ReactAsync(groupId, caller, body);
        }
        else if (IsOnServer(groupId))
        {
            return FromMember();
        }
        else
        {
            await StoreReactionAsync(groupId, caller, body, history: false);
        }

        return PeerResponse.Empty(HttpStatusCode.NoContent);
    }

    private async Task StoreReactionAsync(string groupId, DeviceId reactor, ChatReactionBody body, bool history)
    {
        bool ours;
        bool stored;
        await using (SqliteConnection connection = await database.OpenAsync())
        {
            if (!await IsReactableAsync(connection, groupId, body.Id))
            {
                return;
            }

            ours = await connection.ExecuteScalarAsync<long>(
                "SELECT Outgoing FROM ChatGroupMessages WHERE GroupId = @groupId AND Id = @Id;", new { groupId, body.Id }) != 0;
            stored = await ChatReactions.Groups.StoreAsync(
                connection, groupId, body.Id, reactor, body.Emoji, body.At.ToUnixTimeMilliseconds(), unseen: ours && !history && body.Emoji is not null);
        }

        if (stored)
        {
            Changed?.Invoke(this, groupId);
            if (ours && !history && body.Emoji is { } emoji)
            {
                Reacted?.Invoke(this, new GroupChatReaction(groupId, new ChatReaction(body.Id, reactor, emoji, body.At, Unseen: true)));
            }
        }
    }

    internal async Task<PeerResponse> HandleReceiptAsync(DeviceId caller, string groupId, ChatReceiptBody body)
    {
        if (Refusal(caller, groupId) is { } refusal)
        {
            return refusal;
        }

        if (IsServerOf(groupId) || IsOnServer(groupId))
        {
            return FromMember();
        }

        if (!Guid.TryParseExact(body.ReadUpTo, "N", out Guid upTo))
        {
            return PeerResponse.Problem(HttpStatusCode.BadRequest, ApiErrorCodes.InvalidRequest);
        }

        // Read before its delivery was confirmed: it has arrived all the same.
        if (await WriteAsync(
                """
                UPDATE ChatGroupDeliveries SET State = 'read'
                WHERE GroupId = @groupId AND PeerId = @peer AND Id <= @upTo AND State IN ('pending', 'delivered');
                """,
                new { groupId, peer = caller.Value, upTo = upTo.ToString("N") },
                CancellationToken.None) > 0)
        {
            Changed?.Invoke(this, groupId);
        }

        return PeerResponse.Empty(HttpStatusCode.NoContent);
    }

    internal async Task<PeerResponse> HandleRecallAsync(DeviceId caller, string groupId, GroupChatRecallBody body)
    {
        if (Refusal(caller, groupId) is { } refusal)
        {
            return refusal;
        }

        IReadOnlyList<string> offerIds = body.Offers ?? [];
        IReadOnlyList<GroupChatRecall> serverOffers = body.ServerOffers ?? [];
        if (body.Recalls is null || body.Recalls.Count + offerIds.Count + serverOffers.Count is not (> 0 and <= ChatService.MaxRecall)
            || !body.Recalls.Concat(serverOffers).All(r => r is { Sig: not null } && Guid.TryParseExact(r.Id, "N", out _))
            || !offerIds.All(id => Guid.TryParseExact(id, "N", out _)))
        {
            return PeerResponse.Problem(HttpStatusCode.BadRequest, ApiErrorCodes.InvalidRequest);
        }

        if (IsServerOf(groupId))
        {
            foreach (GroupChatRecall recall in serverOffers)
            {
                if (!await serverFiles.RecallAsync(groupId, caller, recall))
                {
                    return PeerResponse.Problem(HttpStatusCode.BadRequest, ApiErrorCodes.InvalidRequest);
                }
            }

            return await TakeRecallsAsync(caller, groupId, [.. body.Recalls.Select(r => r with { Id = Guid.ParseExact(r.Id, "N").ToString("N") })]);
        }

        // Offers are the caller's own: the inbox only knows them under its id.
        if (offerIds.Count > 0)
        {
            await inbox.HandleRecalledAsync(caller, [.. offerIds.Select(id => Guid.ParseExact(id, "N").ToString("N"))]);
        }

        // Files to some members only go straight to them on a group server too; messages do not.
        if (IsOnServer(groupId))
        {
            return body.Recalls.Count == 0 ? PeerResponse.Empty(HttpStatusCode.NoContent) : FromMember();
        }

        List<string?> files = [];
        int changed = 0;
        await using (SqliteConnection connection = await database.OpenAsync())
        {
            foreach (GroupChatRecall recall in body.Recalls)
            {
                changed += await ApplyRecallAsync(connection, groupId, Guid.ParseExact(recall.Id, "N").ToString("N"), caller, recall.Sig, files) ? 1 : 0;
            }
        }

        DeleteFiles(files);
        if (changed > 0)
        {
            Changed?.Invoke(this, groupId);
        }

        return PeerResponse.Empty(HttpStatusCode.NoContent);
    }

    /// <summary>
    /// Takes back a message here by its author's recall, signed with the key the message came with; false when it is not
    /// here, already taken back or deleted, or the recall is not the author's. Moves up in Seq.
    /// </summary>
    private static async Task<bool> ApplyRecallAsync(SqliteConnection connection, string groupId, string id, DeviceId author, byte[] sig, List<string?> files)
    {
        var found = (await connection.QueryAsync<(string AuthorId, byte[] AuthorKey, long SentAt, string? VoicePath, long Number)>(
            "SELECT AuthorId, AuthorKey, SentAt, VoicePath, Number FROM ChatGroupMessages WHERE GroupId = @groupId AND Id = @id AND Outgoing = 0 AND Kind <> 'recalled' AND Deleted = 0;",
            new { groupId, id })).ToList();
        if (found is not [var message] || message.AuthorId != author.Value
            || !GroupChatSignature.VerifyRecall(message.AuthorKey, sig, groupId, id, author, message.SentAt, message.Number))
        {
            return false;
        }

        files.Add(message.VoicePath);
        // Read: nothing left to read, and its notification goes.
        await connection.ExecuteAsync(
            $"""
            UPDATE ChatGroupMessages SET Kind = 'recalled', Text = NULL, VoicePath = NULL, DurationMs = NULL, Wave = NULL, State = 'read', RecallSig = @sig, Seq = {NextSeq}
            WHERE GroupId = @groupId AND Id = @id;
            DELETE FROM ChatGroupReactions WHERE GroupId = @groupId AND MessageId = @id;
            """,
            new { groupId, id, sig });
        return true;
    }
}
