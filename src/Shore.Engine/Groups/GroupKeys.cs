using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Logging;
using Shore.Core.Identity;
using Shore.Engine.Api;
using Shore.Engine.Chat;

namespace Shore.Engine.Groups;

public enum GroupKeyStatus
{
    /// <summary>We have the newest key, or there is none yet.</summary>
    Ready,

    /// <summary>No member who has the key has given it to us yet: one does when it is next online.</summary>
    NoKey,

    /// <summary>The group server gave something its members did not sign, or left something out.</summary>
    Tampered,
}

/// <summary>The key to write with now.</summary>
internal sealed record GroupKey(int Epoch, byte[] Secret);

/// <summary>
/// A member's side of encrypted groups on a group server (docs/24-group-e2e.md §3, §4). It asks the server for the group's
/// commands and keys, believes only what members signed, gives the key to members who lack it, and makes a new one once
/// someone has gone. Commands are kept, so the server cannot take one back later; keys are asked for again after a start.
/// </summary>
public sealed class GroupKeys : IDisposable
{
    /// <summary>Someone else's command or key came first: this often, get it and try again.</summary>
    public const int Attempts = 5;

    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);

    private readonly GroupKeyStore store;
    private readonly GroupStore groups;
    private readonly PeerClient client;
    private readonly ShoreEngine engine;
    private readonly ILogger<GroupKeys> logger;
    private readonly ConcurrentDictionary<string, State> states = new();

    public GroupKeys(GroupKeyStore store, GroupStore groups, PeerClient client, ShoreEngine engine, ILogger<GroupKeys> logger)
    {
        this.store = store;
        this.groups = groups;
        this.client = client;
        this.engine = engine;
        this.logger = logger;
        groups.GroupChanged += (_, change) =>
        {
            if (change is { After: null, Before: { } gone })
            {
                states.TryRemove(gone.Id, out State? _);
            }
        };
    }

    private DeviceId Me => engine.Identity.DeviceId;

    public void Dispose()
    {
        foreach (State state in states.Values)
        {
            state.Gate.Dispose();
        }
    }

    public GroupKeyStatus GetStatus(string groupId) => states.TryGetValue(groupId, out State? state) ? state.Status : GroupKeyStatus.Ready;

    /// <summary>The server's member list has someone no owner let in.</summary>
    internal void MarkTampered(string groupId)
    {
        logger.LogWarning("The server of group {Group} names a member no owner let in", groupId);
        StateOf(groupId).Status = GroupKeyStatus.Tampered;
    }

    /// <summary>The group's commands as we know them, without asking; null when we have none.</summary>
    internal Task<GroupChain?> GetChainAsync(string groupId) => LockedAsync(groupId, state => Task.FromResult(state.Chain));

    /// <summary>The card of someone in the group or, for its owners, of who asks to join; null when the server has none.</summary>
    internal Task<KeyCard?> GetCardAsync(string groupId, DeviceId peer) => LockedAsync(groupId, state => Task.FromResult(state.Cards.GetValueOrDefault(peer)));

    /// <summary>Gets what is new from the server, checks it, and gives keys to members who lack one we have.</summary>
    internal Task SyncAsync(string groupId, DeviceId server, CancellationToken cancellationToken = default) => LockedAsync(groupId, async state =>
    {
        await SyncAsync(groupId, server, state, cancellationToken);
        return true;
    });

    /// <summary>Our own command, which the server took.</summary>
    internal Task TookAsync(string groupId, GroupCommandBody command) => LockedAsync(groupId, async state =>
    {
        await AddCommandAsync(groupId, state, command);
        return true;
    });

    /// <summary>
    /// The key to write with now, made first when someone has gone since the last one. Null when we may not write yet:
    /// nobody has given us the key, or the server hides something.
    /// </summary>
    internal Task<GroupKey?> GetKeyAsync(string groupId, DeviceId server, CancellationToken cancellationToken = default) => LockedAsync<GroupKey?>(groupId, async state =>
    {
        for (int attempt = 0; attempt < Attempts; attempt++)
        {
            if (attempt > 0 || !state.Synced)
            {
                await SyncAsync(groupId, server, state, cancellationToken);
            }

            if (state.Status == GroupKeyStatus.Tampered || state.Chain is not { } chain || !chain.Members.Contains(Me))
            {
                return null;
            }

            int last = state.Epochs.Count;
            if (last > 0 && chain.IsGood(chain.IndexOf(state.Epochs[^1].Head)))
            {
                if (state.Secrets.TryGetValue(last, out byte[]? secret))
                {
                    return new GroupKey(last, secret);
                }

                if (chain.Members.Count > 1)
                {
                    return null;
                }
            }

            GroupEpochBody epoch = Create(groupId, state, chain, out byte[] key);
            if (await PostAsync(groupId, server, "keys", epoch, cancellationToken))
            {
                state.Epochs.Add(epoch with { Wraps = [] });
                state.Secrets[epoch.Epoch] = key;
                state.Status = GroupKeyStatus.Ready;
                logger.LogInformation("Group {Group} has a new key, {Epoch}, for {Count} members", groupId, epoch.Epoch, epoch.Wraps.Count);
                return new GroupKey(epoch.Epoch, key);
            }
        }

        return null;
    });

    /// <summary>The key of an epoch, to read what was written with it; null when we do not have it.</summary>
    internal Task<byte[]?> FindKeyAsync(string groupId, int epoch) => LockedAsync(groupId, state => Task.FromResult(state.Secrets.GetValueOrDefault(epoch)));

    private GroupEpochBody Create(string groupId, State state, GroupChain chain, out byte[] key)
    {
        int epoch = state.Epochs.Count + 1;
        byte[] secret = key = RandomNumberGenerator.GetBytes(GroupKeyCrypto.KeyBytes);
        byte[]? previous = epoch > 1 && chain.IndexOf(state.Epochs[^1].Head) >= chain.CutAt && state.Secrets.TryGetValue(epoch - 1, out byte[]? before)
            ? GroupKeyCrypto.SealPrevious(groupId, epoch, key, before)
            : null;
        X509Certificate2 certificate = engine.Identity.Certificate;
        var body = new GroupEpochBody(
            epoch, chain.Head, GroupKeyCrypto.Commit(groupId, epoch, key), previous, certificate.PublicKey.ExportSubjectPublicKeyInfo(), [],
            [.. chain.Members.Where(state.Cards.ContainsKey).Select(m => GroupKeyCrypto.Wrap(groupId, epoch, secret, m, state.Cards[m]))]);
        using ECDsa device = certificate.GetECDsaPrivateKey()!;
        return body with { Sig = GroupChatSignature.SignEpoch(device, groupId, body) };
    }

    private async Task SyncAsync(string groupId, DeviceId server, State state, CancellationToken cancellationToken)
    {
        int after = state.Chain?.Length ?? 0;
        int from = FirstMissing(state);
        using HttpResponseMessage response = await client.SendAsync(
            server,
            b => new HttpRequestMessage(HttpMethod.Get, new Uri(b, string.Create(CultureInfo.InvariantCulture, $"groups/{groupId}/keys?after={after}&epoch={from}"))),
            RequestTimeout,
            cancellationToken);
        GroupKeysResponse answer = await PeerClient.ReadAsync<GroupKeysResponse>(response, cancellationToken);
        if (!await TakeAsync(groupId, state, answer))
        {
            return;
        }

        KeyCard card = engine.EncryptionKey.Card;
        if (state.Cards.GetValueOrDefault(Me) is not { } known || known.CreatedAt < card.CreatedAt)
        {
            await PostAsync(groupId, server, "card", card, cancellationToken);
            state.Cards[Me] = card;
        }

        await GiveAsync(groupId, server, state, answer.Waiting, cancellationToken);
    }

    /// <summary>What a server gave, as if it had just been asked.</summary>
    internal Task<bool> TakeAsync(string groupId, GroupKeysResponse answer) => LockedAsync(groupId, state => TakeAsync(groupId, state, answer));

    private async Task<bool> TakeAsync(string groupId, State state, GroupKeysResponse answer)
    {
        if (await FindWrongAsync(groupId, state, answer) is { } wrong)
        {
            logger.LogWarning("The server of group {Group} is not to be believed: {Reason}", groupId, wrong);
            state.Status = GroupKeyStatus.Tampered;
            return false;
        }

        state.Synced = true;
        state.Status = state.Epochs.Count > 0 && !state.Secrets.ContainsKey(state.Epochs.Count) ? GroupKeyStatus.NoKey : GroupKeyStatus.Ready;
        return true;
    }

    /// <summary>Takes what the server gave, each thing checked; what is wrong with it, or null.</summary>
    private async Task<string?> FindWrongAsync(string groupId, State state, GroupKeysResponse answer)
    {
        if (answer.Commands is null || answer.Cards is null || answer.Epochs is null || answer.Waiting is null)
        {
            return "incomplete answer";
        }

        foreach (GroupCommandBody command in answer.Commands)
        {
            if (command is null || !await AddCommandAsync(groupId, state, command))
            {
                return "a command that does not follow";
            }
        }

        // Fewer than we know of: it takes some back.
        if (state.Chain is not { } chain || answer.Length != chain.Length)
        {
            return "commands left out";
        }

        foreach (KeyCard card in answer.Cards)
        {
            if (card is not { DeviceKey.Length: > 0 })
            {
                return "a key card without a device";
            }

            DeviceId owner = DeviceId.FromSubjectPublicKeyInfo(card.DeviceKey);
            if (!GroupChatSignature.VerifyCard(owner, card))
            {
                return $"a key card {owner} did not sign";
            }

            if (state.Cards.GetValueOrDefault(owner) is not { } known || known.CreatedAt < card.CreatedAt)
            {
                state.Cards[owner] = card;
            }
        }

        foreach (GroupEpochBody epoch in answer.Epochs)
        {
            if (epoch is null || !GroupChatSignature.VerifyEpoch(groupId, epoch, out DeviceId author) || chain.IndexOf(epoch.Head) is not (>= 0 and int index)
                || !chain.WasMemberAt(index, author))
            {
                return "a key not signed by a member, or made after a command it does not give";
            }

            if (epoch.Epoch <= state.Epochs.Count ? epoch.Epoch < 1 || !state.Epochs[epoch.Epoch - 1].Commit.SequenceEqual(epoch.Commit)
                : epoch.Epoch != state.Epochs.Count + 1 || (state.Epochs.Count > 0 && index < chain.IndexOf(state.Epochs[^1].Head)))
            {
                return "keys out of order";
            }

            if (epoch.Epoch > state.Epochs.Count)
            {
                state.Epochs.Add(epoch with { Wraps = [] });
            }

            if (epoch.Wraps.FirstOrDefault(w => w.DeviceId == Me.Value) is { } wrap
                && GroupKeyCrypto.Unwrap(engine.EncryptionKey, groupId, epoch.Epoch, epoch.Commit, wrap) is { } secret)
            {
                state.Secrets[epoch.Epoch] = secret;
            }
        }

        // Each key has the one before it, back to where someone came who may not have it.
        for (int epoch = state.Epochs.Count; epoch > 1; epoch--)
        {
            if (!state.Secrets.ContainsKey(epoch - 1) && state.Secrets.TryGetValue(epoch, out byte[]? secret) && state.Epochs[epoch - 1].Previous is { } previous
                && GroupKeyCrypto.OpenPrevious(groupId, epoch, secret, previous, state.Epochs[epoch - 2].Commit) is { } before)
            {
                state.Secrets[epoch - 1] = before;
            }
        }

        return null;
    }

    /// <summary>Gives keys we have to members the server says lack them, if by the owners' commands they may have them.</summary>
    private async Task GiveAsync(string groupId, DeviceId server, State state, IReadOnlyList<GroupKeyNeed> waiting, CancellationToken cancellationToken)
    {
        GroupChain chain = state.Chain!;
        foreach (IGrouping<int, GroupKeyNeed> epoch in waiting.GroupBy(w => w.Epoch))
        {
            if (!state.Secrets.TryGetValue(epoch.Key, out byte[]? secret))
            {
                continue;
            }

            int index = chain.IndexOf(state.Epochs[epoch.Key - 1].Head);
            List<GroupKeyWrap> wraps = [];
            foreach (GroupKeyNeed need in epoch)
            {
                if (DeviceId.TryParse(need.DeviceId, out DeviceId peer) && chain.Members.Contains(peer) && chain.MayHave(index).Contains(peer)
                    && state.Cards.TryGetValue(peer, out KeyCard? card))
                {
                    wraps.Add(GroupKeyCrypto.Wrap(groupId, epoch.Key, secret, peer, card));
                }
            }

            if (wraps.Count > 0)
            {
                await PostAsync(groupId, server, "keys/wraps", new GroupWrapsBody(epoch.Key, wraps), cancellationToken);
                logger.LogInformation("Gave key {Epoch} of group {Group} to {Count} members", epoch.Key, groupId, wraps.Count);
            }
        }
    }

    /// <summary>The first key we may have and do not, else the next there will be.</summary>
    private int FirstMissing(State state)
    {
        for (int epoch = 1; epoch <= state.Epochs.Count; epoch++)
        {
            if (!state.Secrets.ContainsKey(epoch) && state.Chain!.MayHave(state.Chain.IndexOf(state.Epochs[epoch - 1].Head)).Contains(Me))
            {
                return epoch;
            }
        }

        return state.Epochs.Count + 1;
    }

    private async Task<bool> AddCommandAsync(string groupId, State state, GroupCommandBody command)
    {
        command = command with { Card = null, AuthorName = null };
        if ((state.Chain is null ? GroupChain.Start(groupId, command) : state.Chain.Add(command)) is not { } next)
        {
            return false;
        }

        await store.AddCommandAsync(groupId, next.Length - 1, command);
        state.Chain = next;
        return true;
    }

    /// <summary>False when the server has something newer than what this was made from.</summary>
    private async Task<bool> PostAsync<T>(string groupId, DeviceId server, string path, T body, CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await client.SendAsync(
            server,
            b => new HttpRequestMessage(HttpMethod.Post, new Uri(b, $"groups/{groupId}/{path}")) { Content = JsonContent.Create(body) },
            RequestTimeout,
            cancellationToken);
        try
        {
            await PeerClient.EnsureSuccessAsync(response, cancellationToken);
            return true;
        }
        catch (PeerApiException ex) when (ex.Code == ApiErrorCodes.OutOfDate)
        {
            return false;
        }
    }

    private async Task<T> LockedAsync<T>(string groupId, Func<State, Task<T>> run)
    {
        State state = StateOf(groupId);
        await state.Gate.WaitAsync();
        try
        {
            if (!state.Loaded)
            {
                state.Chain = await store.LoadChainAsync(groupId);
                state.Loaded = true;
            }

            return await run(state);
        }
        finally
        {
            state.Gate.Release();
        }
    }

    private State StateOf(string groupId) => states.GetOrAdd(groupId, _ => new State());

    private sealed class State
    {
        public SemaphoreSlim Gate { get; } = new(1);

        public bool Loaded { get; set; }

        /// <summary>The server has answered since we started, so what is here is not only from before.</summary>
        public bool Synced { get; set; }

        public GroupKeyStatus Status { get; set; }

        public GroupChain? Chain { get; set; }

        /// <summary>By epoch, from 1.</summary>
        public List<GroupEpochBody> Epochs { get; } = [];

        public Dictionary<int, byte[]> Secrets { get; } = [];

        public Dictionary<DeviceId, KeyCard> Cards { get; } = [];
    }
}
