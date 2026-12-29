using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Accounts.Application.Abstractions;
using Accounts.Application.Accounts;
using Accounts.Application.Administration;
using Accounts.Application.BugReports;
using Accounts.Application.Catalog;
using Accounts.Application.Commerce;
using Accounts.Application.Common;
using Accounts.Application.Profiles;
using Accounts.Domain.Accounts;
using Accounts.Domain.Common;
using Accounts.Domain.Entitlements;
using Accounts.Domain.Moderation;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Accounts.Application.Moderation;

/// <summary>Non-secret transfer metadata approved after reconciling Administration's import.</summary>
public sealed class LegacyReceipt
{
    public string Product { get; set; } = "";
    public string Instance { get; set; } = "";
    public string Digest { get; set; } = "";
    public string SourceRevision { get; set; } = "";
}

/// <summary>
/// Verify the frozen source before enabling a migrated installation. Retain an append-only proof so a
/// subsequent deployment cannot silently reactivate legacy writers, or accept a different transfer.
/// </summary>
public sealed class LegacyCutover(IAccountsDbContext db, IOptions<ProfileSupportOptions> settings,
    IOptions<AdministrationOptions> administration, IOptions<OperatorOptions> operators, IOptions<MarketplaceOptions> market,
    TimeProvider time)
{
    public const string Resource = "moderation-cutover";
    private static readonly Guid Marker = new("311e5046-b1f5-466b-aa3d-f49be4292249");
    private sealed record Version(string Id, string Product, string Kind, uint Revision, bool Hidden, CaseState State)
    {
        public bool Identity => Product == ReportCase.EveryProduct || Kind is ReportCase.ProfileKind or ReportCase.AgentKind;
    }
    private static string Line(Version row) =>
        string.Create(CultureInfo.InvariantCulture, $"{row.Id}|{row.Revision}|{(row.Hidden ? "true" : "false")}|{row.State}\n");

    private static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    private static string Proof(Version row) => Hash(row.Product + "|" + row.Kind + "|" + Line(row));

    public async Task VerifyAsync(CancellationToken ct)
    {
        var policy = settings.Value;
        var journal = db.StaffDecisions.AsNoTracking().Where(d => d.Resource == Resource);
        if (!policy.LegacyDisabled)
        {
            if (await journal.AnyAsync(ct))
                throw new InvalidOperationException("Legacy moderation cannot be reactivated on a retired database.");
            return;
        }
        if (administration.Value is not { Enabled: true, ManageAccess: true, ManageIdentity: true } ||
            operators.Value.Subjects.Length != 0 || market.Value.Enabled && !administration.Value.ManageMarketplace)
            throw new InvalidOperationException("Remove legacy operator subjects and delegate access, identity and any enabled marketplace first.");

        await db.RetryTransactionAsync(async (_, token) =>
        {
            await db.LockLegacyModerationAsync(token);
            if (await db.NotificationEmails.AnyAsync(e => e.SentAt == null && e.DroppedAt == null &&
                (e.Kind == NotificationKind.BugReport || e.IdempotencyKey != null &&
                (e.IdempotencyKey.StartsWith("reports-waiting:") || e.IdempotencyKey.StartsWith("decision:") ||
                 e.IdempotencyKey.StartsWith("report:"))), token))
                throw new InvalidOperationException("Drain legacy report notifications and bug mail before freezing.");
            var prior = await journal.SingleOrDefaultAsync(d => d.Id == Marker, token);
            if (policy.FreezeLegacy)
            {
                if (prior != null) throw new InvalidOperationException("Cannot unpin a retired installation by entering freeze mode.");
                return true;
            }

            var receipts = policy.LegacyReceipts.OrderBy(r => r.Product, StringComparer.Ordinal).ToArray();
            var digest = CatalogProposal.Digest(new { policy.InstanceId, receipts });
            var source = await db.ReportCases.AsNoTracking()
                .Select(c => new Version(c.Id, c.Product, c.Kind, c.Revision, c.Hidden, c.State)).ToListAsync(token);
            // Global profiles and product-bound agents belong to the identity bridge. Never strand a hold,
            // a pending report or an appeal by importing either kind into an ordinary item queue.
            if (source.Any(c => c.Identity && (c.Hidden || c.State != CaseState.Closed)))
                throw new InvalidOperationException("Reconcile every legacy profile and agent case before retiring.");
            if (prior != null)
            {
                // Customer erasure can legitimately remove a source row after cutover. A new or changed row is never valid.
                var approved = await journal.Where(d => d.Id != Marker).Select(d => d.Fingerprint).ToHashSetAsync(token);
                if (prior.Fingerprint != digest || source.Any(c => !approved.Contains(Proof(c))))
                    throw new InvalidOperationException("The pinned transfer or its frozen source has changed.");
                return true;
            }
            var groups = source.Where(c => !c.Identity).ToLookup(c => c.Product);
            foreach (var product in groups)
                if (!receipts.Any(r => r.Product == product.Key))
                    throw new InvalidOperationException("Every legacy product with cases needs a reconciled import receipt.");
            foreach (var receipt in receipts)
            {
                var revision = Hash(string.Concat(groups[receipt.Product].OrderBy(c => c.Id, StringComparer.Ordinal).Select(Line)));
                if (receipt.SourceRevision != revision)
                    throw new InvalidOperationException("A migration receipt does not match the frozen Accounts case revisions.");
            }
            var now = time.GetUtcNow().UtcDateTime;
            StaffDecision Pin(Guid id, string stage, string fingerprint) => new()
            {
                Id = id, Resource = Resource, Stage = stage, ActorId = "system", Action = "retire",
                Target = policy.InstanceId, Revision = digest, Reason = "Reconciled legacy moderation import",
                Fingerprint = fingerprint, RecordedAt = now
            };
            db.StaffDecisions.Add(Pin(Marker, "retired", digest));
            db.StaffDecisions.AddRange(source.Select(row => Pin(Guid.NewGuid(), "source", Proof(row))));
            await db.SaveChangesAsync(token);
            return true;
        }, ct);
    }
}

/// <summary>Protect in-process callers as well as retired HTTP routes. Keep the visibility reader operational.</summary>
public sealed class LegacyModerationGuard<TRequest, TResponse>(IOptions<ProfileSupportOptions> settings)
    : IPipelineBehavior<TRequest, TResponse> where TRequest : notnull
{
    public Task<TResponse> Handle(TRequest request, RequestHandlerDelegate<TResponse> next, CancellationToken cancellationToken)
    {
        if (settings.Value.LegacyDisabled && request is SendBugReportCommand or
            ListCasesQuery or GetCaseQuery or DecideCaseCommand or DecideProfileCommand or
            AppealDecisionCommand or ListContentDecisionsQuery or GetProfileForModeratorQuery)
            throw DomainException.Forbidden("administration-denied", "Reporting and appeals have moved to Support.");
        return next(cancellationToken);
    }
}
