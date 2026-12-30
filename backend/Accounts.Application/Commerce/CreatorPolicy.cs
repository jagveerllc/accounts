using Jagveer.Platform.Contracts.Accounts;

namespace Accounts.Application.Commerce;

public sealed record SellerApplication(string Terms, bool Adult, string Country, bool AcceptsTerms, bool OwnsRights,
    string Description, int Revision, string TermsUrl, int PolicyRevision);

public sealed record ApplicationStatus(string Status, int Revision, string Terms, string? Reason, DateTime SubmittedAt);
public sealed record CreatorProgram(string Terms, string TermsUrl, CreatorPolicy Policy, ApplicationStatus? Application);
