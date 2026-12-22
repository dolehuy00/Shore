using Shore.Core.Identity;
using Shore.Engine.Api;

namespace Shore.Engine.Transfers;

// ───────────── Sending ─────────────

public enum OfferState
{
    Open,
    Withdrawn,
    Expired,

    /// <summary>Every recipient finished or declined.</summary>
    Done,
}

public enum RecipientState
{
    /// <summary>Not delivered yet (recipient offline); retried when it comes online.</summary>
    Pending,
    Delivered,
    Downloading,
    Completed,

    /// <summary>Took some of the files; may come back for the rest while the offer is open.</summary>
    Partial,
    Failed,
    Declined,
}

/// <param name="IsLocked">Another program has it open for writing; it can only be sent as a temporary copy.</param>
public sealed record PreparedFile(string RelativePath, string SourcePath, long Size, DateTimeOffset ModifiedAt, bool IsDirectory, bool IsLocked);

/// <param name="Unreadable">Paths skipped because they could not be read (no permission, gone).</param>
public sealed record PreparedOffer(IReadOnlyList<PreparedFile> Files, IReadOnlyList<string> Unreadable)
{
    public long TotalBytes => Files.Sum(f => f.Size);

    public IReadOnlyList<PreparedFile> LockedFiles => [.. Files.Where(f => f.IsLocked)];
}

public sealed record SentRecipient(DeviceId DeviceId, RecipientState State, long BytesServed);

/// <summary>What the "Đã gửi" page shows about one offer.</summary>
/// <param name="GroupId">Sent to fellow members of this group rather than to contacts.</param>
/// <param name="Sources">Where each file (not folder) is read from: a path, or a location of the OS such as content://.</param>
/// <param name="Server">
/// The group server it goes to for the whole group (docs/23-group-server.md §5.4): first of <paramref name="Recipients"/>,
/// before the members that have downloaded it from there.
/// </param>
/// <param name="ServerError">Why the server did not take it, an <see cref="ApiErrorCodes"/>.</param>
public sealed record SentOffer(
    string OfferId,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt,
    string? Note,
    long TotalBytes,
    IReadOnlyList<string> Paths,
    OfferState State,
    bool HasChangedFiles,
    IReadOnlyList<SentRecipient> Recipients,
    string? GroupId = null,
    IReadOnlyList<string>? Sources = null,
    bool Recalled = false,
    DeviceId? Server = null,
    string? ServerError = null)
{
    /// <summary>How far it got to the group server; null when it goes straight to its recipients.</summary>
    public SentRecipient? Upload => Server is { } server ? Recipients.First(r => r.DeviceId == server) : null;

    /// <summary>The people it is for, as far as known: on a group server, those that have it.</summary>
    public IReadOnlyList<SentRecipient> People => Server is { } server ? [.. Recipients.Where(r => r.DeviceId != server)] : Recipients;

    /// <summary>Nobody can have it yet.</summary>
    public bool ReachedNobody => Upload is { } upload ? upload.State != RecipientState.Completed : Recipients.All(r => r.State == RecipientState.Pending);

    /// <summary>"Ngừng chia sẻ" does something: it is open, or on a group server for members to download.</summary>
    public bool CanWithdraw => State == OfferState.Open || (Server is not null && State == OfferState.Done && Paths.Count > 0);
}

// ───────────── Receiving ─────────────

public enum InboxState
{
    New,
    Downloading,
    Completed,

    /// <summary>The files the user picked arrived; the others can still be downloaded while the offer is open.</summary>
    Partial,

    /// <summary>Some files failed (or the whole download did); can be retried while the offer is open.</summary>
    Failed,
    Cancelled,
    Declined,
    Withdrawn,
    Expired,
}

public enum InboxFileState
{
    Available,
    Downloading,
    Completed,
    Failed,
}

/// <param name="PreviewPath">The small copy of a picture fetched to show before it is downloaded (docs/19-transfers-preview.md §7).</param>
public sealed record InboxFile(
    string FileId, string RelativePath, long Size, bool IsDirectory, InboxFileState State, string? FinalPath, string? Error, string? PreviewPath = null);

/// <summary>What the "Hộp nhận" page shows about one offer.</summary>
/// <param name="ReconnectingUntil">Set while the connection dropped and the download is retrying.</param>
/// <param name="SentAt">When the sender made it, on its clock and never later than <paramref name="ReceivedAt"/>: an offer
/// delivered once this device came online keeps its place among the messages (docs/15-chat.md §6.3).</param>
/// <param name="Recalled">The sender took it back from the conversation ("Thu hồi").</param>
/// <param name="Server">The group server the files come from, whether the sender is online or not (docs/23-group-server.md §5.4).</param>
public sealed record ReceivedOffer(
    DeviceId SenderId,
    string OfferId,
    string? Note,
    long TotalBytes,
    DateTimeOffset ReceivedAt,
    DateTimeOffset ExpiresAt,
    InboxState State,
    long BytesReceived,
    DateTimeOffset? ReconnectingUntil,
    string? Error,
    IReadOnlyList<InboxFile> Files,
    DateTimeOffset SentAt,
    bool Recalled,
    string? GroupId = null,
    DeviceId? Server = null)
{
    /// <summary>The device that has to be online to download it.</summary>
    public DeviceId Source => Server ?? SenderId;
}
