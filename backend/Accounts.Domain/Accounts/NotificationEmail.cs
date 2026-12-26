using Accounts.Domain.Common;

namespace Accounts.Domain.Accounts;

/// <summary>What an email in the outbox (<see cref="NotificationEmail"/>) tells its recipient.</summary>
public enum NotificationKind
{
    /// <summary>Someone made the recipient an Owner or Admin of a Team (or changed their role to one).</summary>
    RoleChanged,

    /// <summary>The recipient is the Team's new Owner: someone transferred ownership to them.</summary>
    OwnershipReceived,

    /// <summary>The recipient transferred ownership of a Team to someone else, and is now its Admin.</summary>
    OwnershipHandedOver,

    /// <summary>Someone removed the recipient from a Team.</summary>
    RemovedFromTeam,

    /// <summary>Someone accepted the recipient's invitation and joined the Team.</summary>
    InvitationAccepted,

    /// <summary>The recipient's account was deleted. Sent to the address it had, kept here until then.</summary>
    AccountDeleted,

    /// <summary>An app's message about something that concerns the recipient (<see cref="NotificationPreferences.Activity"/>).</summary>
    AppActivity,

    /// <summary>An app's summary of what's new (<see cref="NotificationPreferences.Digest"/>).</summary>
    AppDigest,

    /// <summary>A decision about the recipient's content or account in an app. Can't be turned off; only Accounts sends it.</summary>
    AppNotice,

    /// <summary>Someone shared something in an app with an address, which may have no account.</summary>
    AppInvitation,

    /// <summary>Someone told whoever runs this installation what is wrong with an app.</summary>
    BugReport
}

/// <summary>
/// One email waiting to be sent: the outbox the notification worker sends from (saas-design.md 12.17). Membership and
/// security emails are added in the same transaction as the change they report (the activity entry, the accepted
/// invitation, the deleted account), so an email goes out exactly when the change was saved. Who and what are resolved
/// when it is sent (names as they are then); only an account deletion and an invitation keep the address, because no
/// account has it. An app's email and a bug report keep what they say. All of it is forgotten once the email is sent or dropped. Rows are
/// deleted <see cref="Retention"/> after they were sent or dropped.
/// </summary>
public sealed class NotificationEmail
{
    public const int AddressMaxLength = Account.EmailMaxLength;
    public const int RoleMaxLength = 16;
    public const int ErrorMaxLength = 500;
    public const int ProductMaxLength = 63;
    public const int IdempotencyKeyMaxLength = 200;

    /// <summary>How long an unsent email is still worth sending; after that it is dropped.</summary>
    public static readonly TimeSpan SendWindow = TimeSpan.FromDays(2);

    /// <summary>How long a sent or dropped row is kept.</summary>
    public static readonly TimeSpan Retention = TimeSpan.FromDays(30);

    /// <summary>Failed sends are retried this many times.</summary>
    public const int MaxAttempts = 8;

    private NotificationEmail()
    {
    }

    public long Id { get; private set; }

    public NotificationKind Kind { get; private set; }

    /// <summary>Who gets it, or who sends an <see cref="NotificationKind.AppInvitation"/> or a <see cref="NotificationKind.BugReport"/>.</summary>
    public string AccountId { get; private set; } = string.Empty;

    /// <summary>
    /// The address to send to, only for <see cref="NotificationKind.AccountDeleted"/> (the account's own is cleared) and
    /// <see cref="NotificationKind.AppInvitation"/>; null for the others, and once sent or dropped.
    /// </summary>
    public string? Address { get; private set; }

    /// <summary>The Team it is about, if any.</summary>
    public string? WorkspaceId { get; private set; }

    /// <summary>Who made the change: the person who changed the role, removed the recipient, received ownership.</summary>
    public string? ActorAccountId { get; private set; }

    /// <summary>The other person the email names: who joined (an accepted invitation), the new Owner (a handover).</summary>
    public string? SubjectAccountId { get; private set; }

    /// <summary>The role before the change, in lower case, when it has one.</summary>
    public string? FromRole { get; private set; }

    /// <summary>The role after the change, in lower case.</summary>
    public string? ToRole { get; private set; }

    /// <summary>The app that sends it, for the <c>App…</c> kinds, or that a bug report is about.</summary>
    public string? Product { get; private set; }

    /// <summary>The app's own key for this email: sending the same one again does nothing.</summary>
    public string? IdempotencyKey { get; private set; }

    /// <summary>What an app's email or a bug report says (JSON), until the email is sent or dropped.</summary>
    public string? Content { get; private set; }

    public DateTime CreatedAt { get; private set; }

    public DateTime NextAttemptAt { get; private set; }

    public int Attempts { get; private set; }

    public DateTime? SentAt { get; private set; }

    public string? LastError { get; private set; }

    /// <summary>Set when the email was given up: too old, failed too often, or no longer true or deliverable.</summary>
    public DateTime? DroppedAt { get; private set; }

    public static NotificationEmail RoleChanged(
        string recipientId, string workspaceId, string? actorId, string? fromRole, string toRole, DateTime now) =>
        Create(NotificationKind.RoleChanged, recipientId, workspaceId, now, actorId, fromRole: fromRole, toRole: toRole);

    public static NotificationEmail OwnershipReceived(string newOwnerId, string workspaceId, string previousOwnerId, DateTime now) =>
        Create(NotificationKind.OwnershipReceived, newOwnerId, workspaceId, now, previousOwnerId, toRole: "owner");

    public static NotificationEmail OwnershipHandedOver(string previousOwnerId, string workspaceId, string newOwnerId, DateTime now) =>
        Create(NotificationKind.OwnershipHandedOver, previousOwnerId, workspaceId, now, previousOwnerId, newOwnerId,
            "owner", "admin");

    public static NotificationEmail RemovedFromTeam(
        string recipientId, string workspaceId, string? actorId, string? fromRole, DateTime now) =>
        Create(NotificationKind.RemovedFromTeam, recipientId, workspaceId, now, actorId, fromRole: fromRole);

    public static NotificationEmail InvitationAccepted(
        string inviterId, string workspaceId, string joinedId, string role, DateTime now) =>
        Create(NotificationKind.InvitationAccepted, inviterId, workspaceId, now, joinedId, joinedId, toRole: role);

    /// <summary>To <paramref name="address"/>, the account's verified email before it was cleared.</summary>
    public static NotificationEmail AccountDeleted(string accountId, string address, DateTime now)
    {
        var email = Create(NotificationKind.AccountDeleted, accountId, null, now, accountId);
        email.Address = address.Length <= AddressMaxLength ? address : address[..AddressMaxLength];
        return email;
    }

    /// <summary>An app's email of an <c>App…</c> kind.</summary>
    public static NotificationEmail FromApp(
        NotificationKind kind, string product, string recipientId, string idempotencyKey, string content, DateTime now)
    {
        var email = Create(kind, recipientId, null, now, null);
        email.Product = product;
        email.IdempotencyKey = idempotencyKey;
        email.Content = content;
        return email;
    }

    /// <summary>To <paramref name="address"/>, from the person who shared something with it in an app.</summary>
    public static NotificationEmail Invitation(
        string product, string senderId, string address, string idempotencyKey, string content, DateTime now)
    {
        var email = FromApp(NotificationKind.AppInvitation, product, senderId, idempotencyKey, content, now);
        email.Address = address;
        return email;
    }

    /// <summary>To the installation's address for them, from the person who saw what is wrong.</summary>
    public static NotificationEmail BugReport(string product, string reporterId, string content, DateTime now)
    {
        var email = Create(NotificationKind.BugReport, reporterId, null, now, reporterId);
        email.Product = product;
        email.Content = content;
        return email;
    }

    private static NotificationEmail Create(
        NotificationKind kind, string recipientId, string? workspaceId, DateTime now, string? actorId,
        string? subjectId = null, string? fromRole = null, string? toRole = null) => new()
        {
            Kind = kind,
            AccountId = recipientId,
            WorkspaceId = workspaceId,
            ActorAccountId = actorId,
            SubjectAccountId = subjectId,
            FromRole = fromRole,
            ToRole = toRole,
            CreatedAt = now,
            NextAttemptAt = now
        };

    public bool IsDue => SentAt is null && DroppedAt is null;

    public void MarkSent(DateTime now)
    {
        SentAt = now;
        LastError = null;
        Attempts++;
        Address = null;
        Content = null;
    }

    /// <summary>Schedules another attempt with backoff (1, 2, 4, ... minutes), or drops it after <see cref="MaxAttempts"/>.</summary>
    public void Failed(string error, DateTime now)
    {
        Attempts++;
        LastError = StoredText.Clip(error, ErrorMaxLength);
        if (Attempts >= MaxAttempts)
            Drop(LastError, now);
        else
            NextAttemptAt = now + TimeSpan.FromMinutes(Math.Pow(2, Attempts - 1));
    }

    public void Drop(string reason, DateTime now)
    {
        LastError = StoredText.Clip(reason, ErrorMaxLength);
        DroppedAt = now;
        Address = null;
        Content = null;
    }
}
