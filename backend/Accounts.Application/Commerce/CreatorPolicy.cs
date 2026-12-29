namespace Accounts.Application.Commerce;

/// <summary>Snapshotted at checkout. USD amounts are integer cents and 100 basis points is one percent.</summary>
public sealed record CreatorPolicy(int BasisPoints, long MinimumCents, long MaximumCents, long PayoutCents,
    int HoldDays, int RefundDays, int Revision);

public sealed record SellerApplication(string Terms, bool Adult, string Country, bool AcceptsTerms, bool OwnsRights,
    string Description, int Revision, string TermsUrl, int PolicyRevision);

public sealed record ApplicationStatus(string Status, int Revision, string Terms, string? Reason, DateTime SubmittedAt);
public sealed record CreatorProgram(string Terms, string TermsUrl, CreatorPolicy Policy, ApplicationStatus? Application);
