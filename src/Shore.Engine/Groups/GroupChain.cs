using System.Collections.Immutable;
using Shore.Core.Identity;
using Shore.Engine.Api;
using Shore.Engine.Chat;

namespace Shore.Engine.Groups;

/// <summary>
/// The commands of an encrypted group, one after another (docs/24-group-e2e.md §3), and who is in the group by them:
/// signed by its owners from the first on, so nobody has to believe the group server. The group's id is the hash of the
/// first, and each has the hash of the one before. Never changed: adding a command gives another chain.
/// </summary>
internal sealed class GroupChain
{
    private readonly string groupId;
    private readonly ImmutableList<Step> steps;

    private GroupChain(string groupId, ImmutableList<Step> steps)
    {
        this.groupId = groupId;
        this.steps = steps;
    }

    public int Length => steps.Count;

    /// <summary>Hash of the newest command.</summary>
    public string Head => steps[^1].Hash;

    /// <summary>Everyone in the group, also who is invited and has not come yet: they are given the key with the invitation.</summary>
    public ImmutableHashSet<DeviceId> Members => steps[^1].Members;

    /// <summary>The owner first, then co-owners.</summary>
    public ImmutableList<DeviceId> Owners => steps[^1].Owners;

    public string Name => steps[^1].Name;

    /// <summary>Who joins reads only what is written from then on.</summary>
    public bool NewFromJoin => steps[^1].NewFromJoin;

    /// <summary>The newest command that let in someone who may not read what was written before it.</summary>
    public int CutAt => steps[^1].CutAt;

    /// <summary>Every command but a decline, which changes nothing for members and does not concern them.</summary>
    public static bool Has(string kind) => kind != GroupCommandKinds.Decline;

    /// <summary>The id a group created with this command has.</summary>
    public static string IdOf(GroupCommandBody create) => GroupChatSignature.HashCommand("", create)[..32];

    /// <summary>Null when it does not create this group.</summary>
    public static GroupChain? Start(string groupId, GroupCommandBody create)
    {
        if (create is not { Kind: GroupCommandKinds.Create, Prev: "", Text: not null } || !Verify(groupId, create, out DeviceId author) || IdOf(create) != groupId)
        {
            return null;
        }

        return new GroupChain(groupId, [new Step(GroupChatSignature.HashCommand(groupId, create), [author], [author], create.Text, false, 0, 0)]);
    }

    /// <summary>With one more command; null when it does not follow ours, or its author may not give it.</summary>
    public GroupChain? Add(GroupCommandBody command)
    {
        Step now = steps[^1];
        if (command is not { Kind: not null, Prev: not null } || command.Prev != now.Hash || !Verify(groupId, command, out DeviceId author))
        {
            return null;
        }

        DeviceId target = default;
        if (command.Target is { } given && !DeviceId.TryParse(given, out target))
        {
            return null;
        }

        bool main = now.Owners[0] == author;
        bool owner = now.Owners.Contains(author);
        bool hasTarget = command.Target is not null;
        Step? next = command.Kind switch
        {
            GroupCommandKinds.Approve or GroupCommandKinds.Invite when owner && hasTarget => now with { Members = now.Members.Add(target) },
            GroupCommandKinds.Remove when owner && hasTarget && target != now.Owners[0] && (main || !now.Owners.Contains(target)) => Without(now, target),
            GroupCommandKinds.Leave when !main && now.Members.Contains(author) => Without(now, author),
            GroupCommandKinds.AddOwner when main && hasTarget && now.Members.Contains(target) && !now.Owners.Contains(target)
                && now.Owners.Count <= GroupService.MaxCoOwners => now with { Owners = now.Owners.Add(target) },
            GroupCommandKinds.RemoveOwner when main && hasTarget && target != author => now with { Owners = now.Owners.Remove(target) },
            GroupCommandKinds.Rename when owner && command.Text is not null => now with { Name = command.Text },
            GroupCommandKinds.History when owner => now with { NewFromJoin = command.Text == "join" },
            GroupCommandKinds.Close when main => now,
            _ => null,
        };
        if (next is null || next.Members.Count > GroupService.MaxMembers)
        {
            return null;
        }

        bool cut = next.Members.Count > now.Members.Count && now.NewFromJoin;
        return new GroupChain(groupId, steps.Add(next with
        {
            Hash = GroupChatSignature.HashCommand(groupId, command),
            RekeyAt = cut || next.Members.Count < now.Members.Count ? steps.Count : now.RekeyAt,
            CutAt = cut ? steps.Count : now.CutAt,
        }));
    }

    /// <summary>Place of the command with this hash; -1 when it is not one of ours.</summary>
    public int IndexOf(string hash) => steps.FindIndex(s => s.Hash == hash);

    /// <summary>Whether a key made at <paramref name="index"/> is still good to write with: nobody has gone since, or come who may not have it.</summary>
    public bool IsGood(int index) => index >= steps[^1].RekeyAt;

    public bool WasMember(DeviceId id) => steps.Any(s => s.Members.Contains(id));

    public bool WasMemberAt(int index, DeviceId id) => steps[index].Members.Contains(id);

    /// <summary>Who may have the key made at <paramref name="index"/>: everyone in the group until it was no longer good.</summary>
    public ImmutableHashSet<DeviceId> MayHave(int index)
    {
        int last = index;
        while (last + 1 < steps.Count && steps[last + 1].RekeyAt == steps[index].RekeyAt)
        {
            last++;
        }

        return steps[last].Members;
    }

    private static Step Without(Step now, DeviceId gone) => now with { Members = now.Members.Remove(gone), Owners = now.Owners.Remove(gone) };

    private static bool Verify(string groupId, GroupCommandBody command, out DeviceId author)
    {
        author = command.Key is { Length: > 0 } key ? DeviceId.FromSubjectPublicKeyInfo(key) : default;
        return GroupChatSignature.VerifyCommand(groupId, author, command);
    }

    /// <summary>The group after one command. <paramref name="RekeyAt"/>: the newest command after which older keys are no longer written with.</summary>
    private sealed record Step(
        string Hash, ImmutableHashSet<DeviceId> Members, ImmutableList<DeviceId> Owners, string Name, bool NewFromJoin, int RekeyAt, int CutAt);
}
