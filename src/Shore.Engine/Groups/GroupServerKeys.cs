using System.Collections.Concurrent;
using Shore.Core.Identity;
using Shore.Engine.Api;
using Shore.Engine.Chat;

namespace Shore.Engine.Groups;

/// <summary>
/// On a group server: the commands and sealed keys of its encrypted groups (docs/24-group-e2e.md), which it checks and
/// passes on but cannot open. Members check all of it again: nothing depends on this server being honest.
/// </summary>
public sealed class GroupServerKeys : IDisposable
{
    private readonly GroupKeyStore store;
    private readonly GroupStore groups;
    private readonly ConcurrentDictionary<string, GroupChain> chains = new();

    /// <summary>One change at a time: each command and key follows the one before it, and an answer has both as of one moment.</summary>
    private readonly SemaphoreSlim gate = new(1);

    public GroupServerKeys(GroupKeyStore store, GroupStore groups)
    {
        this.store = store;
        this.groups = groups;
        groups.GroupChanged += (_, change) =>
        {
            if (change is { After: null, Before: { } gone })
            {
                chains.TryRemove(gone.Id, out GroupChain? _);
            }
        };
    }

    public void Dispose() => gate.Dispose();

    /// <summary>Runs a command to an encrypted group with nothing else changing meanwhile.</summary>
    internal async Task<T> LockedAsync<T>(Func<Task<T>> run)
    {
        await gate.WaitAsync();
        try
        {
            return await run();
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Whether the command follows the newest we have. Within <see cref="LockedAsync"/>, like the next two.</summary>
    internal async Task<bool> IsNextAsync(string groupId, GroupCommandBody command) => (await ChainAsync(groupId))?.Head == command.Prev;

    /// <summary>Keeps the first command of a new group.</summary>
    internal async Task<bool> TryStartAsync(string groupId, GroupCommandBody create)
    {
        if (GroupChain.Start(groupId, create) is not { } chain)
        {
            return false;
        }

        await store.AddCommandAsync(groupId, 0, create);
        chains[groupId] = chain;
        return true;
    }

    /// <summary>Keeps the next command of a group; false when members would not take it.</summary>
    internal async Task<bool> TryAddAsync(string groupId, GroupCommandBody command)
    {
        if (await ChainAsync(groupId) is not { } chain || chain.Add(command) is not { } next)
        {
            return false;
        }

        await store.AddCommandAsync(groupId, chain.Length, command);
        chains[groupId] = next;
        return true;
    }

    internal async Task<bool> HasCardAsync(string groupId, DeviceId peer) => (await store.GetCardsAsync(groupId)).ContainsKey(peer);

    /// <summary>A checked card, of a member, of who asks to join or of who is invited.</summary>
    internal Task<bool> SaveCardAsync(string groupId, DeviceId owner, KeyCard card) => store.SaveCardAsync(groupId, owner, card);

    /// <summary>What a member does not have yet; null when the caller is not one, or the group is not encrypted.</summary>
    internal async Task<GroupKeysResponse?> GetAsync(DeviceId caller, string groupId, int after, int fromEpoch) => await LockedAsync(async () =>
    {
        if (!IsIn(caller, groupId, out Group group) || await ChainAsync(groupId) is not { } chain)
        {
            return null;
        }

        IReadOnlyDictionary<DeviceId, KeyCard> cards = await store.GetCardsAsync(groupId);
        IReadOnlyList<GroupEpochBody> epochs = await store.GetEpochsAsync(groupId);
        IReadOnlyDictionary<int, GroupKeyWrap> mine = await store.GetWrapsAsync(groupId, caller);
        List<GroupKeyNeed> waiting = [];
        for (int i = 0; i < epochs.Count; i++)
        {
            // The key before is in the next one, but where someone came who may not have it.
            if (i + 1 < epochs.Count && epochs[i + 1].Previous is not null)
            {
                continue;
            }

            IReadOnlyDictionary<string, long> holders = await store.GetHoldersAsync(groupId, epochs[i].Epoch);
            waiting.AddRange(chain.MayHave(chain.IndexOf(epochs[i].Head))
                .Where(m => chain.Members.Contains(m) && cards.TryGetValue(m, out KeyCard? card)
                    && (!holders.TryGetValue(m.Value, out long cardAt) || cardAt != card.CreatedAt))
                .Select(m => new GroupKeyNeed(m.Value, epochs[i].Epoch)));
        }

        return new GroupKeysResponse(
            chain.Length,
            await store.GetCommandsAsync(groupId, Math.Max(after, 0)),
            [.. cards.Where(c => chain.Members.Contains(c.Key) || group.IsOwner(caller)).Select(c => c.Value)],
            [.. epochs.Where(e => e.Epoch >= fromEpoch).Select(e => mine.TryGetValue(e.Epoch, out GroupKeyWrap? wrap) ? e with { Wraps = [wrap] } : e)],
            waiting);
    });

    /// <summary>
    /// A member's new key: the next one, made knowing the newest command, and only when the one we have is no longer good.
    /// One who is alone in the group may always start again: nobody could give them the key they lost.
    /// </summary>
    internal async Task<GroupCommandResult> AddEpochAsync(DeviceId caller, string groupId, GroupEpochBody epoch) => await LockedAsync(async () =>
    {
        if (!IsIn(caller, groupId, out _) || await ChainAsync(groupId) is not { } chain)
        {
            return GroupCommandResult.NotFound;
        }

        if (!GroupChatSignature.VerifyEpoch(groupId, epoch, out DeviceId author) || author != caller || !AreFor(chain, epoch.Wraps))
        {
            return GroupCommandResult.Invalid;
        }

        IReadOnlyList<GroupEpochBody> epochs = await store.GetEpochsAsync(groupId);
        if (epoch.Epoch != epochs.Count + 1 || epoch.Head != chain.Head
            || (epochs.Count > 0 && chain.IsGood(chain.IndexOf(epochs[^1].Head)) && chain.Members.Count > 1))
        {
            return GroupCommandResult.OutOfDate;
        }

        await store.AddEpochAsync(groupId, epoch);
        return GroupCommandResult.Done;
    });

    /// <summary>A key given to members who lack it. For someone who has it by now, it is let go.</summary>
    internal async Task<GroupCommandResult> AddWrapsAsync(DeviceId caller, string groupId, GroupWrapsBody body) => await LockedAsync(async () =>
    {
        if (!IsIn(caller, groupId, out _) || await ChainAsync(groupId) is not { } chain)
        {
            return GroupCommandResult.NotFound;
        }

        if (body.Wraps is null || !body.Wraps.All(w => w is { DeviceId: not null, Ephemeral.Length: > 0 and <= 200, Sealed.Length: GroupKeyCrypto.SealedBytes })
            || !AreFor(chain, body.Wraps) || !(await store.GetEpochsAsync(groupId)).Any(e => e.Epoch == body.Epoch))
        {
            return GroupCommandResult.Invalid;
        }

        IReadOnlyDictionary<string, long> holders = await store.GetHoldersAsync(groupId, body.Epoch);
        IReadOnlyDictionary<DeviceId, KeyCard> cards = await store.GetCardsAsync(groupId);
        await store.SaveWrapsAsync(groupId, body.Epoch,
        [
            .. body.Wraps.Where(w => cards.TryGetValue(DeviceId.Parse(w.DeviceId), out KeyCard? card) && card.CreatedAt == w.CardAt
                && (!holders.TryGetValue(w.DeviceId, out long cardAt) || cardAt != w.CardAt)),
        ]);
        return GroupCommandResult.Done;
    });

    /// <summary>A member's own card, e.g. after restoring a backup from before it had one.</summary>
    internal async Task<GroupCommandResult> HandleCardAsync(DeviceId caller, string groupId, KeyCard card) =>
        !IsIn(caller, groupId, out _) ? GroupCommandResult.NotFound
        : !GroupChatSignature.VerifyCard(caller, card) ? GroupCommandResult.Invalid
        : await store.SaveCardAsync(groupId, caller, card) ? GroupCommandResult.Done : GroupCommandResult.OutOfDate;

    private bool IsIn(DeviceId caller, string groupId, out Group group)
    {
        group = groups.Get(groupId)!;
        return group is { Role: GroupRole.Host, Encrypted: true } && groups.IsMember(groupId, caller);
    }

    private static bool AreFor(GroupChain chain, IReadOnlyList<GroupKeyWrap> wraps) =>
        wraps.All(w => DeviceId.TryParse(w.DeviceId, out DeviceId id) && chain.Members.Contains(id))
        && wraps.Select(w => w.DeviceId).Distinct().Count() == wraps.Count;

    private async Task<GroupChain?> ChainAsync(string groupId)
    {
        if (!chains.TryGetValue(groupId, out GroupChain? chain) && await store.LoadChainAsync(groupId) is { } loaded)
        {
            chains[groupId] = chain = loaded;
        }

        return chain;
    }
}
