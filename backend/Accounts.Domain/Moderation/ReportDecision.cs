using Accounts.Domain.Common;

namespace Accounts.Domain.Moderation;

/// <summary>
/// "Hide this item" or "show it": one entry of the list the apps read (<c>GET /v1/report-decisions</c>). A moderator made
/// it, or nobody: three different people reported the item and it is hidden until a moderator looks.
/// <see cref="Id"/> is the list's cursor. The database gives it out while the table is locked, so the IDs are in commit
/// order (<c>AccountsDbContext</c>), and one that was deleted with its author never comes back.
/// </summary>
public sealed class ReportDecision
{
    public const int ReasonMaxLength = 1000;

    private ReportDecision()
    {
    }

    public long Id { get; private set; }

    public string CaseId { get; private set; } = string.Empty;

    public bool Hidden { get; private set; }

    /// <summary>What the moderator wrote for the author. Null when nobody decided.</summary>
    public string? Reason { get; private set; }

    public string? ModeratorAccountId { get; private set; }

    /// <summary>The version of the item it is about.</summary>
    public string Version { get; private set; } = string.Empty;

    public DateTime DecidedAt { get; private set; }

    public ReportAppeal? Appeal { get; private set; }

    internal static ReportDecision Create(
        string caseId, bool hidden, string? reason, string? moderatorAccountId, string version, DateTime now) => new()
        {
            CaseId = caseId,
            Hidden = hidden,
            Reason = reason,
            ModeratorAccountId = moderatorAccountId,
            Version = version,
            DecidedAt = now
        };

    internal ReportAppeal AddAppeal(string accountId, string text, DateTime now) =>
        Appeal = ReportAppeal.Create(Id, accountId, text, now);
}

/// <summary>What the author answered to a moderator's decision. The case's next decision answers it.</summary>
public sealed class ReportAppeal
{
    public const int TextMaxLength = 2000;

    /// <summary>How long after the decision it can be sent.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromDays(30);

    private ReportAppeal()
    {
    }

    public long DecisionId { get; private set; }

    /// <summary>Who sent it: the author, or an Owner or Admin of the Team.</summary>
    public string AccountId { get; private set; } = string.Empty;

    public string Text { get; private set; } = string.Empty;

    public DateTime CreatedAt { get; private set; }

    internal static ReportAppeal Create(long decisionId, string accountId, string text, DateTime now) => new()
    {
        DecisionId = decisionId,
        AccountId = accountId,
        Text = StoredText.Clip(text.Trim(), TextMaxLength),
        CreatedAt = now
    };
}
