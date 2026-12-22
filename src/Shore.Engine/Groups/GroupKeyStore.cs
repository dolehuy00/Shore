using System.Text.Json;
using Dapper;
using Microsoft.Data.Sqlite;
using Shore.Core.Identity;
using Shore.Engine.Api;
using Shore.Engine.Storage;

namespace Shore.Engine.Groups;

/// <summary>
/// What is kept of encrypted groups (docs/24-group-e2e.md): their commands, on the group server and on members, and on the
/// server the sealed keys and the key cards. Only checked things come in here.
/// </summary>
public sealed class GroupKeyStore(SqliteDatabase database, TimeProvider timeProvider)
{
    /// <summary>The group's commands as we know them; null when we have none, or they no longer fit together.</summary>
    internal async Task<GroupChain?> LoadChainAsync(string groupId)
    {
        GroupChain? chain = null;
        foreach (GroupCommandBody command in await GetCommandsAsync(groupId, 0))
        {
            chain = chain is null ? GroupChain.Start(groupId, command) : chain.Add(command);
            if (chain is null)
            {
                return null;
            }
        }

        return chain;
    }

    public async Task<IReadOnlyList<GroupCommandBody>> GetCommandsAsync(string groupId, int after)
    {
        await using SqliteConnection connection = await database.OpenAsync();
        var rows = await connection.QueryAsync<CommandRow>(
            """
            SELECT Kind, Target, Text, IssuedAt, AuthorKey, Sig, Prev FROM GroupCommands
            WHERE GroupId = @groupId AND Seq >= @after ORDER BY Seq;
            """,
            new { groupId, after });
        return [.. rows.Select(r => new GroupCommandBody(r.Kind, r.Target, r.Text, r.IssuedAt, r.AuthorKey, r.Sig, Prev: r.Prev))];
    }

    /// <param name="seq">Its place: how many there were before it.</param>
    public async Task AddCommandAsync(string groupId, int seq, GroupCommandBody command)
    {
        await using SqliteConnection connection = await database.OpenAsync();
        await connection.ExecuteAsync(
            """
            INSERT INTO GroupCommands (GroupId, AuthorId, Kind, Target, Text, IssuedAt, AuthorKey, Sig, ReceivedAt, Seq, Prev)
            VALUES (@groupId, @author, @Kind, @Target, @Text, @IssuedAt, @Key, @Sig, @now, @seq, @Prev);
            """,
            new
            {
                groupId, author = DeviceId.FromSubjectPublicKeyInfo(command.Key).Value, command.Kind, command.Target, command.Text, command.IssuedAt,
                command.Key, command.Sig, now = timeProvider.GetUtcNow().ToUnixTimeMilliseconds(), seq, command.Prev,
            });
    }

    // ───────────── On the group server ─────────────

    /// <summary>Every key of the group, first to last, without the wraps.</summary>
    public async Task<IReadOnlyList<GroupEpochBody>> GetEpochsAsync(string groupId)
    {
        await using SqliteConnection connection = await database.OpenAsync();
        return [.. (await connection.QueryAsync<string>("SELECT Record FROM GroupEpochs WHERE GroupId = @groupId ORDER BY Epoch;", new { groupId }))
            .Select(r => JsonSerializer.Deserialize<GroupEpochBody>(r, PeerJson.Options)!)];
    }

    public async Task AddEpochAsync(string groupId, GroupEpochBody epoch)
    {
        await using SqliteConnection connection = await database.OpenAsync();
        await using SqliteTransaction transaction = connection.BeginTransaction();
        await connection.ExecuteAsync(
            "INSERT INTO GroupEpochs (GroupId, Epoch, Record) VALUES (@groupId, @Epoch, @record);",
            new { groupId, epoch.Epoch, record = JsonSerializer.Serialize(epoch with { Wraps = [] }, PeerJson.Options) },
            transaction);
        await SaveWrapsAsync(connection, groupId, epoch.Epoch, epoch.Wraps, transaction);
        await transaction.CommitAsync();
    }

    public async Task SaveWrapsAsync(string groupId, int epoch, IReadOnlyList<GroupKeyWrap> wraps)
    {
        await using SqliteConnection connection = await database.OpenAsync();
        await using SqliteTransaction transaction = connection.BeginTransaction();
        await SaveWrapsAsync(connection, groupId, epoch, wraps, transaction);
        await transaction.CommitAsync();
    }

    /// <summary>The keys sealed for one member, by epoch.</summary>
    public async Task<IReadOnlyDictionary<int, GroupKeyWrap>> GetWrapsAsync(string groupId, DeviceId member)
    {
        await using SqliteConnection connection = await database.OpenAsync();
        return (await connection.QueryAsync<WrapRow>(
                "SELECT Epoch, DeviceId, CardAt, Ephemeral, Sealed FROM GroupKeyWraps WHERE GroupId = @groupId AND DeviceId = @member;",
                new { groupId, member = member.Value }))
            .ToDictionary(w => (int)w.Epoch, w => new GroupKeyWrap(w.DeviceId, w.CardAt, w.Ephemeral, w.Sealed));
    }

    /// <summary>Who has the key of an epoch, and for which of their cards.</summary>
    public async Task<IReadOnlyDictionary<string, long>> GetHoldersAsync(string groupId, int epoch)
    {
        await using SqliteConnection connection = await database.OpenAsync();
        return (await connection.QueryAsync<(string DeviceId, long CardAt)>(
                "SELECT DeviceId, CardAt FROM GroupKeyWraps WHERE GroupId = @groupId AND Epoch = @epoch;", new { groupId, epoch }))
            .ToDictionary(w => w.DeviceId, w => w.CardAt);
    }

    public async Task<IReadOnlyDictionary<DeviceId, KeyCard>> GetCardsAsync(string groupId)
    {
        await using SqliteConnection connection = await database.OpenAsync();
        return (await connection.QueryAsync<(string DeviceId, string Card)>("SELECT DeviceId, Card FROM GroupKeyCards WHERE GroupId = @groupId;", new { groupId }))
            .ToDictionary(c => DeviceId.Parse(c.DeviceId), c => JsonSerializer.Deserialize<KeyCard>(c.Card, PeerJson.Options)!);
    }

    /// <summary>False when we have one as new.</summary>
    public async Task<bool> SaveCardAsync(string groupId, DeviceId owner, KeyCard card)
    {
        await using SqliteConnection connection = await database.OpenAsync();
        return await connection.ExecuteAsync(
            """
            INSERT INTO GroupKeyCards (GroupId, DeviceId, CreatedAt, Card) VALUES (@groupId, @owner, @CreatedAt, @json)
            ON CONFLICT (GroupId, DeviceId) DO UPDATE SET CreatedAt = excluded.CreatedAt, Card = excluded.Card WHERE excluded.CreatedAt > GroupKeyCards.CreatedAt;
            """,
            new { groupId, owner = owner.Value, card.CreatedAt, json = JsonSerializer.Serialize(card, PeerJson.Options) }) > 0;
    }

    private static Task<int> SaveWrapsAsync(SqliteConnection connection, string groupId, int epoch, IReadOnlyList<GroupKeyWrap> wraps, SqliteTransaction transaction) =>
        connection.ExecuteAsync(
            """
            INSERT OR REPLACE INTO GroupKeyWraps (GroupId, Epoch, DeviceId, CardAt, Ephemeral, Sealed)
            VALUES (@groupId, @epoch, @DeviceId, @CardAt, @Ephemeral, @Sealed);
            """,
            wraps.Select(w => new { groupId, epoch, w.DeviceId, w.CardAt, w.Ephemeral, w.Sealed }),
            transaction);

    private sealed class CommandRow
    {
        public string Kind { get; init; } = "";

        public string? Target { get; init; }

        public string? Text { get; init; }

        public long IssuedAt { get; init; }

        public byte[] AuthorKey { get; init; } = [];

        public byte[] Sig { get; init; } = [];

        public string? Prev { get; init; }
    }

    private sealed class WrapRow
    {
        public long Epoch { get; init; }

        public string DeviceId { get; init; } = "";

        public long CardAt { get; init; }

        public byte[] Ephemeral { get; init; } = [];

        public byte[] Sealed { get; init; } = [];
    }
}
