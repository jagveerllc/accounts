using Accounts.Application.Catalog;
using Accounts.Domain.Common;
using Accounts.Domain.Entitlements;
using Accounts.Domain.Workspaces;

namespace Accounts.Application.Administration;

// Constructed only inside the private provider. No HTTP endpoint accepts this type as input.
public sealed class AccessReview
{
    internal AdministrationGrant Grant { get; }
    internal string Fingerprint { get; }
    private readonly string _revision;

    /// <summary>The item and the revision of an action that starts something new.</summary>
    internal const string New = "new";

    internal AccessReview(AdministrationGrant grant, string resource, string action, AdminChange command)
    {
        Grant = grant;
        _revision = command.Revision;
        Fingerprint = CatalogProposal.Digest(new { grant.Subject, resource, action, command });
    }

    internal void Check(string revision)
    {
        if (_revision != revision)
            throw DomainException.Conflict("stale-revision", _revision == New
                ? "There is already a decision about this subject. Search for it in the list."
                : "Refresh access before making this decision.");
    }

    internal static string Admission(string mode, Guid? prior) =>
        prior == null ? New : CatalogProposal.Digest(new { mode, prior });
    internal static string Member(ProductCatalog catalog, string instance, WorkspaceMember member, Guid? prior) =>
        CatalogProposal.Digest(new { catalog.Revision, instance, member.WorkspaceId, member.AccountId,
            member.Role, member.JoinedAt.Ticks, prior });
    internal static string Entitlement(ProductCatalog catalog, string instance, string workspace,
        OperatorDecision? grant, OperatorDecision? hold, uint version, DateTime now) =>
        CatalogProposal.Digest(new { catalog.Revision, instance, workspace, grant = grant?.Id, hold = hold?.Id,
            expired = grant?.ExpiresAt <= now, version });

    internal static DomainException Denied() =>
        DomainException.Forbidden("administration-denied", "This operator cannot decide access to that target.");
}
