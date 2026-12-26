using Accounts.Domain.Common;

namespace Accounts.Domain.Moderation;

/// <summary>Why someone reports an item: one list for every app.</summary>
public enum ReportCategory
{
    Spam,
    Harassment,
    Unsafe,
    Illegal,
    Copyright,
    Impersonation,
    Malware,
    Other
}

public enum CaseState
{
    /// <summary>Has reports no moderator has decided on.</summary>
    Open,

    /// <summary>The author asked for another look at a moderator's decision.</summary>
    Appealed,

    /// <summary>Decided.</summary>
    Closed
}

/// <summary>The item as the first person to report this version of it saw it. Text nobody here wrote: never HTML or Markdown.</summary>
public sealed record ReportedCopy(string Version, string Url, string? Title, string? Text, string? Context);

/// <summary>
/// One reported item of an app, for good (saas-design.md 12.18): new reports and an appeal open the same case again. A
/// moderator decides one thing, hidden or shown, and the app follows (<see cref="ReportDecision"/>). Its author is a
/// workspace: a person's Personal workspace, or a Team.
/// </summary>
public sealed class ReportCase
{
    public const int ProductMaxLength = 64;
    public const int KindMaxLength = 32;
    public const int ItemIdMaxLength = 64;
    public const int VersionMaxLength = 64;
    public const int UrlMaxLength = 2000;
    public const int TitleMaxLength = 200;
    public const int TextMaxLength = 10_000;
    public const int ContextMaxLength = 2000;

    /// <summary>The kind of a person or a Team as a whole. Hiding it suspends them in every app. The item ID is the workspace's.</summary>
    public const string ProfileKind = "profile";

    /// <summary>The kind of an app's agent. The item ID is the agent's.</summary>
    public const string AgentKind = "agent";

    /// <summary>The <see cref="Product"/> of a profile, which belongs to every app.</summary>
    public const string EveryProduct = "accounts";

    /// <summary>An item is hidden until a moderator looks when this many different people have reported it.</summary>
    public const int PeopleToHide = 3;

    /// <summary>How long the copy, its pictures and the reports are kept after the case closes.</summary>
    public static readonly TimeSpan CopyRetention = TimeSpan.FromDays(90);

    private readonly List<Report> _reports = [];
    private readonly List<ReportDecision> _decisions = [];

    private ReportCase()
    {
    }

    public string Id { get; private set; } = string.Empty;

    public string Product { get; private set; } = string.Empty;

    public string Kind { get; private set; } = string.Empty;

    /// <summary>The app's own ID of the item.</summary>
    public string ItemId { get; private set; } = string.Empty;

    /// <summary>The workspace that published it.</summary>
    public string AuthorWorkspaceId { get; private set; } = string.Empty;

    /// <summary>The app's word for the item as copied. It changes whenever what the public sees changes.</summary>
    public string Version { get; private set; } = string.Empty;

    /// <summary>Null once the copy is deleted (<see cref="DeleteCopy"/>), and for a profile nobody reported.</summary>
    public string? Url { get; private set; }

    public string? Title { get; private set; }

    public string? Text { get; private set; }

    public string? Context { get; private set; }

    public CaseState State { get; private set; }

    public bool Hidden { get; private set; }

    /// <summary>Since when it waits for a moderator, or waited the last time.</summary>
    public DateTime OpenedAt { get; private set; }

    public DateTime? ClosedAt { get; private set; }

    /// <summary>
    /// Since when it can't wait for its turn, or null: someone called it unsafe, illegal or malware, or reports hid it. A
    /// decision ends that.
    /// </summary>
    public DateTime? UrgentAt { get; private set; }

    /// <summary>Changes with every mutation (the concurrency token), so two reports can't both be the third.</summary>
    public uint Revision { get; private set; }

    public IReadOnlyCollection<Report> Reports => _reports;

    /// <summary>In any order: <see cref="ReportDecision.Id"/> sorts them.</summary>
    public IReadOnlyCollection<ReportDecision> Decisions => _decisions;

    public static ReportCase Create(string product, string kind, string itemId, string authorWorkspaceId, DateTime now) => new()
    {
        Id = Ids.New(Ids.ReportCase, now),
        Product = kind == ProfileKind ? EveryProduct : product,
        Kind = kind,
        ItemId = itemId,
        AuthorWorkspaceId = authorWorkspaceId,
        State = CaseState.Closed,
        OpenedAt = now
    };

    /// <summary>The person's report that no moderator has decided on yet, or null.</summary>
    public Report? OpenReportBy(string accountId) => _reports.FirstOrDefault(r => r.ReporterAccountId == accountId && r.DecidedAt is null);

    /// <summary>
    /// Keeps what is reported, so that a moderator can judge it when the item has changed or is gone. The first copy of a
    /// version stays.
    /// </summary>
    /// <returns>True when it is new, and the pictures have to be replaced too.</returns>
    public bool KeepCopy(ReportedCopy copy)
    {
        if (Url is not null && Version == copy.Version)
            return false;
        Version = copy.Version;
        Url = copy.Url;
        Title = Clip(copy.Title, TitleMaxLength);
        Text = Clip(copy.Text, TextMaxLength);
        Context = Clip(copy.Context, ContextMaxLength);
        Revision++;
        return true;
    }

    /// <summary>Forgets what the item said (<see cref="CopyRetention"/>). The caller deletes the pictures and the reports.</summary>
    public void DeleteCopy()
    {
        Url = Title = Text = Context = null;
        Revision++;
    }

    /// <summary>
    /// Adds a person's report on the version <see cref="KeepCopy"/> kept, opening the case (again), and hides the item when
    /// <see cref="PeopleToHide"/> different people have reported it. Reports on a version that a moderator decided to
    /// leave visible don't count, and a profile or an agent always waits for a moderator.
    /// </summary>
    /// <returns>The report, and the decision when this one hid the item.</returns>
    public (Report Report, ReportDecision? Hidden) AddReport(
        string reporterAccountId, string product, ReportCategory category, string? reason, DateTime now)
    {
        var report = _reports.FirstOrDefault(r => r.ReporterAccountId == reporterAccountId);
        if (report is null)
            _reports.Add(report = Report.Create(Id, reporterAccountId, now));
        report.Write(product, category, Clip(reason, Report.ReasonMaxLength), Version, now);
        Revision++;
        if (State == CaseState.Closed)
        {
            // A moderator has just hidden it, and the app hasn't followed yet.
            if (Hidden)
            {
                report.Decided(now);
                return (report, null);
            }
            Open(CaseState.Open, now);
        }

        var left = _decisions.Where(d => d.ModeratorAccountId is not null && !d.Hidden).Select(d => d.Version).ToHashSet(StringComparer.Ordinal);
        var hide = !Hidden && Kind is not (ProfileKind or AgentKind) &&
                   _reports.Count(r => r.DecidedAt is null && !left.Contains(r.Version)) >= PeopleToHide;
        if (hide || (category is ReportCategory.Unsafe or ReportCategory.Illegal or ReportCategory.Malware && !left.Contains(Version)))
            UrgentAt ??= now;
        return (report, hide ? Record(hidden: true, reason: null, moderatorAccountId: null, now) : null);
    }

    /// <summary>A moderator's decision: hides the item or shows it (again), and closes the case.</summary>
    public ReportDecision Decide(string moderatorAccountId, bool hidden, string reason, DateTime now)
    {
        if (State == CaseState.Closed && Hidden == hidden)
            throw DomainException.Conflict("already-decided", hidden ? "This is already hidden." : "This is already shown.");
        foreach (var report in _reports.Where(r => r.DecidedAt is null))
            report.Decided(now);
        State = CaseState.Closed;
        ClosedAt = now;
        UrgentAt = null;
        return Record(hidden, Clip(reason, ReportDecision.ReasonMaxLength), moderatorAccountId, now);
    }

    /// <summary>
    /// Until when the author can ask for another look at <paramref name="decision"/>, or null. That goes for a moderator's
    /// last decision to hide the item, once: the answer to an appeal is final.
    /// </summary>
    public DateTime? AppealableUntil(ReportDecision decision, DateTime now)
    {
        var until = decision.DecidedAt + ReportAppeal.Window;
        var isLast = _decisions.All(d => d.Id <= decision.Id);
        var before = _decisions.Where(d => d.Id < decision.Id).MaxBy(d => d.Id);
        return decision is { Hidden: true, ModeratorAccountId: not null, Appeal: null } && isLast && before?.Appeal is null && now < until
            ? until : null;
    }

    /// <summary>The author asks for another look, which opens the case again.</summary>
    public ReportAppeal Appeal(ReportDecision decision, string accountId, string text, DateTime now)
    {
        if (AppealableUntil(decision, now) is null)
            throw DomainException.Conflict("appeal-closed", "This decision can't be appealed any more.");
        Open(CaseState.Appealed, now);
        Revision++;
        return decision.AddAppeal(accountId, text, now);
    }

    private void Open(CaseState state, DateTime now)
    {
        State = state;
        OpenedAt = now;
        ClosedAt = null;
    }

    private ReportDecision Record(bool hidden, string? reason, string? moderatorAccountId, DateTime now)
    {
        Hidden = hidden;
        Revision++;
        var decision = ReportDecision.Create(Id, hidden, reason, moderatorAccountId, Version, now);
        _decisions.Add(decision);
        return decision;
    }

    private static string? Clip(string? value, int maxLength) =>
        string.IsNullOrWhiteSpace(value) ? null : StoredText.Clip(value.Trim(), maxLength);
}

/// <summary>One person's report on a case. Reporting the item again after a decision writes over it.</summary>
public sealed class Report
{
    public const int ReasonMaxLength = 1000;

    /// <summary>How many reports one person can send in a day, over all apps.</summary>
    public const int DailyLimit = 20;

    private Report()
    {
    }

    public string Id { get; private set; } = string.Empty;

    public string CaseId { get; private set; } = string.Empty;

    public string ReporterAccountId { get; private set; } = string.Empty;

    /// <summary>The app it was sent from: the case's, except for a profile.</summary>
    public string Product { get; private set; } = string.Empty;

    public ReportCategory Category { get; private set; }

    public string? Reason { get; private set; }

    /// <summary>The version of the item it is about.</summary>
    public string Version { get; private set; } = string.Empty;

    public DateTime CreatedAt { get; private set; }

    /// <summary>When a moderator decided on it.</summary>
    public DateTime? DecidedAt { get; private set; }

    internal static Report Create(string caseId, string reporterAccountId, DateTime now) => new()
    {
        Id = Ids.New(Ids.Report, now),
        CaseId = caseId,
        ReporterAccountId = reporterAccountId
    };

    internal void Write(string product, ReportCategory category, string? reason, string version, DateTime now)
    {
        Product = product;
        Category = category;
        Reason = reason;
        Version = version;
        CreatedAt = now;
        DecidedAt = null;
    }

    internal void Decided(DateTime now) => DecidedAt = now;
}

/// <summary>A small picture of the reported item.</summary>
public sealed class ReportImage
{
    public const int MaxCount = 4;
    public const int MaxBytes = 300 * 1024;

    private ReportImage()
    {
    }

    public long Id { get; private set; }

    public string CaseId { get; private set; } = string.Empty;

    public string Type { get; private set; } = string.Empty;

    public byte[] Data { get; private set; } = [];

    public static ReportImage Create(string caseId, string type, byte[] data) => new() { CaseId = caseId, Type = type, Data = data };

    /// <summary>True for a WebP, JPEG or PNG whose first bytes are what <paramref name="type"/> says.</summary>
    public static bool IsPicture(string? type, ReadOnlySpan<byte> data) => type switch
    {
        "image/webp" => data.Length > 12 && data[..4].SequenceEqual("RIFF"u8) && data[8..12].SequenceEqual("WEBP"u8),
        "image/jpeg" => data.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]),
        "image/png" => data.StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]),
        _ => false
    };
}
