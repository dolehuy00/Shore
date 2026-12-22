using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Shore.Core.Discovery;
using Shore.Core.Identity;
using Shore.Core.Localization;
using Shore.Engine.Api;
using Shore.Engine.Chat;

namespace Shore.Engine.Groups;

public enum GroupCommandResult
{
    Done,
    NotFound,
    NotOwner,
    Invalid,

    /// <summary>A group with that id is here, or was.</summary>
    Exists,

    /// <summary>Too many groups, members or co-owners.</summary>
    Full,

    /// <summary>In an encrypted group: made without knowing the newest command or key (docs/24-group-e2e.md §3).</summary>
    OutOfDate,
}

public sealed partial class GroupService
{
    // ───────────── Groups on a group server (docs/23-group-server.md §5.2) ─────────────

    /// <summary>Groups one group server keeps; and at most <see cref="MaxHosted"/> created by any one device.</summary>
    public const int MaxServerGroups = 500;

    /// <summary>Co-owners besides the owner (§9 Q2).</summary>
    public const int MaxCoOwners = 2;

    /// <summary>Owner side: join requests waiting in our groups on a group server, as the server last told us.</summary>
    private readonly Dictionary<string, IReadOnlyList<JoinRequest>> ownerRequests = [];

    private long lastIssued;

    /// <summary>We may approve, invite, remove and rename: the Host of the group, or an owner of it on a group server.</summary>
    public bool CanManage(string groupId) =>
        store.Get(groupId) is { } group && (group.Role == GroupRole.Host || (group.Role == GroupRole.Member && group.IsOwner(device.DeviceId)));

    /// <summary>We are the owner (not a co-owner) of a group on a group server: we alone close it and choose co-owners.</summary>
    public bool IsMainOwner(string groupId) => store.Get(groupId) is { IsOnServer: true } group && group.Owners![0] == device.DeviceId;

    /// <summary>Join requests to show: ours as Host, or those waiting in a group on a group server that we own.</summary>
    public IReadOnlyList<JoinRequest> GetRequests(string groupId)
    {
        if (Owned(groupId) is null)
        {
            return store.GetRequests(groupId);
        }

        lock (gate)
        {
            return ownerRequests.GetValueOrDefault(groupId) ?? [];
        }
    }

    /// <summary>Creates a group on the group server <paramref name="server"/>, found at <paramref name="endpoint"/> when given; we own it.</summary>
    /// <exception cref="InvalidOperationException">With a message for the user.</exception>
    public Task<Group> CreateOnServerAsync(DeviceId server, IPEndPoint? endpoint, string name, CancellationToken cancellationToken = default) =>
        CreateOnServerAsync(server, endpoint, name, encrypted: false, cancellationToken);

    /// <param name="encrypted">The server cannot read it (docs/24-group-e2e.md). Not offered to users before messages and files are (§11).</param>
    internal async Task<Group> CreateOnServerAsync(DeviceId server, IPEndPoint? endpoint, string name, bool encrypted, CancellationToken cancellationToken)
    {
        EnsureEnabled();
        name = ValidName(name);
        if (store.GetAll().Count(g => g.Role != GroupRole.Host) >= MaxJoined)
        {
            throw new InvalidOperationException(L.F("Mỗi máy tham gia được tối đa {0} nhóm.", MaxJoined));
        }

        string groupId = Guid.NewGuid().ToString("N");
        GroupCommandBody command = Sign(groupId, GroupCommandKinds.Create, null, name, encrypted ? "" : null) with { AuthorName = device.DisplayName };
        if (encrypted)
        {
            groupId = GroupChain.IdOf(command);
            command = command with { Card = engine.EncryptionKey.Card };
        }

        Func<Uri, HttpRequestMessage> create = b => new HttpRequestMessage(HttpMethod.Post, new Uri(b, $"groups/{groupId}/commands")) { Content = JsonContent.Create(command) };
        await SendCommandAsync(() => endpoint is null
            ? client.SendAsync(server, create, RequestTimeout, cancellationToken)
            : client.SendAsync(server, endpoint, create, RequestTimeout, cancellationToken));

        // The first answer to our poll brings the server's own entry and its signed list.
        var group = new Group(
            groupId, name, server, GroupRole.Member, [new GroupMember(server, "", true), new GroupMember(device.DeviceId, device.DisplayName, false)],
            Owners: [device.DeviceId], Encrypted: encrypted);
        if (encrypted)
        {
            await keys.TookAsync(groupId, command);
        }

        await store.SaveAsync(group, cancellationToken);
        if (encrypted)
        {
            await ShareKeyAsync(group);
        }

        logger.LogInformation("Group {Group} ({Name}) created on group server {Server}", groupId, name, server);
        return group;
    }

    /// <summary>Makes <paramref name="peer"/>, a member, a co-owner of our group on a group server.</summary>
    public Task AddCoOwnerAsync(string groupId, DeviceId peer) => CommandAsync(MainOwned(groupId), GroupCommandKinds.AddOwner, peer);

    public Task RemoveCoOwnerAsync(string groupId, DeviceId peer) => CommandAsync(MainOwned(groupId), GroupCommandKinds.RemoveOwner, peer);

    /// <summary>Whether who joins our group on a group server sees only what is written from then on (§9 Q3); owner and co-owners.</summary>
    public async Task SetNewFromJoinAsync(string groupId, bool fromJoin)
    {
        if (Owned(groupId) is { } group && group.NewFromJoin != fromJoin)
        {
            await CommandAsync(group, GroupCommandKinds.History, text: fromJoin ? "join" : "all");
        }
    }

    /// <summary>A group on a group server that we own or co-own; null for any other.</summary>
    private Group? Owned(string groupId) =>
        store.Get(groupId) is { Role: GroupRole.Member, IsOnServer: true } group && group.IsOwner(device.DeviceId) ? group : null;

    private Group MainOwned(string groupId) =>
        Owned(groupId) is { } group && group.Owners![0] == device.DeviceId ? group : throw new InvalidOperationException(L.T("Chỉ chủ nhóm làm được việc này."));

    /// <summary>Gives the group server a command signed by us; on approve or decline, the request goes from our list at once.</summary>
    /// <param name="card">Inviting into an encrypted group: the key card of who is invited.</param>
    private async Task CommandAsync(Group group, string kind, DeviceId? target = null, string? text = null, KeyCard? card = null)
    {
        if (group.Encrypted && GroupChain.Has(kind))
        {
            await NextCommandAsync(group, kind, target, text, card);
        }
        else
        {
            await SendCommandAsync(group, Sign(group.Id, kind, target?.Value, text));
        }

        if (kind is GroupCommandKinds.Approve or GroupCommandKinds.Decline && target is { } peer)
        {
            lock (gate)
            {
                if (ownerRequests.TryGetValue(group.Id, out IReadOnlyList<JoinRequest>? waiting))
                {
                    ownerRequests[group.Id] = [.. waiting.Where(r => r.PeerId != peer)];
                }
            }

            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>
    /// In an encrypted group (docs/24-group-e2e.md §3), the command follows the newest one: when another owner's came
    /// first, we get it and sign ours again. Whoever it lets in is then given the key, or a new one made without who is gone.
    /// </summary>
    private async Task NextCommandAsync(Group group, string kind, DeviceId? target, string? text, KeyCard? card)
    {
        for (int attempt = 0; ; attempt++)
        {
            if (attempt > 0 || await keys.GetChainAsync(group.Id) is null)
            {
                await SyncKeysAsync(group);
            }

            if (keys.GetStatus(group.Id) == GroupKeyStatus.Tampered || await keys.GetChainAsync(group.Id) is not { } chain)
            {
                throw new InvalidOperationException(L.T("Máy chủ nhóm đưa danh sách thành viên không đúng chữ ký của chủ nhóm."));
            }

            GroupCommandBody command = Sign(group.Id, kind, target?.Value, text, chain.Head) with { Card = card };
            try
            {
                await SendCommandAsync(group, command);
            }
            catch (PeerApiException ex) when (ex.Code == ApiErrorCodes.OutOfDate)
            {
                if (attempt + 1 < GroupKeys.Attempts)
                {
                    continue;
                }

                throw new InvalidOperationException(L.T("Máy chủ nhóm không nhận lệnh này."));
            }

            await keys.TookAsync(group.Id, command);
            break;
        }

        if (kind is GroupCommandKinds.Approve or GroupCommandKinds.Invite or GroupCommandKinds.Remove)
        {
            await ShareKeyAsync(group);
        }
    }

    /// <summary>
    /// After who is in an encrypted group changed: a new key when the old one is no longer good, and the key for whoever
    /// lacks it. When this fails, any member who syncs next does it.
    /// </summary>
    private async Task ShareKeyAsync(Group group)
    {
        try
        {
            await keys.GetKeyAsync(group.Id, group.HostId);
            await keys.SyncAsync(group.Id, group.HostId);
        }
        catch (Exception ex) when (ex is PeerUnreachableException or PeerApiException or HttpRequestException or JsonException)
        {
            logger.LogDebug(ex, "Giving out the key of group {Group} failed", group.Id);
        }
    }

    /// <exception cref="InvalidOperationException">With a message for the user.</exception>
    private async Task SyncKeysAsync(Group group)
    {
        try
        {
            await keys.SyncAsync(group.Id, group.HostId);
        }
        catch (PeerUnreachableException)
        {
            throw new InvalidOperationException(L.T("Máy chủ nhóm đang offline."));
        }
        catch (PeerApiException)
        {
            throw new InvalidOperationException(L.T("Nhóm này không còn."));
        }
    }

    /// <summary>
    /// What the server says of an encrypted group, as far as its owners' commands agree (docs/24-group-e2e.md §3): nobody
    /// else is in it, and they say who its owners are, and its name.
    /// </summary>
    /// <param name="sure">We have just asked for the commands: someone who is in none of them, no owner let in.</param>
    private async Task<Group> CheckedAsync(Group group, bool sure)
    {
        if (!group.Encrypted)
        {
            return group;
        }

        GroupChain? chain = await keys.GetChainAsync(group.Id);
        if (sure && group.Members.Any(m => m.DeviceId != group.HostId && chain?.WasMember(m.DeviceId) != true))
        {
            keys.MarkTampered(group.Id);
        }

        List<GroupMember> members =
        [
            .. group.Members.Where(m => m.DeviceId == group.HostId || m.DeviceId == device.DeviceId || chain?.Members.Contains(m.DeviceId) == true)
                .Select(m => m with { IsHost = m.DeviceId == group.HostId }),
        ];
        return chain is null ? group with { Members = members }
            : group with { Members = members, Owners = chain.Owners, Name = ValidName(chain.Name, fallback: true), NewFromJoin = chain.NewFromJoin };
    }

    private Task SendCommandAsync(Group group, GroupCommandBody command) => SendCommandAsync(() => client.SendAsync(
        group.HostId,
        b => new HttpRequestMessage(HttpMethod.Post, new Uri(b, $"groups/{group.Id}/commands")) { Content = JsonContent.Create(command) },
        RequestTimeout,
        CancellationToken.None));

    /// <exception cref="InvalidOperationException">What the group server answered, for the user.</exception>
    /// <exception cref="PeerApiException">In an encrypted group, another command came first (<see cref="ApiErrorCodes.OutOfDate"/>).</exception>
    private static async Task SendCommandAsync(Func<Task<HttpResponseMessage>> send)
    {
        try
        {
            using HttpResponseMessage response = await send();
            await PeerClient.EnsureSuccessAsync(response, CancellationToken.None);
        }
        catch (PeerUnreachableException)
        {
            throw new InvalidOperationException(L.T("Máy chủ nhóm đang offline."));
        }
        catch (PeerApiException ex) when (ex.Code != ApiErrorCodes.OutOfDate)
        {
            throw new InvalidOperationException(ex.Code switch
            {
                ApiErrorCodes.NotOwner => L.T("Bạn không còn quản trị nhóm này."),
                ApiErrorCodes.NotFound => L.T("Nhóm này không còn."),
                ApiErrorCodes.Busy => L.T("Đã tới giới hạn của máy chủ nhóm (số nhóm, thành viên hay chủ nhóm phụ)."),
                _ => L.T("Máy chủ nhóm không nhận lệnh này."),
            });
        }
    }

    /// <summary>A command signed with our device key; its time is always after our last one.</summary>
    /// <param name="prev">In an encrypted group, the hash of the command before it.</param>
    private GroupCommandBody Sign(string groupId, string kind, string? target, string? text, string? prev = null)
    {
        long issuedAt;
        lock (gate)
        {
            issuedAt = lastIssued = Math.Max(timeProvider.GetUtcNow().ToUnixTimeMilliseconds(), lastIssued + 1);
        }

        X509Certificate2 certificate = engine.Identity.Certificate;
        var command = new GroupCommandBody(kind, target, text, issuedAt, certificate.PublicKey.ExportSubjectPublicKeyInfo(), [], Prev: prev);
        using ECDsa key = certificate.GetECDsaPrivateKey()!;
        return command with { Sig = GroupChatSignature.SignCommand(key, groupId, device.DeviceId, command) };
    }

    /// <summary>Owner side: the join requests the server says are waiting; those new to us are announced like a Host's.</summary>
    private void TakeRequests(string groupId, GroupStateResponse state)
    {
        List<JoinRequest> waiting = [];
        foreach (GroupRequestEntry entry in (state.Requests ?? []).Take(MaxPendingPerGroup))
        {
            if (DeviceId.TryParse(entry.DeviceId, out DeviceId peer))
            {
                waiting.Add(new JoinRequest(
                    groupId, peer, entry.Name.Length > PresenceCodec.MaxNameLength ? entry.Name[..PresenceCodec.MaxNameLength] : entry.Name,
                    entry.Host, entry.Note, JoinRequestState.Pending, 0, entry.RequestedAt));
            }
        }

        List<JoinRequest> added;
        bool changed;
        lock (gate)
        {
            IReadOnlyList<JoinRequest> before = ownerRequests.GetValueOrDefault(groupId) ?? [];
            added = [.. waiting.Where(r => !before.Any(b => b.PeerId == r.PeerId))];
            changed = added.Count > 0 || before.Count != waiting.Count;
            ownerRequests[groupId] = waiting;
        }

        foreach (JoinRequest request in added)
        {
            JoinRequested?.Invoke(this, request);
        }

        if (changed)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    // ───────────── On the group server ─────────────

    /// <summary>
    /// An owner's command (docs/23-group-server.md §5.2): checked against the caller's own key and the group's owners,
    /// kept in the record of commands, then carried out. Co-owners may do everything but close the group and choose
    /// co-owners; nobody removes the owner.
    /// </summary>
    internal Task<GroupCommandResult> HandleCommandAsync(DeviceId caller, string groupId, GroupCommandBody command) =>
        command.Prev is null ? RunCommandAsync(caller, groupId, command) : serverKeys.LockedAsync(() => RunCommandAsync(caller, groupId, command));

    private async Task<GroupCommandResult> RunCommandAsync(DeviceId caller, string groupId, GroupCommandBody command)
    {
        if (!IsEnabled || !options.IsGroupServer || !PresenceCodec.IsValidGroupId(groupId))
        {
            return GroupCommandResult.NotFound;
        }

        DeviceId target = default;
        if (command.Kind is not { Length: > 0 } || command.Text is { Length: > 255 } || command.AuthorName is { Length: > PresenceCodec.MaxNameLength }
            || (command.Target is { } given && !DeviceId.TryParse(given, out target))
            || !GroupChatSignature.VerifyCommand(groupId, caller, command))
        {
            return GroupCommandResult.Invalid;
        }

        if (command.Kind == GroupCommandKinds.Create)
        {
            return await CreateForAsync(caller, groupId, command);
        }

        if (store.Get(groupId) is not { Role: GroupRole.Host, IsOnServer: true } group)
        {
            return GroupCommandResult.NotFound;
        }

        if (!group.IsOwner(caller) && !(command.Kind == GroupCommandKinds.Leave && group.Encrypted && group.Contains(caller)))
        {
            return GroupCommandResult.NotOwner;
        }

        // Members of an encrypted group take only commands that follow each other (docs/24-group-e2e.md §3).
        if ((command.Prev is not null) != (group.Encrypted && GroupChain.Has(command.Kind)))
        {
            return GroupCommandResult.Invalid;
        }

        if (command.Prev is not null && !await serverKeys.IsNextAsync(groupId, command))
        {
            return GroupCommandResult.OutOfDate;
        }

        bool main = group.Owners![0] == caller;
        bool hasTarget = command.Target is not null;
        (GroupCommandResult Check, Func<Task>? Apply) decision = command.Kind switch
        {
            GroupCommandKinds.Approve when hasTarget => store.GetRequest(groupId, target) is not { } request ? (GroupCommandResult.NotFound, null)
                : group.Encrypted && !await serverKeys.HasCardAsync(groupId, target) ? (GroupCommandResult.Invalid, null)
                : group.Members.Count >= MaxMembers ? (GroupCommandResult.Full, null)
                : (GroupCommandResult.Done, () => AddMemberAsync(group, target, request.Name)),
            GroupCommandKinds.Decline when hasTarget => store.GetRequest(groupId, target) is not { } request ? (GroupCommandResult.NotFound, null)
                : (GroupCommandResult.Done, async () =>
                {
                    await store.SaveRequestAsync(request with
                    {
                        State = JoinRequestState.Declined, DeclinedCount = request.DeclinedCount + 1, RequestedAt = timeProvider.GetUtcNow(),
                    });
                    Bump(groupId);
                }),
            GroupCommandKinds.Invite when hasTarget => group.Contains(target) ? (GroupCommandResult.Done, null)
                : group.Encrypted && !GroupChatSignature.VerifyCard(target, command.Card) ? (GroupCommandResult.Invalid, null)
                : group.Members.Count >= MaxMembers ? (GroupCommandResult.Full, null)
                // Already asking: into an encrypted group they are told before we are, and may be quicker.
                : store.GetRequest(groupId, target) is { State: JoinRequestState.Pending } asking
                    ? (GroupCommandResult.Done, () => AddMemberAsync(group, target, asking.Name))
                : (GroupCommandResult.Done, () => store.SaveRequestAsync(new JoinRequest(
                    groupId, target, NameOrShort(command.Text, target), "", null, JoinRequestState.Invited,
                    store.GetRequest(groupId, target)?.DeclinedCount ?? 0, timeProvider.GetUtcNow()))),
            GroupCommandKinds.Remove when hasTarget => target == group.Owners[0] || target == device.DeviceId || (group.IsOwner(target) && !main)
                ? (GroupCommandResult.NotOwner, null)
                : (GroupCommandResult.Done, () => TakeOutAsync(group, target)),
            GroupCommandKinds.Leave when group.Encrypted => main ? (GroupCommandResult.NotOwner, null)
                : (GroupCommandResult.Done, () => TakeOutAsync(group, caller)),
            GroupCommandKinds.Rename => TryName(command.Text) is not { } name ? (GroupCommandResult.Invalid, null)
                : (GroupCommandResult.Done, async () =>
                {
                    await store.SaveAsync(group with { Name = name });
                    await SignRosterAsync(groupId);
                    Bump(groupId);
                }),
            GroupCommandKinds.History => command.Text is not ("all" or "join") ? (GroupCommandResult.Invalid, null)
                : (GroupCommandResult.Done, async () =>
                {
                    await store.SaveAsync(group with { NewFromJoin = command.Text == "join" });
                    Bump(groupId);
                }),
            GroupCommandKinds.Close => !main ? (GroupCommandResult.NotOwner, null)
                : (GroupCommandResult.Done, async () =>
                {
                    await store.RemoveAsync(groupId);
                    Bump(groupId);
                }),
            GroupCommandKinds.AddOwner when hasTarget => !main ? (GroupCommandResult.NotOwner, null)
                : !group.Contains(target) || target == device.DeviceId || group.IsOwner(target) ? (GroupCommandResult.Invalid, null)
                : group.Owners.Count > MaxCoOwners ? (GroupCommandResult.Full, null)
                : (GroupCommandResult.Done, () => SaveOwnersAsync(group, [.. group.Owners, target])),
            GroupCommandKinds.RemoveOwner when hasTarget => !main ? (GroupCommandResult.NotOwner, null)
                : target == caller || !group.IsOwner(target) ? (GroupCommandResult.Invalid, null)
                : (GroupCommandResult.Done, () => SaveOwnersAsync(group, [.. group.Owners.Where(o => o != target)])),
            _ => (GroupCommandResult.Invalid, null),
        };

        if (decision.Check != GroupCommandResult.Done)
        {
            return decision.Check;
        }

        if (!(command.Prev is null ? await store.TryLogCommandAsync(groupId, caller, command) : await serverKeys.TryAddAsync(groupId, command)))
        {
            return GroupCommandResult.Invalid;
        }

        if (command is { Prev: not null, Kind: GroupCommandKinds.Invite, Card: { } card })
        {
            await serverKeys.SaveCardAsync(groupId, target, card);
        }

        logger.LogInformation("Group {Group}: {Owner} gave {Kind} {Target}", groupId, caller, command.Kind, command.Target);
        if (decision.Apply is not null)
        {
            await decision.Apply();
        }

        return GroupCommandResult.Done;
    }

    private async Task<GroupCommandResult> CreateForAsync(DeviceId caller, string groupId, GroupCommandBody command)
    {
        if (TryName(command.Text) is not { } name)
        {
            return GroupCommandResult.Invalid;
        }

        if (store.Get(groupId) is not null || await store.HasCommandsAsync(groupId))
        {
            return GroupCommandResult.Exists;
        }

        IReadOnlyList<Group> all = store.GetAll();
        if (all.Count(g => g.Role == GroupRole.Host) >= MaxServerGroups || all.Count(g => g.IsOnServer && g.Owners![0] == caller) >= MaxHosted)
        {
            return GroupCommandResult.Full;
        }

        bool encrypted = command.Prev is not null;
        if (encrypted && !GroupChatSignature.VerifyCard(caller, command.Card))
        {
            return GroupCommandResult.Invalid;
        }

        if (!(encrypted ? await serverKeys.TryStartAsync(groupId, command) : await store.TryLogCommandAsync(groupId, caller, command)))
        {
            return GroupCommandResult.Invalid;
        }

        if (encrypted)
        {
            await serverKeys.SaveCardAsync(groupId, caller, command.Card!);
        }

        var group = new Group(
            groupId, name, device.DeviceId, GroupRole.Host,
            [new GroupMember(device.DeviceId, device.DisplayName, true), new GroupMember(caller, NameOrShort(command.AuthorName, caller), false)],
            Owners: [caller], Encrypted: encrypted);
        await store.SaveAsync(group);
        await SignRosterAsync(groupId);
        logger.LogInformation("Group {Group} ({Name}) created by {Owner}", groupId, name, caller);
        return GroupCommandResult.Done;
    }

    /// <summary>A new key of an encrypted group: members hear of it with their next answer, which comes now.</summary>
    internal async Task<GroupCommandResult> HandleEpochAsync(DeviceId caller, string groupId, GroupEpochBody epoch) =>
        Told(groupId, await serverKeys.AddEpochAsync(caller, groupId, epoch));

    internal async Task<GroupCommandResult> HandleWrapsAsync(DeviceId caller, string groupId, GroupWrapsBody body) =>
        Told(groupId, await serverKeys.AddWrapsAsync(caller, groupId, body));

    internal async Task<GroupCommandResult> HandleCardAsync(DeviceId caller, string groupId, KeyCard card) =>
        Told(groupId, await serverKeys.HandleCardAsync(caller, groupId, card));

    private GroupCommandResult Told(string groupId, GroupCommandResult result)
    {
        if (result == GroupCommandResult.Done)
        {
            Bump(groupId);
        }

        return result;
    }

    private async Task TakeOutAsync(Group group, DeviceId member)
    {
        await store.SaveAsync(group with
        {
            Members = [.. group.Members.Where(m => m.DeviceId != member)], Owners = [.. group.Owners!.Where(o => o != member)],
        });
        await store.RemoveRequestAsync(group.Id, member);
        await SignRosterAsync(group.Id);
        Bump(group.Id);
    }

    private async Task SaveOwnersAsync(Group group, IReadOnlyList<DeviceId> owners)
    {
        await store.SaveAsync(group with { Owners = owners });
        await SignRosterAsync(group.Id);
        Bump(group.Id);
    }

    private static string? TryName(string? name) =>
        new string([.. (name ?? "").Where(c => !char.IsControl(c))]).Trim() is { Length: > 0 and <= PresenceCodec.MaxGroupNameLength } cleaned ? cleaned : null;

    private static string NameOrShort(string? name, DeviceId id) =>
        name?.Trim() is { Length: > 0 } given ? given.Length > PresenceCodec.MaxNameLength ? given[..PresenceCodec.MaxNameLength] : given : id.ShortForm;
}
