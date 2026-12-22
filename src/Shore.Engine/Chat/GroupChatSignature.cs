using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Shore.Core.Identity;
using Shore.Engine.Api;
using Shore.Engine.Groups;

namespace Shore.Engine.Chat;

/// <summary>What a group message's signature covers (docs/16-group-chat.md §3.5).</summary>
/// <param name="ReplyTo">With <paramref name="Mentions"/>, signed only by version 2 (docs/18-chat-extras.md §2).</param>
/// <param name="Number">On a group server: signed by version 3, with all of version 2; 0 in a P2P group.</param>
internal readonly record struct GroupChatContent(
    string GroupId, string Id, DeviceId Author, long SentAtMs, string Kind, string? Text, int DurationMs, byte[]? Wave, byte[]? Audio,
    string? ReplyTo = null, IReadOnlyList<string>? Mentions = null, long Number = 0)
{
    /// <summary>Has what only version 2 signs, which versions without <c>chat2</c> cannot check.</summary>
    public bool IsVersion2 => ReplyTo is not null || Mentions is not null;
}

/// <summary>
/// Group messages and their recalls are signed with the author's device key (docs/16-group-chat.md §3.5), so a member
/// passing one on can neither forge nor change it. The public key travels with the message: its hash must be the
/// author's DeviceId, so nobody needs to have met the author before. The Host signs the member list the same way
/// (docs/07-groups.md §4.1).
/// </summary>
internal static class GroupChatSignature
{
    private const string MessagePurpose = "shore-group-chat/1";

    /// <summary>Version 1 and then the reply and the mentions; a message with neither is still signed as version 1.</summary>
    private const string MessagePurpose2 = "shore-group-chat/2";

    /// <summary>On a group server: version 2 and then the author's number of the message (docs/23-group-server.md §5.3).</summary>
    private const string MessagePurpose3 = "shore-group-chat/3";
    private const string RecallPurpose = "shore-group-recall/1";
    private const string RecallPurpose2 = "shore-group-recall/2";
    private const string EditPurpose = "shore-group-edit/1";
    private const string EditPurpose2 = "shore-group-edit/2";
    private const string ReactionPurpose = "shore-group-reaction/1";
    private const string OfferPurpose = "shore-group-offer/1";
    private const string RosterPurpose = "shore-group-roster/1";

    /// <summary>A member list with owners (a group on a group server): a different purpose, so neither passes for the other.</summary>
    private const string RosterPurpose2 = "shore-group-roster/2";
    private const string CommandPurpose = "shore-group-command/1";

    /// <summary>In an encrypted group (docs/24-group-e2e.md §3): with the hash of the command before it.</summary>
    private const string CommandPurpose2 = "shore-group-command/2";
    private const string CardPurpose = "shore-key-card/1";
    private const string EpochPurpose = "shore-group-epoch/1";

    public static byte[] SignMessage(ECDsa key, GroupChatContent content) =>
        key.SignData(MessageBytes(content), HashAlgorithmName.SHA256);

    public static bool VerifyMessage(byte[] authorKey, byte[] sig, GroupChatContent content) =>
        Verify(authorKey, sig, content.Author, MessageBytes(content));

    /// <summary>Signs taking a message back; its time is in it, so whoever passes the recall on cannot move it.</summary>
    /// <param name="number">On a group server, the message's; 0 in a P2P group.</param>
    public static byte[] SignRecall(ECDsa key, string groupId, string id, DeviceId author, long sentAtMs, long number = 0) =>
        key.SignData(RecallBytes(groupId, id, author, sentAtMs, number), HashAlgorithmName.SHA256);

    public static bool VerifyRecall(byte[] authorKey, byte[] sig, string groupId, string id, DeviceId author, long sentAtMs, long number = 0) =>
        Verify(authorKey, sig, author, RecallBytes(groupId, id, author, sentAtMs, number));

    /// <summary>Signs a reaction that a group server passes on, so it cannot make one up.</summary>
    public static byte[] SignReaction(ECDsa key, string groupId, DeviceId reactor, ChatReactionBody reaction) =>
        key.SignData(ReactionBytes(groupId, reactor, reaction), HashAlgorithmName.SHA256);

    public static bool VerifyReaction(string groupId, DeviceId reactor, ChatReactionBody reaction) =>
        reaction is { Key.Length: > 0, Sig.Length: > 0 } && Verify(reaction.Key, reaction.Sig, reactor, ReactionBytes(groupId, reactor, reaction));

    /// <summary>
    /// Signs files sent through a group server, each with its hash (docs/23-group-server.md §5.4): neither the server nor
    /// its disk can change them unseen.
    /// </summary>
    public static byte[] SignOffer(ECDsa key, string groupId, DeviceId author, GroupOfferBody offer) =>
        key.SignData(OfferBytes(groupId, author, offer), HashAlgorithmName.SHA256);

    public static bool VerifyOffer(string groupId, DeviceId author, GroupOfferBody offer) =>
        offer is { OfferId: not null, Key.Length: > 0, Sig.Length: > 0, Files: not null }
        && offer.Files.All(f => f is { FileId: not null, RelativePath: not null })
        && Verify(offer.Key, offer.Sig, author, OfferBytes(groupId, author, offer));

    /// <summary>
    /// Signs new words for a text message (docs/18-chat-extras.md §5): with everything else its own signature covers, so
    /// the edited message stands on this alone when sent later to a member who did not have it.
    /// </summary>
    public static byte[] SignEdit(ECDsa key, GroupChatContent content, long editedAtMs) =>
        key.SignData(EditBytes(content, editedAtMs), HashAlgorithmName.SHA256);

    public static bool VerifyEdit(byte[] authorKey, byte[] sig, GroupChatContent content, long editedAtMs) =>
        Verify(authorKey, sig, content.Author, EditBytes(content, editedAtMs));

    /// <summary>Signs the member list as the Host: <paramref name="roster"/> with its <see cref="GroupRoster.Sig"/> left out.</summary>
    public static byte[] SignRoster(ECDsa key, GroupRoster roster) => key.SignData(RosterBytes(roster), HashAlgorithmName.SHA256);

    /// <summary>Complete, and signed by the key of its <see cref="GroupRoster.HostId"/>.</summary>
    public static bool VerifyRoster(GroupRoster roster) =>
        roster is { GroupId: not null, Name: not null, HostKey: not null, Sig: not null, Members: not null, Removed: not null }
        && roster.Members.All(m => m is { DeviceId: not null, Name: not null }) && roster.Removed.All(r => r is { DeviceId: not null })
        && DeviceId.TryParse(roster.HostId, out DeviceId host)
        && Verify(roster.HostKey, roster.Sig, host, RosterBytes(roster));

    private static bool Verify(byte[] authorKey, byte[] sig, DeviceId author, byte[] data)
    {
        if (DeviceId.FromSubjectPublicKeyInfo(authorKey) != author)
        {
            return false;
        }

        try
        {
            using ECDsa key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(authorKey, out _);
            return key.VerifyData(data, sig, HashAlgorithmName.SHA256);
        }
        catch (CryptographicException)
        {
            // Not an EC key at all.
            return false;
        }
    }

    /// <summary>Each field after its length, so two fields can never be read as one.</summary>
    private static byte[] MessageBytes(GroupChatContent c)
    {
        using var stream = new MemoryStream();
        Write(stream, c.Number > 0 ? MessagePurpose3 : c.IsVersion2 ? MessagePurpose2 : MessagePurpose);
        Write(stream, c.GroupId);
        Write(stream, c.Id);
        Write(stream, c.Author.Value);
        Write(stream, c.SentAtMs);
        Write(stream, c.Kind);
        Write(stream, c.Text ?? "");
        Write(stream, (long)c.DurationMs);
        Write(stream, c.Wave ?? []);
        Write(stream, c.Audio is { } audio ? SHA256.HashData(audio) : []);
        if (c.IsVersion2 || c.Number > 0)
        {
            Write(stream, c.ReplyTo ?? "");
            Write(stream, (long)(c.Mentions?.Count ?? 0));
            foreach (string mention in c.Mentions ?? [])
            {
                Write(stream, mention);
            }
        }

        if (c.Number > 0)
        {
            Write(stream, c.Number);
        }

        return stream.ToArray();
    }

    private static byte[] EditBytes(GroupChatContent c, long editedAtMs)
    {
        using var stream = new MemoryStream();
        Write(stream, c.Number > 0 ? EditPurpose2 : EditPurpose);
        Write(stream, c.GroupId);
        Write(stream, c.Id);
        Write(stream, c.Author.Value);
        Write(stream, c.SentAtMs);
        Write(stream, c.Text ?? "");
        Write(stream, c.ReplyTo ?? "");
        Write(stream, (long)(c.Mentions?.Count ?? 0));
        foreach (string mention in c.Mentions ?? [])
        {
            Write(stream, mention);
        }

        Write(stream, editedAtMs);
        if (c.Number > 0)
        {
            Write(stream, c.Number);
        }

        return stream.ToArray();
    }

    private static byte[] RecallBytes(string groupId, string id, DeviceId author, long sentAtMs, long number)
    {
        using var stream = new MemoryStream();
        Write(stream, number > 0 ? RecallPurpose2 : RecallPurpose);
        Write(stream, groupId);
        Write(stream, id);
        Write(stream, author.Value);
        Write(stream, sentAtMs);
        if (number > 0)
        {
            Write(stream, number);
        }

        return stream.ToArray();
    }

    private static byte[] OfferBytes(string groupId, DeviceId author, GroupOfferBody offer)
    {
        using var stream = new MemoryStream();
        Write(stream, OfferPurpose);
        Write(stream, groupId);
        Write(stream, offer.OfferId);
        Write(stream, author.Value);
        Write(stream, offer.CreatedAt.ToUnixTimeMilliseconds());
        Write(stream, offer.Note ?? "");
        Write(stream, (long)offer.Files.Count);
        foreach (GroupOfferFile file in offer.Files)
        {
            Write(stream, file.FileId);
            Write(stream, file.RelativePath);
            Write(stream, file.Size);
            Write(stream, file.ModifiedAt?.ToUnixTimeMilliseconds() ?? 0L);
            Write(stream, file.Sha256 ?? "");
        }

        return stream.ToArray();
    }

    private static byte[] ReactionBytes(string groupId, DeviceId reactor, ChatReactionBody reaction)
    {
        using var stream = new MemoryStream();
        Write(stream, ReactionPurpose);
        Write(stream, groupId);
        Write(stream, reactor.Value);
        Write(stream, reaction.Id);
        Write(stream, reaction.Emoji ?? "");
        Write(stream, reaction.At.ToUnixTimeMilliseconds());
        return stream.ToArray();
    }

    /// <summary>Signs an owner's command to a group server (docs/23-group-server.md §5.2).</summary>
    public static byte[] SignCommand(ECDsa key, string groupId, DeviceId author, GroupCommandBody command) =>
        key.SignData(CommandBytes(groupId, author, command), HashAlgorithmName.SHA256);

    /// <summary>Signed by <paramref name="author"/>'s key, which is <see cref="GroupCommandBody.Key"/>.</summary>
    public static bool VerifyCommand(string groupId, DeviceId author, GroupCommandBody command) =>
        command.Key is { Length: > 0 } && command.Sig is { Length: > 0 } && Verify(command.Key, command.Sig, author, CommandBytes(groupId, author, command));

    /// <summary>What the next command names as the one before it, and what an encrypted group has its id from. Lower-case hex.</summary>
    public static string HashCommand(string groupId, GroupCommandBody command) =>
        Convert.ToHexStringLower(SHA256.HashData(CommandBytes(groupId, DeviceId.FromSubjectPublicKeyInfo(command.Key), command)));

    /// <summary>Signs our key for being given group keys (docs/24-group-e2e.md §4.1).</summary>
    public static byte[] SignCard(ECDsa key, KeyCard card) =>
        key.SignData(CardBytes(DeviceId.FromSubjectPublicKeyInfo(card.DeviceKey), card), HashAlgorithmName.SHA256);

    /// <summary>The card of <paramref name="owner"/>, with a key that can be used.</summary>
    public static bool VerifyCard(DeviceId owner, KeyCard? card)
    {
        if (card is not { DeviceKey.Length: > 0, EncryptionKey.Length: > 0, Sig.Length: > 0 } || !Verify(card.DeviceKey, card.Sig, owner, CardBytes(owner, card)))
        {
            return false;
        }

        try
        {
            using ECDiffieHellman key = ECDiffieHellman.Create();
            key.ImportSubjectPublicKeyInfo(card.EncryptionKey, out _);
            return key.KeySize == 256;
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    /// <summary>
    /// Signs a new key of an encrypted group (docs/24-group-e2e.md §4.2). The wraps are not in it: each proves itself by
    /// holding the key that <see cref="GroupEpochBody.Commit"/> says.
    /// </summary>
    public static byte[] SignEpoch(ECDsa key, string groupId, GroupEpochBody epoch) => key.SignData(EpochBytes(groupId, epoch), HashAlgorithmName.SHA256);

    public static bool VerifyEpoch(string groupId, GroupEpochBody epoch, out DeviceId author)
    {
        author = default;
        if (epoch is not { Head: not null, Commit.Length: > 0, Key.Length: > 0, Sig.Length: > 0, Wraps: not null }
            || !epoch.Wraps.All(w => w is { DeviceId: not null, Ephemeral.Length: > 0 and <= 200, Sealed.Length: GroupKeyCrypto.SealedBytes }))
        {
            return false;
        }

        author = DeviceId.FromSubjectPublicKeyInfo(epoch.Key);
        return Verify(epoch.Key, epoch.Sig, author, EpochBytes(groupId, epoch));
    }

    private static byte[] CardBytes(DeviceId owner, KeyCard card)
    {
        using var stream = new MemoryStream();
        Write(stream, CardPurpose);
        Write(stream, owner.Value);
        Write(stream, card.EncryptionKey);
        Write(stream, card.CreatedAt);
        return stream.ToArray();
    }

    private static byte[] EpochBytes(string groupId, GroupEpochBody epoch)
    {
        using var stream = new MemoryStream();
        Write(stream, EpochPurpose);
        Write(stream, groupId);
        Write(stream, (long)epoch.Epoch);
        Write(stream, DeviceId.FromSubjectPublicKeyInfo(epoch.Key).Value);
        Write(stream, epoch.Head);
        Write(stream, epoch.Commit);
        Write(stream, epoch.Previous ?? []);
        return stream.ToArray();
    }

    private static byte[] CommandBytes(string groupId, DeviceId author, GroupCommandBody command)
    {
        using var stream = new MemoryStream();
        Write(stream, command.Prev is null ? CommandPurpose : CommandPurpose2);
        // An encrypted group's id comes from its first command, so it cannot be in it.
        Write(stream, command is { Prev: not null, Kind: GroupCommandKinds.Create } ? "" : groupId);
        Write(stream, author.Value);
        Write(stream, command.Kind);
        Write(stream, command.Target ?? "");
        Write(stream, command.Text ?? "");
        Write(stream, command.IssuedAt);
        if (command.Prev is not null)
        {
            Write(stream, command.Prev);
        }

        return stream.ToArray();
    }

    private static byte[] RosterBytes(GroupRoster roster)
    {
        using var stream = new MemoryStream();
        bool owned = roster.Owners is { Count: > 0 };
        Write(stream, owned ? RosterPurpose2 : RosterPurpose);
        Write(stream, roster.GroupId);
        Write(stream, roster.Version);
        Write(stream, roster.Name);
        Write(stream, roster.HostId);
        Write(stream, (long)roster.Members.Count);
        foreach (GroupRosterMember member in roster.Members)
        {
            Write(stream, member.DeviceId);
            Write(stream, member.Name);
            Write(stream, member.IsHost ? 1L : 0L);
        }

        Write(stream, (long)roster.Removed.Count);
        foreach (GroupRosterRemoved removed in roster.Removed)
        {
            Write(stream, removed.DeviceId);
            Write(stream, removed.At.ToUnixTimeMilliseconds());
            Write(stream, removed.BackAt?.ToUnixTimeMilliseconds() ?? 0L);
        }

        Write(stream, roster.HostOnly ? 1L : 0L);
        if (owned)
        {
            Write(stream, (long)roster.Owners!.Count);
            foreach (string owner in roster.Owners)
            {
                Write(stream, owner);
            }
        }

        return stream.ToArray();
    }

    private static void Write(Stream stream, string value) => Write(stream, Encoding.UTF8.GetBytes(value));

    private static void Write(Stream stream, long value)
    {
        Span<byte> bytes = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(bytes, value);
        Write(stream, bytes);
    }

    private static void Write(Stream stream, ReadOnlySpan<byte> value)
    {
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(length, value.Length);
        stream.Write(length);
        stream.Write(value);
    }
}
