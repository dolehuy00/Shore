using System.Data.Common;
using System.Text.Json;
using Dapper;
using Microsoft.Data.Sqlite;
using Shore.Core.Identity;
using Shore.Engine.Api;
using Shore.Engine.Groups;
using Shore.Engine.Settings;
using Shore.Engine.Storage;

namespace Shore.Engine.Chat;

public enum GroupLogResult
{
    /// <summary>In the log, or was already, or nothing to do.</summary>
    Done,
    Invalid,

    /// <summary>The author has a message with that number or a later one here.</summary>
    NumberTaken,
}

/// <summary>
/// On a group server: the messages of its groups, in the order it took them (docs/23-group-server.md §5.3). Everything a
/// member is to get is an entry with a place (Seq) in its group's log; members ask for what is after the place they have.
/// An entry that another replaces (a reaction, how far someone read) or takes away (a recall) goes, so places may be
/// missing: what tells members that a message was left out is the author's own number in it. What comes in is checked by
/// <see cref="GroupChatService"/>, or here when it takes the message it is about.
/// </summary>
public sealed class GroupServerLog : IDisposable
{
    /// <summary>Entries, and voice bytes and file lists, in one answer: well within what a member takes at once.</summary>
    private const int MaxEntries = 200;
    private const long MaxBytes = 6 * 1024 * 1024;

    private readonly SqliteDatabase database;
    private readonly SettingsService settings;
    private readonly TimeProvider timeProvider;

    /// <summary>One at a time: places are given in order, and <see cref="logs"/> says what the tables say.</summary>
    private readonly SemaphoreSlim gate = new(1);
    private readonly Dictionary<string, LogState> logs = [];

    public GroupServerLog(SqliteDatabase database, GroupStore groups, SettingsService settings, TimeProvider timeProvider)
    {
        this.database = database;
        this.settings = settings;
        this.timeProvider = timeProvider;
        groups.GroupChanged += (_, change) =>
        {
            if (change.After is null)
            {
                _ = ForgetAsync(change.Before!.Id);
            }
        };
    }

    /// <summary>A group's log has something new: members waiting for it look again.</summary>
    public event EventHandler<string>? Added;

    public void Dispose() => gate.Dispose();

    /// <summary>A checked message of <paramref name="author"/>. Sent again, it keeps its place; with newer words, they are taken.</summary>
    internal async Task<GroupLogResult> AddMessageAsync(string groupId, DeviceId author, GroupChatMessageBody body)
    {
        if (body.Number is not > 0)
        {
            return GroupLogResult.Invalid;
        }

        bool known;
        using (await LockAsync())
        {
            await using SqliteConnection connection = await database.OpenAsync();
            string? by = await connection.ExecuteScalarAsync<string?>(
                "SELECT AuthorId FROM ServerChatLog WHERE GroupId = @groupId AND MessageId = @Id AND Kind IN ('message', 'recall');", new { groupId, body.Id });
            if (by is not null && by != author.Value)
            {
                return GroupLogResult.Invalid;
            }

            known = by is not null;
            if (!known)
            {
                if (body.Number <= await NumberAsync(connection, groupId, author))
                {
                    return GroupLogResult.NumberTaken;
                }

                LogState log = await StateAsync(connection, groupId);
                await using DbTransaction transaction = await connection.BeginTransactionAsync();
                await SetNumberAsync(connection, groupId, author, body.Number.Value, transaction);
                long seq = await AppendAsync(
                    connection, transaction, groupId, log.Last + 1, GroupFeedKinds.Message, author, body.Id, body with { Audio = null }, audio: body.Audio);
                await transaction.CommitAsync();
                log.Took(seq);
            }
        }

        if (!known)
        {
            Added?.Invoke(this, groupId);
        }
        else if (body is { EditSig: not null, EditedAt: not null, Text: not null })
        {
            return await EditAsync(groupId, author, new GroupChatEditBody(body.Id, body.Text, body.EditedAt.Value, body.EditSig));
        }

        return GroupLogResult.Done;
    }

    /// <summary>New words: members who had the message get them, those who did not get the message with them.</summary>
    internal async Task<GroupLogResult> EditAsync(string groupId, DeviceId author, GroupChatEditBody edit)
    {
        using (await LockAsync())
        {
            await using SqliteConnection connection = await database.OpenAsync();
            if (await FindAsync(connection, groupId, edit.Id) is not var (seq, message) || message.Kind != ChatKinds.Text)
            {
                return GroupLogResult.Done;
            }

            long at = edit.EditedAt.ToUnixTimeMilliseconds();
            if (message.AuthorId != author.Value
                || !GroupChatSignature.VerifyEdit(message.AuthorKey, edit.Sig, message.Content(groupId, author) with { Text = edit.Text }, at))
            {
                return GroupLogResult.Invalid;
            }

            if (message.EditedAt is { } before && at <= before.ToUnixTimeMilliseconds())
            {
                return GroupLogResult.Done;
            }

            LogState log = await StateAsync(connection, groupId);
            await using DbTransaction transaction = await connection.BeginTransactionAsync();
            await connection.ExecuteAsync(
                """
                UPDATE ServerChatLog SET Body = @body WHERE GroupId = @groupId AND Seq = @seq;
                DELETE FROM ServerChatLog WHERE GroupId = @groupId AND MessageId = @Id AND Kind = 'edit';
                """,
                new { groupId, seq, edit.Id, body = Json(message with { Text = edit.Text, EditedAt = edit.EditedAt, EditSig = edit.Sig }) },
                transaction);
            long place = await AppendAsync(connection, transaction, groupId, log.Last + 1, GroupFeedKinds.Edit, author, edit.Id, edit);
            await transaction.CommitAsync();
            log.Took(place);
        }

        Added?.Invoke(this, groupId);
        return GroupLogResult.Done;
    }

    /// <summary>
    /// Taken back: the message goes from the log with all about it, and members get the signed recall. One that never came
    /// here (taken back on its way) leaves its recall too, so its number is not missed.
    /// </summary>
    internal async Task<GroupLogResult> RecallAsync(string groupId, DeviceId author, GroupChatRecall recall)
    {
        using (await LockAsync())
        {
            await using SqliteConnection connection = await database.OpenAsync();
            if (await connection.ExecuteScalarAsync<long>(
                    "SELECT COUNT(*) FROM ServerChatLog WHERE GroupId = @groupId AND MessageId = @Id AND Kind = 'recall';", new { groupId, recall.Id }) > 0)
            {
                return GroupLogResult.Done;
            }

            if (await FindAsync(connection, groupId, recall.Id) is var (_, message))
            {
                recall = recall with { Key = message.AuthorKey, SentAt = message.SentAt, Number = message.Number };
            }

            if (!recall.IsSignedBy(groupId, author))
            {
                return GroupLogResult.Invalid;
            }

            LogState log = await StateAsync(connection, groupId);
            long number = await NumberAsync(connection, groupId, author);
            await using DbTransaction transaction = await connection.BeginTransactionAsync();
            await connection.ExecuteAsync(
                "DELETE FROM ServerChatLog WHERE GroupId = @groupId AND MessageId = @Id;", new { groupId, recall.Id }, transaction);
            if (recall.Number > number)
            {
                await SetNumberAsync(connection, groupId, author, recall.Number.Value, transaction);
            }

            long seq = await AppendAsync(connection, transaction, groupId, log.Last + 1, GroupFeedKinds.Recall, author, recall.Id, recall);
            await transaction.CommitAsync();
            log.Took(seq);
        }

        Added?.Invoke(this, groupId);
        return GroupLogResult.Done;
    }

    /// <summary>A checked reaction: the newest of each member to each message.</summary>
    internal async Task ReactAsync(string groupId, DeviceId reactor, ChatReactionBody reaction)
    {
        using (await LockAsync())
        {
            await using SqliteConnection connection = await database.OpenAsync();
            var about = (await connection.QueryAsync<(string Kind, string AuthorId, string Body)>(
                "SELECT Kind, AuthorId, Body FROM ServerChatLog WHERE GroupId = @groupId AND MessageId = @Id AND Kind IN ('recall', 'reaction');",
                new { groupId, reaction.Id })).ToList();
            if (about.Exists(a => a.Kind == GroupFeedKinds.Recall
                || (a.AuthorId == reactor.Value && Read<ChatReactionBody>(a.Body).At >= reaction.At)))
            {
                return;
            }

            LogState log = await StateAsync(connection, groupId);
            await using DbTransaction transaction = await connection.BeginTransactionAsync();
            await connection.ExecuteAsync(
                "DELETE FROM ServerChatLog WHERE GroupId = @groupId AND MessageId = @Id AND Kind = 'reaction' AND AuthorId = @reactor;",
                new { groupId, reaction.Id, reactor = reactor.Value },
                transaction);
            long seq = await AppendAsync(connection, transaction, groupId, log.Last + 1, GroupFeedKinds.Reaction, reactor, reaction.Id, reaction);
            await transaction.CommitAsync();
            log.Took(seq);
        }

        Added?.Invoke(this, groupId);
    }

    /// <summary>Files of <paramref name="author"/> that the server has whole now (<see cref="GroupServerFiles"/>). Once, however often it is told.</summary>
    internal async Task AddOfferAsync(string groupId, DeviceId author, GroupOfferBody offer)
    {
        using (await LockAsync())
        {
            await using SqliteConnection connection = await database.OpenAsync();
            if (await KindsAboutAsync(connection, groupId, offer.OfferId) is { Count: > 0 })
            {
                return;
            }

            await AppendAsync(connection, groupId, GroupFeedKinds.Offer, author, offer.OfferId, offer);
        }

        Added?.Invoke(this, groupId);
    }

    /// <summary>Files members were told of are gone before their time: stopped, or with <paramref name="recall"/> taken back.</summary>
    internal async Task RemoveOfferAsync(string groupId, DeviceId author, string offerId, GroupChatRecall? recall)
    {
        using (await LockAsync())
        {
            await using SqliteConnection connection = await database.OpenAsync();
            List<string> about = await KindsAboutAsync(connection, groupId, offerId);
            if (about.Count == 0 || about.Contains(GroupFeedKinds.OfferRecall) || (recall is null && about.Contains(GroupFeedKinds.Withdrawn)))
            {
                return;
            }

            await connection.ExecuteAsync("DELETE FROM ServerChatLog WHERE GroupId = @groupId AND MessageId = @about;", new { groupId, about = About(offerId) });
            await AppendAsync(connection, groupId, recall is null ? GroupFeedKinds.Withdrawn : GroupFeedKinds.OfferRecall, author, offerId, recall);
        }

        Added?.Invoke(this, groupId);
    }

    /// <summary>"Đã nhận" on files: <paramref name="member"/> has them all, for their author to know.</summary>
    internal async Task TakenAsync(string groupId, DeviceId author, DeviceId member, string offerId)
    {
        using (await LockAsync())
        {
            await using SqliteConnection connection = await database.OpenAsync();
            if (!(await KindsAboutAsync(connection, groupId, offerId)).Contains(GroupFeedKinds.Offer)
                || await connection.ExecuteScalarAsync<long>(
                    "SELECT COUNT(*) FROM ServerChatLog WHERE GroupId = @groupId AND MessageId = @about AND Kind = 'taken' AND AuthorId = @member;",
                    new { groupId, about = About(offerId), member = member.Value }) > 0)
            {
                return;
            }

            await AppendAsync(connection, groupId, GroupFeedKinds.Taken, member, offerId, null, author);
        }

        Added?.Invoke(this, groupId);
    }

    private static async Task<List<string>> KindsAboutAsync(SqliteConnection connection, string groupId, string offerId) =>
        [.. await connection.QueryAsync<string>(
            "SELECT Kind FROM ServerChatLog WHERE GroupId = @groupId AND MessageId = @about;", new { groupId, about = About(offerId) })];

    /// <summary>The MessageId of what is about files. Apart from messages': an author picks the ids, and may pick another's.</summary>
    private static string About(string offerId) => ChatReplies.OfferPrefix + offerId;

    /// <summary>One entry about files.</summary>
    private async Task AppendAsync(
        SqliteConnection connection, string groupId, string kind, DeviceId author, string offerId, object? body, DeviceId? target = null)
    {
        LogState log = await StateAsync(connection, groupId);
        await using DbTransaction transaction = await connection.BeginTransactionAsync();
        long seq = await AppendAsync(connection, transaction, groupId, log.Last + 1, kind, author, About(offerId), body, target: target?.Value);
        await transaction.CommitAsync();
        log.Took(seq, target);
    }

    /// <summary>Someone joins, maybe again: what is here now was written before.</summary>
    internal async Task JoinedAsync(string groupId, DeviceId member)
    {
        using (await LockAsync())
        {
            await using SqliteConnection connection = await database.OpenAsync();
            LogState log = await StateAsync(connection, groupId);
            await SaveMemberAsync(connection, groupId, member, log, log.MemberOf(member) with { From = log.Last });
        }
    }

    /// <summary>Whether the log has something for <paramref name="member"/>, who has it up to <paramref name="after"/>, which is noted.</summary>
    internal async Task<bool> HasNewsAsync(string groupId, DeviceId member, long after)
    {
        bool added;
        bool news;
        using (await LockAsync())
        {
            await using SqliteConnection connection = await database.OpenAsync();
            LogState log = await StateAsync(connection, groupId);
            added = await FetchedAsync(connection, groupId, member, log, after);
            // Ahead of us: we were put back to an earlier copy, and the member has to start from where we are.
            news = after > log.Last || Math.Max(log.All, log.To.GetValueOrDefault(member)) > after;
        }

        if (added)
        {
            Added?.Invoke(this, groupId);
        }

        return news;
    }

    /// <summary>"Đã xem": <paramref name="member"/> has read up to <paramref name="upTo"/>; the authors are told, each about their own.</summary>
    internal async Task ReadAsync(string groupId, DeviceId member, long upTo)
    {
        bool added = false;
        using (await LockAsync())
        {
            await using SqliteConnection connection = await database.OpenAsync();
            LogState log = await StateAsync(connection, groupId);
            LogMember now = log.MemberOf(member);
            upTo = Math.Min(upTo, log.Last);
            if (upTo > now.Read)
            {
                added = await TellAuthorsAsync(connection, groupId, member, log, GroupFeedKinds.Read, Math.Max(now.Read, now.From), upTo);
                await SaveMemberAsync(connection, groupId, member, log, now with { Read = upTo });
            }
        }

        if (added)
        {
            Added?.Invoke(this, groupId);
        }
    }

    /// <summary>What <paramref name="group"/>'s log has for <paramref name="member"/> after <paramref name="after"/>.</summary>
    internal async Task<GroupFeedResponse> GetAsync(Group group, DeviceId member, long after)
    {
        bool added;
        GroupFeedResponse response;
        using (await LockAsync())
        {
            await using SqliteConnection connection = await database.OpenAsync();
            LogState log = await StateAsync(connection, group.Id);
            added = await FetchedAsync(connection, group.Id, member, log, after);
            long from = log.MemberOf(member).From;
            long floor = group.NewFromJoin ? Math.Max(log.Purged, from) : log.Purged;
            List<GroupFeedEntry> entries = [];
            long next = log.Last;
            long bytes = 0;
            bool more = false;
            await foreach (EntryRow row in connection.QueryUnbufferedAsync<EntryRow>(
                """
                SELECT Seq, Kind, AuthorId, MessageId, Body, Audio, UpTo FROM ServerChatLog
                WHERE GroupId = @Id AND Seq > @start AND (TargetId IS NULL OR TargetId = @member) ORDER BY Seq;
                """,
                new { group.Id, start = Math.Max(Math.Min(after, log.Last), floor), member = member.Value }))
            {
                if (entries.Count == MaxEntries || bytes > MaxBytes)
                {
                    next = entries[^1].Seq;
                    more = true;
                    break;
                }

                // Their own voice message they have: only its place is news.
                byte[]? recording = row.AuthorId == member.Value ? null : row.Audio;
                bytes += (recording?.Length ?? 0) + (row.Body?.Length ?? 0);
                entries.Add(row.ToEntry(recording));
            }

            response = new GroupFeedResponse(entries, next, more, floor, from, await NumberAsync(connection, group.Id, member));
        }

        if (added)
        {
            Added?.Invoke(this, group.Id);
        }

        return response;
    }

    /// <summary>Deletes what is older than IT lets a group server keep (policy <c>GroupServerMessageDays</c>); nothing without it.</summary>
    public async Task PurgeAsync()
    {
        if (settings.Current.GroupServerMessageDays is not { } days)
        {
            return;
        }

        long before = (timeProvider.GetUtcNow() - TimeSpan.FromDays(days)).ToUnixTimeMilliseconds();
        using (await LockAsync())
        {
            await using SqliteConnection connection = await database.OpenAsync();
            foreach ((string groupId, long upTo) in (await connection.QueryAsync<(string, long)>(
                "SELECT GroupId, MAX(Seq) FROM ServerChatLog WHERE At < @before GROUP BY GroupId;", new { before })).ToList())
            {
                LogState log = await StateAsync(connection, groupId);
                await using DbTransaction transaction = await connection.BeginTransactionAsync();
                await connection.ExecuteAsync(
                    """
                    DELETE FROM ServerChatLog WHERE GroupId = @groupId AND Seq <= @upTo;
                    UPDATE ServerChatGroups SET PurgedSeq = @upTo WHERE GroupId = @groupId;
                    """,
                    new { groupId, upTo },
                    transaction);
                await transaction.CommitAsync();
                log.Purged = upTo;
            }
        }
    }

    private async Task ForgetAsync(string groupId)
    {
        using (await LockAsync())
        {
            logs.Remove(groupId);
        }
    }

    // ───────────── Under the lock ─────────────

    private async Task<Release> LockAsync()
    {
        await gate.WaitAsync();
        return new Release(gate);
    }

    private readonly struct Release(SemaphoreSlim gate) : IDisposable
    {
        public void Dispose() => gate.Release();
    }

    /// <summary>The member has the log up to <paramref name="upTo"/>: "Đã nhận" for whoever wrote in between.</summary>
    /// <returns>Whether an author has news of it.</returns>
    private async Task<bool> FetchedAsync(SqliteConnection connection, string groupId, DeviceId member, LogState log, long upTo)
    {
        LogMember now = log.MemberOf(member);
        upTo = Math.Min(upTo, log.Last);
        if (upTo <= now.Fetched)
        {
            return false;
        }

        bool added = await TellAuthorsAsync(connection, groupId, member, log, GroupFeedKinds.Delivered, Math.Max(now.Fetched, now.From), upTo);
        await SaveMemberAsync(connection, groupId, member, log, now with { Fetched = upTo });
        return added;
    }

    private async Task<bool> TellAuthorsAsync(SqliteConnection connection, string groupId, DeviceId member, LogState log, string kind, long after, long upTo)
    {
        var authors = (await connection.QueryAsync<(string AuthorId, long Seq)>(
            """
            SELECT AuthorId, MAX(Seq) FROM ServerChatLog
            WHERE GroupId = @groupId AND Kind = 'message' AND Seq > @after AND Seq <= @upTo AND AuthorId <> @member GROUP BY AuthorId;
            """,
            new { groupId, after, upTo, member = member.Value })).ToList();
        if (authors.Count == 0)
        {
            return false;
        }

        long seq = log.Last;
        await using DbTransaction transaction = await connection.BeginTransactionAsync();
        foreach ((string author, long newest) in authors)
        {
            await connection.ExecuteAsync(
                "DELETE FROM ServerChatLog WHERE GroupId = @groupId AND TargetId = @author AND AuthorId = @member AND Kind = @kind;",
                new { groupId, author, member = member.Value, kind },
                transaction);
            seq = await AppendAsync(connection, transaction, groupId, seq + 1, kind, member, null, null, target: author, upTo: newest);
        }

        await transaction.CommitAsync();
        for (int i = 0; i < authors.Count; i++)
        {
            log.Took(seq - authors.Count + 1 + i, DeviceId.Parse(authors[i].AuthorId));
        }

        return true;
    }

    private static Task<int> SaveMemberAsync(SqliteConnection connection, string groupId, DeviceId member, LogState log, LogMember now)
    {
        log.Members[member] = now;
        return connection.ExecuteAsync(
            """
            INSERT INTO ServerChatMembers (GroupId, DeviceId, FromSeq, Fetched, ReadUpTo) VALUES (@groupId, @member, @From, @Fetched, @Read)
            ON CONFLICT (GroupId, DeviceId) DO UPDATE SET FromSeq = excluded.FromSeq, Fetched = excluded.Fetched, ReadUpTo = excluded.ReadUpTo;
            """,
            new { groupId, member = member.Value, now.From, now.Fetched, now.Read });
    }

    private async Task<long> AppendAsync(
        SqliteConnection connection, DbTransaction transaction, string groupId, long seq, string kind, DeviceId author, string? messageId, object? body,
        byte[]? audio = null, string? target = null, long? upTo = null)
    {
        await connection.ExecuteAsync(
            """
            INSERT INTO ServerChatGroups (GroupId, LastSeq) VALUES (@groupId, @seq) ON CONFLICT (GroupId) DO UPDATE SET LastSeq = excluded.LastSeq;
            INSERT INTO ServerChatLog (GroupId, Seq, Kind, AuthorId, TargetId, MessageId, Body, Audio, UpTo, At)
            VALUES (@groupId, @seq, @kind, @author, @target, @messageId, @body, @audio, @upTo, @at);
            """,
            new
            {
                groupId, seq, kind, author = author.Value, target, messageId, body = body is null ? null : Json(body), audio, upTo,
                at = timeProvider.GetUtcNow().ToUnixTimeMilliseconds(),
            },
            transaction);
        return seq;
    }

    private static async Task<(long Seq, GroupChatMessageBody Message)?> FindAsync(SqliteConnection connection, string groupId, string id)
    {
        var found = (await connection.QueryAsync<(long Seq, string Body)>(
            "SELECT Seq, Body FROM ServerChatLog WHERE GroupId = @groupId AND MessageId = @id AND Kind = 'message';", new { groupId, id })).ToList();
        return found is [var (seq, body)] ? (seq, Read<GroupChatMessageBody>(body)) : null;
    }

    private static Task<long> NumberAsync(SqliteConnection connection, string groupId, DeviceId author) =>
        connection.ExecuteScalarAsync<long>(
            "SELECT COALESCE(MAX(Number), 0) FROM ServerChatAuthors WHERE GroupId = @groupId AND AuthorId = @author;", new { groupId, author = author.Value });

    private static Task<int> SetNumberAsync(SqliteConnection connection, string groupId, DeviceId author, long number, DbTransaction transaction) =>
        connection.ExecuteAsync(
            """
            INSERT INTO ServerChatAuthors (GroupId, AuthorId, Number) VALUES (@groupId, @author, @number)
            ON CONFLICT (GroupId, AuthorId) DO UPDATE SET Number = excluded.Number;
            """,
            new { groupId, author = author.Value, number },
            transaction);

    private async Task<LogState> StateAsync(SqliteConnection connection, string groupId)
    {
        if (logs.TryGetValue(groupId, out LogState? log))
        {
            return log;
        }

        (long last, long purged) = await connection.QueryFirstOrDefaultAsync<(long, long)>(
            "SELECT LastSeq, PurgedSeq FROM ServerChatGroups WHERE GroupId = @groupId;", new { groupId });
        log = new LogState { Last = last, Purged = purged };
        foreach ((string? target, long seq) in await connection.QueryAsync<(string?, long)>(
            "SELECT TargetId, MAX(Seq) FROM ServerChatLog WHERE GroupId = @groupId GROUP BY TargetId;", new { groupId }))
        {
            log.Took(seq, target is null ? null : DeviceId.Parse(target));
        }

        foreach ((string member, long from, long fetched, long read) in await connection.QueryAsync<(string, long, long, long)>(
            "SELECT DeviceId, FromSeq, Fetched, ReadUpTo FROM ServerChatMembers WHERE GroupId = @groupId;", new { groupId }))
        {
            log.Members[DeviceId.Parse(member)] = new LogMember(from, fetched, read);
        }

        return logs[groupId] = log;
    }

    private static string Json(object body) => JsonSerializer.Serialize(body, body.GetType(), PeerJson.Options);

    private static T Read<T>(string body) => JsonSerializer.Deserialize<T>(body, PeerJson.Options)!;

    /// <summary>Where a group's log is, without asking the tables each time a member's poll looks.</summary>
    private sealed class LogState
    {
        public long Last { get; set; }

        public long Purged { get; set; }

        /// <summary>The newest entry for everyone, and for one member only.</summary>
        public long All { get; private set; }

        public Dictionary<DeviceId, long> To { get; } = [];

        public Dictionary<DeviceId, LogMember> Members { get; } = [];

        public LogMember MemberOf(DeviceId id) => Members.GetValueOrDefault(id);

        public void Took(long seq, DeviceId? target = null)
        {
            Last = Math.Max(Last, seq);
            if (target is { } id)
            {
                To[id] = seq;
            }
            else
            {
                All = seq;
            }
        }
    }

    private readonly record struct LogMember(long From, long Fetched, long Read);

    private sealed class EntryRow
    {
        public long Seq { get; init; }

        public string Kind { get; init; } = "";

        public string AuthorId { get; init; } = "";

        public string? MessageId { get; init; }

        public string? Body { get; init; }

        public byte[]? Audio { get; init; }

        public long? UpTo { get; init; }

        public GroupFeedEntry ToEntry(byte[]? audio) => Kind switch
        {
            GroupFeedKinds.Message => new(Seq, Kind, AuthorId, Message: Read<GroupChatMessageBody>(Body!) with { Audio = audio }),
            GroupFeedKinds.Edit => new(Seq, Kind, AuthorId, Edit: Read<GroupChatEditBody>(Body!)),
            GroupFeedKinds.Offer => new(Seq, Kind, AuthorId, Offer: Read<GroupOfferBody>(Body!)),
            GroupFeedKinds.Withdrawn or GroupFeedKinds.Taken => new(Seq, Kind, AuthorId, OfferId: MessageId![ChatReplies.OfferPrefix.Length..]),
            GroupFeedKinds.Recall or GroupFeedKinds.OfferRecall => new(Seq, Kind, AuthorId, Recall: Read<GroupChatRecall>(Body!)),
            GroupFeedKinds.Reaction => new(Seq, Kind, AuthorId, Reaction: Read<ChatReactionBody>(Body!)),
            _ => new(Seq, Kind, AuthorId, UpTo: UpTo),
        };
    }
}

internal static class GroupServerBodies
{
    /// <summary>What the message's signature covers. Its recording is not kept with it, so only for text.</summary>
    public static GroupChatContent Content(this GroupChatMessageBody body, string groupId, DeviceId author) => new(
        groupId, body.Id, author, body.SentAt.ToUnixTimeMilliseconds(), body.Kind, body.Text, body.DurationMs ?? 0, body.Wave, body.Audio,
        body.ReplyTo, body.Mentions, body.Number ?? 0);

    /// <summary>A recall from a group server's log stands on its own: members may never have had the message.</summary>
    public static bool IsSignedBy(this GroupChatRecall recall, string groupId, DeviceId author) =>
        recall is { Key: not null, SentAt: { } sentAt, Number: > 0 and var number }
        && GroupChatSignature.VerifyRecall(recall.Key, recall.Sig, groupId, recall.Id, author, sentAt.ToUnixTimeMilliseconds(), number);
}
