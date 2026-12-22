namespace Shore.Engine.Api;

/// <summary>Response of <c>GET /api/v1/hello</c>; only what presence already makes public.</summary>
/// <param name="Dept">Department from the company directory; <paramref name="Avatar"/> as in presence.</param>
/// <param name="Caps">What the device announces in its presence, e.g. <c>group-server</c>; versions before 2026-12 leave it out.</param>
public sealed record HelloResponse(
    string DeviceId, string Name, string Host, string Os, string App, int[] Proto, int Port, string? Dept = null, string? Avatar = null,
    IReadOnlyList<string>? Caps = null);

/// <summary>Body of <c>POST /api/v1/pairing/request</c>. Name and host are claims, shown next to the code.</summary>
/// <param name="Invite">From the responder's QR code ("Kết nối bằng mã QR"): accepted without asking while it is valid.</param>
public sealed record PairingRequestBody(string PairingId, string Nonce, string Name, string Host, int ApiPort, string? Note, string? Invite = null);

/// <summary>Responder's nonce plus its name, so the requester can show who it is waiting for.</summary>
public sealed record PairingRequestAccepted(string Nonce, string Name, string Host);

public sealed record PairingDecisionResponse(string Status);

public static class PairingStatus
{
    public const string Pending = "pending";
    public const string Accepted = "accepted";
    public const string Declined = "declined";
    public const string Expired = "expired";
    public const string Cancelled = "cancelled";
}

/// <summary>One entry of an offer. Directories end with '/' and have size 0 (docs/05-protocol.md §4.2).</summary>
public sealed record OfferFileEntry(string FileId, string RelativePath, long Size, DateTimeOffset? ModifiedAt);

/// <summary>Body of <c>POST /api/v1/inbox/offers</c>: what the sender offers; no data yet.</summary>
/// <param name="GroupId">Set when sent to fellow group members rather than contacts (docs/04-identity-security.md §4.2).</param>
public sealed record OfferManifest(
    string OfferId, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt, string? Note, long TotalSize, IReadOnlyList<OfferFileEntry> Files,
    string? GroupId = null);

public sealed record FileHashResponse(string Sha256);

/// <summary>
/// Files sent to a whole group on a group server (docs/23-group-server.md §5.4), as the author signs them once they are
/// there: the server passes the list on to members, and can change neither it nor the files. Body of
/// <c>POST /api/v1/offers/{offerId}/signed</c>.
/// </summary>
/// <param name="ExpiresAt">When the server deletes the files; set by it, not signed.</param>
public sealed record GroupOfferBody(
    string OfferId, DateTimeOffset CreatedAt, string? Note, IReadOnlyList<GroupOfferFile> Files, byte[] Key, byte[] Sig, DateTimeOffset? ExpiresAt = null);

/// <param name="Sha256">Lower-case hex; null for a folder.</param>
public sealed record GroupOfferFile(string FileId, string RelativePath, long Size, DateTimeOffset? ModifiedAt, string? Sha256);

/// <summary>
/// Where an offer to a group is at its server: answer to offering it, and to its signed list.
/// </summary>
/// <param name="Done">Members can have it; <paramref name="ExpiresAt"/> says until when.</param>
/// <param name="Received">How much of each file is there, when some of it is.</param>
public sealed record GroupUploadState(bool Done, DateTimeOffset? ExpiresAt = null, IReadOnlyDictionary<string, long>? Received = null);

/// <summary>Answer to a part of a file: how much of it the group server has now, which is where the next part starts.</summary>
public sealed record GroupUploadPart(long Received);

/// <summary>Body of <c>POST /api/v1/offers/{offerId}/receipts</c>, sent by a recipient.</summary>
public sealed record OfferReceipt(string Status);

public static class ReceiptStatus
{
    public const string Downloading = "downloading";
    public const string Completed = "completed";

    /// <summary>The recipient took only some files; the offer stays open for the rest.</summary>
    public const string Partial = "partial";
    public const string Failed = "failed";
    public const string Declined = "declined";
}

/// <summary>Response of <c>GET /api/v1/peers/known</c> (PEX): peers the answering device hears itself, and Bridges it knows.</summary>
public sealed record KnownPeersResponse(IReadOnlyList<KnownPeer> Peers, IReadOnlyList<KnownBridge> Bridges);

/// <param name="DiscoveryPort">UDP port to probe the peer on.</param>
public sealed record KnownPeer(string DeviceId, string Name, string Address, int DiscoveryPort);

/// <param name="Port">HTTPS API port of the Bridge.</param>
public sealed record KnownBridge(string DeviceId, string Address, int Port);

/// <summary>Body of <c>POST /api/v1/bridge/register</c>: the caller's public presence. The DeviceId comes from its TLS certificate.</summary>
public sealed record BridgeRegistration(string Name, string Host, string Os, string App, string Status, int Port, string? Dept = null, string? Avatar = null);

/// <param name="ObservedAddr">Address the Bridge sees the caller at; this is what other peers will use.</param>
public sealed record BridgeRegistered(int LeaseSeconds, string ObservedAddr);

/// <summary>
/// Response of <c>GET /api/v1/bridge/peers?since=</c>. <paramref name="Full"/>: <paramref name="Peers"/> is the whole
/// registry; otherwise only what changed after <c>since</c>, plus DeviceIds that left.
/// </summary>
public sealed record BridgePeersResponse(long Version, bool Full, IReadOnlyList<BridgePeer> Peers, IReadOnlyList<string> Removed);

/// <param name="Port">HTTPS API port.</param>
public sealed record BridgePeer(string DeviceId, string Name, string Host, string Os, string App, string Status, string Address, int Port, string? Dept = null, string? Avatar = null);

/// <summary>Body of <c>POST /api/v1/groups/{groupId}/join-requests</c>, sent to the Host. Name and host are shown to the Host.</summary>
/// <param name="Card">For an encrypted group, which cannot let us in without it (docs/24-group-e2e.md §4.4).</param>
public sealed record GroupJoinRequestBody(string Name, string Host, string? Note, KeyCard? Card = null);

/// <summary>Response of a join request: <see cref="GroupStatus.Pending"/> or, when the Host had invited us, <see cref="GroupStatus.Member"/>.</summary>
public sealed record GroupJoinResponse(string Status);

/// <summary>
/// Response of <c>GET /api/v1/groups/{groupId}/state?since=&amp;wait=</c>, long-polled by members and by peers waiting to be approved.
/// Members get the member list; addresses are where the Host sees each member right now (empty when offline).
/// <see cref="Roster"/>: the same list as the Host signed it, for members to pass on; <see cref="Now"/>: the Host's clock
/// when answering, against which members read the times in it (neither from a Host before them).
/// On a group server (docs/23-group-server.md §5.2): <see cref="Owners"/>, and for them the join requests waiting;
/// <see cref="NewFromJoin"/>: who joins sees only what is written from then on. <see cref="Chat"/>: the group's log has
/// something new for the caller; when only that is new, the members and the list are left out. <see cref="Encrypted"/>:
/// the server cannot read the group (docs/24-group-e2e.md); its members take who is in it from <see cref="GroupKeysResponse"/>.
/// </summary>
public sealed record GroupStateResponse(
    string Status, long Version, string Name, IReadOnlyList<GroupMemberEntry> Members, GroupRoster? Roster = null, DateTimeOffset? Now = null,
    IReadOnlyList<string>? Owners = null, IReadOnlyList<GroupRequestEntry>? Requests = null, bool? NewFromJoin = null, bool? Chat = null,
    bool? Encrypted = null);

/// <summary>Someone asking to join a group on a group server, for its owners to decide.</summary>
public sealed record GroupRequestEntry(string DeviceId, string Name, string Host, string? Note, DateTimeOffset RequestedAt);

public sealed record GroupMemberEntry(string DeviceId, string Name, bool IsHost, string? Address, int DiscoveryPort);

/// <summary>
/// The member list signed by the Host (docs/07-groups.md §4.1), also the body of <c>POST /api/v1/groups/{groupId}/roster</c>:
/// members pass it on, so a removal reaches those who cannot reach the Host. The higher <see cref="Version"/> wins.
/// <see cref="Removed"/>: who left or was removed in the last 31 days, and when, by the Host's clock.
/// <see cref="HostOnly"/>: group messages only while members hear from the Host ("Chỉ nhắn khi Host online").
/// <see cref="Owners"/>: on a group server, who manages the group, its owner first (docs/23-group-server.md §5.2).
/// </summary>
public sealed record GroupRoster(
    string GroupId,
    long Version,
    string Name,
    string HostId,
    byte[] HostKey,
    IReadOnlyList<GroupRosterMember> Members,
    IReadOnlyList<GroupRosterRemoved> Removed,
    byte[] Sig,
    bool HostOnly = false,
    IReadOnlyList<string>? Owners = null);

public sealed record GroupRosterMember(string DeviceId, string Name, bool IsHost);

/// <summary>Out of the group from <see cref="At"/>, until <see cref="BackAt"/> when let in again; one entry per time out.</summary>
public sealed record GroupRosterRemoved(string DeviceId, DateTimeOffset At, DateTimeOffset? BackAt = null);

public static class GroupStatus
{
    public const string Member = "member";
    public const string Pending = "pending";
    public const string Declined = "declined";
}

/// <summary>
/// Body of <c>POST /api/v1/groups/invitations</c>: a Host invites the callee into one of its groups. From an owner of a
/// group on a group server, <see cref="HostId"/> is the server, where the join request goes; <see cref="HostName"/> is
/// then the owner's name. <see cref="Encrypted"/>: the server cannot read the group; the callee answers with
/// <see cref="GroupInvitationAnswer"/>, and joins as such whatever the server says.
/// </summary>
public sealed record GroupInvitationBody(string GroupId, string GroupName, string HostName, string? HostId = null, bool? Encrypted = null);

/// <summary>Answer to an invitation into an encrypted group: what the owner seals the group key for.</summary>
public sealed record GroupInvitationAnswer(KeyCard Card);

/// <summary>
/// Body of <c>POST /api/v1/groups/{groupId}/commands</c>, sent by an owner to the group server (docs/23-group-server.md §5.2),
/// signed with the owner's device key (<see cref="Key"/>, SubjectPublicKeyInfo). <see cref="IssuedAt"/> (ms) only goes up,
/// so the same command cannot be played again.
/// </summary>
/// <param name="Kind">One of <see cref="GroupCommandKinds"/>.</param>
/// <param name="Target">The device it is about: who is approved, declined, invited, removed, made or no longer co-owner.</param>
/// <param name="Text">The name of a new or renamed group, or of the person invited.</param>
/// <param name="AuthorName">The owner's own name, as in a join request: not signed, only shown (on creating the group).</param>
/// <param name="Prev">
/// In an encrypted group (docs/24-group-e2e.md §3): hash of the command before this one, "" for the first; null in others,
/// and for a decline.
/// </param>
/// <param name="Card">On creating an encrypted group, the owner's; with an invitation into one, that of who is invited. Has its own signature.</param>
public sealed record GroupCommandBody(
    string Kind, string? Target, string? Text, long IssuedAt, byte[] Key, byte[] Sig, string? AuthorName = null, string? Prev = null, KeyCard? Card = null);

/// <summary>
/// A device's key that group keys are sealed for (docs/24-group-e2e.md §4.1), signed by its device key, so a group server
/// passing it on cannot put another in its place. A newer <see cref="CreatedAt"/> (ms) replaces an older.
/// </summary>
/// <param name="DeviceKey">SubjectPublicKeyInfo; its hash is the DeviceId.</param>
/// <param name="EncryptionKey">SubjectPublicKeyInfo, P-256, for ECDH.</param>
public sealed record KeyCard(byte[] DeviceKey, byte[] EncryptionKey, long CreatedAt, byte[] Sig);

/// <summary>
/// A key of an encrypted group (docs/24-group-e2e.md §4.2), body of <c>POST /api/v1/groups/{groupId}/keys</c> from a member.
/// </summary>
/// <param name="Epoch">From 1, one more each time.</param>
/// <param name="Head">Hash of the newest command its author knew: who is in the group by that one gets the key.</param>
/// <param name="Commit">Says which key it is without giving it away.</param>
/// <param name="Previous">The key before, for who has this one; null when someone came who may not read what was written with it.</param>
/// <param name="Key">The author's device key.</param>
/// <param name="Wraps">The key for each member; in an answer to a member, only theirs.</param>
public sealed record GroupEpochBody(int Epoch, string Head, byte[] Commit, byte[]? Previous, byte[] Key, byte[] Sig, IReadOnlyList<GroupKeyWrap> Wraps);

/// <summary>A group key sealed for one member's key card, the one made at <paramref name="CardAt"/>.</summary>
public sealed record GroupKeyWrap(string DeviceId, long CardAt, byte[] Ephemeral, byte[] Sealed);

/// <summary>Body of <c>POST /api/v1/groups/{groupId}/keys/wraps</c>: a key given to members who did not have it.</summary>
public sealed record GroupWrapsBody(int Epoch, IReadOnlyList<GroupKeyWrap> Wraps);

/// <summary>
/// Answer of <c>GET /api/v1/groups/{groupId}/keys?after=&amp;epoch=</c> on a group server: commands after that many, and keys
/// from that one on. Everything in it is signed by members; the caller believes nothing else.
/// </summary>
/// <param name="Length">How many commands there are.</param>
/// <param name="Cards">Of everyone in the group; for its owners, also of who asks to join.</param>
/// <param name="Waiting">Members without a key they may have, for whoever has it to give it to them.</param>
public sealed record GroupKeysResponse(
    int Length, IReadOnlyList<GroupCommandBody> Commands, IReadOnlyList<KeyCard> Cards, IReadOnlyList<GroupEpochBody> Epochs, IReadOnlyList<GroupKeyNeed> Waiting);

public sealed record GroupKeyNeed(string DeviceId, int Epoch);

public static class GroupCommandKinds
{
    public const string Create = "create";
    public const string Approve = "approve";
    public const string Decline = "decline";
    public const string Invite = "invite";
    public const string Remove = "remove";
    public const string Rename = "rename";
    public const string Close = "close";
    public const string AddOwner = "add-owner";
    public const string RemoveOwner = "remove-owner";

    /// <summary>What who joins sees: <see cref="GroupCommandBody.Text"/> "all", or "join" for only what is written from then on.</summary>
    public const string History = "history";

    /// <summary>In an encrypted group only: a member leaves, by its own signature (elsewhere, <c>POST …/leave</c>).</summary>
    public const string Leave = "leave";
}

/// <summary>
/// Body of <c>POST /api/v1/audio/listeners</c>: the caller wants to hear the callee's sound, sealed with
/// <paramref name="Key"/> (32 bytes, base64) and sent to <paramref name="Port"/> (UDP) at the caller's address.
/// </summary>
/// <param name="Password">The source's password, when it has one.</param>
public sealed record AudioListenBody(string SessionId, string Key, int Port, string? Password = null);

/// <summary>Answer to <c>POST /api/v1/audio/listeners</c>; <paramref name="Control"/>: the listener may press media keys here.</summary>
public sealed record AudioJoinResponse(bool Control);

/// <summary>Body of <c>POST /api/v1/audio/listeners/{sessionId}/keys</c>: a name from <see cref="Core.Platform.MediaKeyNames"/>.</summary>
public sealed record AudioKeyBody(string Key);

/// <summary>Body of <c>POST /audio/listening/{sessionId}/ended</c>, optional: <see cref="AudioEndReasons"/>; none means playing was turned off.</summary>
public sealed record AudioEndedBody(string? Reason = null);

public static class AudioEndReasons
{
    /// <summary>The source stopped playing to this device ("Ngừng phát"); it may listen again.</summary>
    public const string Stopped = "stopped";

    /// <summary>The source no longer lets this device listen ("Không cho nghe"), until it plays again.</summary>
    public const string Removed = "removed";
}

/// <summary>Body of <c>POST /audio/listening/{sessionId}/control</c>: the source now lets this listener press media keys, or no longer.</summary>
public sealed record AudioControlBody(bool Allowed);

/// <summary>
/// Body of <c>POST /api/v1/chat/messages</c> (docs/15-chat.md §4): one message, its id made by the sender (32 hex digits,
/// time ordered). A <see cref="ChatKinds.Voice"/> message carries its Ogg Opus file in <paramref name="Audio"/>, how long
/// it plays and its waveform (base64 in JSON); kinds this version does not know are kept for a newer one.
/// </summary>
/// <param name="ReplyTo">The message answered, or "offer:" and a file card's offer (docs/18-chat-extras.md §4); older versions ignore it.</param>
public sealed record ChatMessageBody(
    string Id, DateTimeOffset SentAt, string Kind, string? Text = null, int? DurationMs = null, byte[]? Wave = null, byte[]? Audio = null,
    string? ReplyTo = null);

/// <summary>Body of <c>POST /api/v1/chat/receipts</c>: the caller has read our messages up to this id.</summary>
public sealed record ChatReceiptBody(string ReadUpTo);

/// <summary>Body of <c>POST /api/v1/chat/recalls</c>: the caller takes back these messages it sent ("Thu hồi").</summary>
/// <param name="Offers">Offers taken back from the conversation (docs/15-chat.md §6.3); a version without them ignores it.</param>
public sealed record ChatRecallBody(IReadOnlyList<string> Ids, IReadOnlyList<string>? Offers = null);

/// <summary>
/// Body of <c>POST /api/v1/chat/edits</c> (docs/18-chat-extras.md §5): the caller changed the words of a text message it
/// sent; <paramref name="EditedAt"/> is on its clock, and an older edit never replaces a newer one.
/// </summary>
public sealed record ChatEditBody(string Id, string Text, DateTimeOffset EditedAt);

/// <summary>
/// Body of <c>POST /api/v1/chat/reactions</c> and <c>POST /api/v1/chat/groups/{groupId}/reactions</c>
/// (docs/18-chat-extras.md §6): the caller's reaction to a message of the conversation, one of the fixed set, or none to
/// take it away. <paramref name="At"/> is on its clock; an older reaction never replaces a newer one. Not passed on, so
/// not signed: it comes from the one who reacted.
/// </summary>
/// <param name="Key">On a group server, which does pass it on: the member's key, and <paramref name="Sig"/> their signature.</param>
public sealed record ChatReactionBody(string Id, string? Emoji, DateTimeOffset At, byte[]? Key = null, byte[]? Sig = null);

/// <summary>
/// Body of <c>POST /api/v1/chat/groups/{groupId}/messages</c> (docs/16-group-chat.md §4): a message of
/// <see cref="ChatMessageBody"/> to a whole group, signed by its author (the caller) with its device key
/// (<paramref name="AuthorKey"/>, a SubjectPublicKeyInfo whose hash is <paramref name="AuthorId"/>), so it stays the
/// author's whoever passes it on. <paramref name="AuthorName"/> is not signed: only shown while the member list has none.
/// </summary>
/// <param name="ReplyTo">As in <see cref="ChatMessageBody"/>; signed (docs/18-chat-extras.md §2).</param>
/// <param name="Mentions">DeviceIds named with "@", or "all"; signed.</param>
/// <param name="EditSig">
/// An edited text message (docs/18-chat-extras.md §5) is checked by its author's signed edit of
/// <paramref name="EditedAt"/>, not by <paramref name="Sig"/>, which signed the words before.
/// </param>
/// <param name="Number">
/// On a group server (docs/23-group-server.md §5.3): the author's own count of their messages in the group, signed, so
/// members notice one the server leaves out.
/// </param>
public sealed record GroupChatMessageBody(
    string Id, string AuthorId, string AuthorName, byte[] AuthorKey, DateTimeOffset SentAt, string Kind, byte[] Sig,
    string? Text = null, int? DurationMs = null, byte[]? Wave = null, byte[]? Audio = null, string? ReplyTo = null,
    IReadOnlyList<string>? Mentions = null, DateTimeOffset? EditedAt = null, byte[]? EditSig = null, long? Number = null);

/// <summary>Body of <c>POST /api/v1/chat/groups/{groupId}/edits</c>: the caller's new words for its message, signed.</summary>
public sealed record GroupChatEditBody(string Id, string Text, DateTimeOffset EditedAt, byte[] Sig);

/// <summary>Body of <c>POST /api/v1/chat/groups/{groupId}/recalls</c>: messages taken back, each with its signed recall.</summary>
/// <param name="Offers">The caller's offers to the group taken back from the conversation (docs/16-group-chat.md §6.3).</param>
/// <param name="ServerOffers">Those that went through the group server, signed: it passes them on to members.</param>
public sealed record GroupChatRecallBody(
    IReadOnlyList<GroupChatRecall> Recalls, IReadOnlyList<string>? Offers = null, IReadOnlyList<GroupChatRecall>? ServerOffers = null);

/// <param name="Key">On a group server, with the time and number of the message: for members who never had it.</param>
public sealed record GroupChatRecall(string Id, byte[] Sig, byte[]? Key = null, DateTimeOffset? SentAt = null, long? Number = null);

/// <summary>Body of <c>POST /api/v1/chat/groups/{groupId}/read</c> on a group server: the caller has read its log up to there.</summary>
public sealed record GroupReadBody(long Seq);

/// <summary>
/// Answer of <c>GET /api/v1/chat/groups/{groupId}/feed?after=</c> on a group server (docs/23-group-server.md §5.3):
/// what its log has for the caller after that place, in order.
/// </summary>
/// <param name="Next">Where to go on from.</param>
/// <param name="More">Not all of it fitted.</param>
/// <param name="Floor">Up to here the server no longer has the log, or does not show it to the caller.</param>
/// <param name="Joined">Up to here it was written before the caller joined.</param>
/// <param name="Number">The number of the caller's newest message there.</param>
public sealed record GroupFeedResponse(IReadOnlyList<GroupFeedEntry> Entries, long Next, bool More, long Floor, long Joined, long Number);

/// <param name="Author">Who wrote, edited, took back or reacted; for "delivered" and "read", which member did.</param>
/// <param name="UpTo">"delivered" and "read": the caller's messages up to that place.</param>
/// <param name="OfferId">"withdrawn" and "taken": which files.</param>
public sealed record GroupFeedEntry(
    long Seq, string Kind, string Author, GroupChatMessageBody? Message = null, GroupChatEditBody? Edit = null, GroupChatRecall? Recall = null,
    ChatReactionBody? Reaction = null, long? UpTo = null, GroupOfferBody? Offer = null, string? OfferId = null);

public static class GroupFeedKinds
{
    public const string Message = "message";
    public const string Edit = "edit";
    public const string Recall = "recall";
    public const string Reaction = "reaction";
    public const string Delivered = "delivered";
    public const string Read = "read";

    /// <summary>Files the server keeps for the group.</summary>
    public const string Offer = "offer";

    /// <summary>"Ngừng chia sẻ": the server no longer has them.</summary>
    public const string Withdrawn = "withdrawn";

    /// <summary>"Thu hồi" on the card of files, signed like a message's.</summary>
    public const string OfferRecall = "offer-recall";

    /// <summary>To the author of files only: a member has downloaded them all.</summary>
    public const string Taken = "taken";
}

public static class ChatKinds
{
    public const string Text = "text";
    public const string Voice = "voice";

    /// <summary>Taken back by its sender: shown as "Tin nhắn đã được thu hồi" on both sides. Never sent as a message.</summary>
    public const string Recalled = "recalled";
}

/// <summary>Stable error codes in problem+json responses (docs/05-protocol.md §3).</summary>
public static class ApiErrorCodes
{
    public const string NotTrusted = "not_trusted";
    public const string RateLimited = "rate_limited";
    public const string NotFound = "not_found";
    public const string InvalidRequest = "invalid_request";
    public const string NotRecipient = "not_recipient";

    /// <summary>
    /// The caller is not in that group, as far as this device's member list says. Unlike <see cref="NotTrusted"/>, which
    /// is also what a version without the route answers, it may be a list a few seconds behind: worth trying again.
    /// </summary>
    public const string NotMember = "not_member";

    /// <summary>A command to a group server from someone who is not (or no longer) an owner allowed to give it.</summary>
    public const string NotOwner = "not_owner";

    /// <summary>In an encrypted group, a command or key made without knowing the newest command or key: get it and try again.</summary>
    public const string OutOfDate = "out_of_date";

    /// <summary>A group server has a message of that author with that number or a later one: number it again.</summary>
    public const string NumberTaken = "number_taken";

    /// <summary>A group with "Chỉ nhắn khi Host online" while this device has not heard from its Host lately: later.</summary>
    public const string HostOffline = "host_offline";
    public const string OfferClosed = "offer_closed";
    public const string SourceChanged = "source_changed";
    public const string Busy = "busy";

    /// <summary>A group server keeps as much for that group as IT lets it (policy <c>GroupServerFileQuotaGB</c>).</summary>
    public const string QuotaExceeded = "quota_exceeded";

    /// <summary>A group server has no room left on its disk.</summary>
    public const string ServerFull = "server_full";

    /// <summary>What reached the group server is not what its author signed.</summary>
    public const string HashMismatch = "hash_mismatch";
    public const string PasswordRequired = "password_required";
    public const string WrongPassword = "wrong_password";

    /// <summary>The source no longer lets this device listen, until it turns playing off and on again.</summary>
    public const string Removed = "removed";
    public const string Internal = "internal_error";
}
