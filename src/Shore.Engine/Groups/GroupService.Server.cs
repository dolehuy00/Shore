using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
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
    public async Task<Group> CreateOnServerAsync(DeviceId server, IPEndPoint? endpoint, string name, CancellationToken cancellationToken = default)
    {
        EnsureEnabled();
        name = ValidName(name);
        if (store.GetAll().Count(g => g.Role != GroupRole.Host) >= MaxJoined)
        {
            throw new InvalidOperationException(L.F("Mỗi máy tham gia được tối đa {0} nhóm.", MaxJoined));
        }

        string groupId = Guid.NewGuid().ToString("N");
        GroupCommandBody command = Sign(groupId, GroupCommandKinds.Create, null, name) with { AuthorName = device.DisplayName };
        Func<Uri, HttpRequestMessage> create = b => new HttpRequestMessage(HttpMethod.Post, new Uri(b, $"groups/{groupId}/commands")) { Content = JsonContent.Create(command) };
        await SendCommandAsync(() => endpoint is null
            ? client.SendAsync(server, create, RequestTimeout, cancellationToken)
            : client.SendAsync(server, endpoint, create, RequestTimeout, cancellationToken));

        // The first answer to our poll brings the server's own entry and its signed list.
        var group = new Group(
            groupId, name, server, GroupRole.Member, [new GroupMember(server, "", true), new GroupMember(device.DeviceId, device.DisplayName, false)],
            Owners: [device.DeviceId]);
        await store.SaveAsync(group, cancellationToken);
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
    private async Task CommandAsync(Group group, string kind, DeviceId? target = null, string? text = null)
    {
        GroupCommandBody command = Sign(group.Id, kind, target?.Value, text);
        await SendCommandAsync(() => client.SendAsync(
            group.HostId,
            b => new HttpRequestMessage(HttpMethod.Post, new Uri(b, $"groups/{group.Id}/commands")) { Content = JsonContent.Create(command) },
            RequestTimeout,
            CancellationToken.None));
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

    /// <exception cref="InvalidOperationException">What the group server answered, for the user.</exception>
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
        catch (PeerApiException ex)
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
    private GroupCommandBody Sign(string groupId, string kind, string? target, string? text)
    {
        long issuedAt;
        lock (gate)
        {
            issuedAt = lastIssued = Math.Max(timeProvider.GetUtcNow().ToUnixTimeMilliseconds(), lastIssued + 1);
        }

        X509Certificate2 certificate = engine.Identity.Certificate;
        var command = new GroupCommandBody(kind, target, text, issuedAt, certificate.PublicKey.ExportSubjectPublicKeyInfo(), []);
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
    internal async Task<GroupCommandResult> HandleCommandAsync(DeviceId caller, string groupId, GroupCommandBody command)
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

        if (!group.IsOwner(caller))
        {
            return GroupCommandResult.NotOwner;
        }

        bool main = group.Owners![0] == caller;
        bool hasTarget = command.Target is not null;
        (GroupCommandResult Check, Func<Task>? Apply) decision = command.Kind switch
        {
            GroupCommandKinds.Approve when hasTarget => store.GetRequest(groupId, target) is not { } request ? (GroupCommandResult.NotFound, null)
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
                : group.Members.Count >= MaxMembers ? (GroupCommandResult.Full, null)
                : (GroupCommandResult.Done, () => store.SaveRequestAsync(new JoinRequest(
                    groupId, target, NameOrShort(command.Text, target), "", null, JoinRequestState.Invited,
                    store.GetRequest(groupId, target)?.DeclinedCount ?? 0, timeProvider.GetUtcNow()))),
            GroupCommandKinds.Remove when hasTarget => target == group.Owners[0] || target == device.DeviceId || (group.IsOwner(target) && !main)
                ? (GroupCommandResult.NotOwner, null)
                : (GroupCommandResult.Done, async () =>
                {
                    await store.SaveAsync(group with
                    {
                        Members = [.. group.Members.Where(m => m.DeviceId != target)], Owners = [.. group.Owners.Where(o => o != target)],
                    });
                    await store.RemoveRequestAsync(groupId, target);
                    await SignRosterAsync(groupId);
                    Bump(groupId);
                }),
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

        if (!await store.TryLogCommandAsync(groupId, caller, command))
        {
            return GroupCommandResult.Invalid;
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

        if (!await store.TryLogCommandAsync(groupId, caller, command))
        {
            return GroupCommandResult.Invalid;
        }

        var group = new Group(
            groupId, name, device.DeviceId, GroupRole.Host,
            [new GroupMember(device.DeviceId, device.DisplayName, true), new GroupMember(caller, NameOrShort(command.AuthorName, caller), false)],
            Owners: [caller]);
        await store.SaveAsync(group);
        await SignRosterAsync(groupId);
        logger.LogInformation("Group {Group} ({Name}) created by {Owner}", groupId, name, caller);
        return GroupCommandResult.Done;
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
