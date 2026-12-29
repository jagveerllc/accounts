using System.Globalization;
using Accounts.Application.Abstractions;
using Accounts.Application.Billing;
using Accounts.Application.Catalog;
using Accounts.Application.Common;
using Accounts.Domain.Billing;
using Accounts.Domain.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Accounts.Application.Administration;

/// <summary>Trusted release inputs are read once. No file name or catalog JSON is accepted from an operator request.</summary>
public sealed class CatalogReviewContext
{
    public CatalogActivation? Activation { get; }
    public bool SoleOperator { get; }
    public CommercialScope Scope { get; }
    public CatalogProposal Baseline { get; }
    public IReadOnlyDictionary<string, CatalogProposal> Proposals { get; }

    public CatalogReviewContext(IOptions<AdministrationOptions> options, IOptions<CatalogOptions> catalog,
        IOptions<BillingOptions> billing)
    {
        var review = options.Value.Catalog;
        Activation = review.Activation;
        SoleOperator = options.Value.SoleOperator;
        var live = CatalogDocument.Capture(catalog.Value);
        Scope = new CommercialScope(live.InstallationId ?? "legacy", review.Environment, review.StripeAccount);
        if (!Scope.Valid || billing.Value.Enabled != (Scope.StripeAccount != null))
            throw new InvalidOperationException("Administration:Catalog requires an environment and a Stripe account exactly when billing is enabled.");
        Baseline = new CatalogProposal(1, "baseline", Scope, live.Revision(), "existing", DateTimeOffset.UnixEpoch,
            "Imported installation catalog", live);
        if (System.Text.Encoding.UTF8.GetByteCount(Baseline.Encode()) > CatalogProposal.MaxBytes)
            throw new InvalidOperationException("Catalog review supports a baseline of at most 2 MiB.");
        if (review.ProposalFiles.Length > 32)
            throw new InvalidOperationException("Mount at most 32 proposals at a time.");
        var proposals = new Dictionary<string, CatalogProposal>();
        foreach (var path in review.ProposalFiles)
        {
            if (!Path.IsPathFullyQualified(path) || new FileInfo(path).Length > CatalogProposal.MaxBytes)
                throw new InvalidOperationException("Mount an absolute path to a catalog proposal of at most 2 MiB.");
            var proposal = CatalogProposal.Parse(File.ReadAllText(path));
            if (proposal.Id == "baseline" || proposal.Scope != Scope ||
                System.Text.Encoding.UTF8.GetByteCount(proposal.Encode()) > CatalogProposal.MaxBytes ||
                !proposals.TryAdd(proposal.Id, proposal))
                throw new InvalidOperationException("Use unique proposal IDs and the exact deployment scope.");
        }
        Proposals = proposals;
    }
}

public sealed class CatalogReviewResource(IAccountsDbContext db, CatalogReviewContext context, TimeProvider clock, CatalogRuntime runtime)
    : IAdministrationResource
{
    public AdminResource Description => Definition;
    public static AdminResource Definition { get; } = new("catalog", "Commercial catalog",
        "Review new-buyer releases. Approval records a decision and never changes checkout or Stripe.",
        [
            new("proposal", "Proposal"), new("state", "Stage"), new("topic", "Change"),
            new("before", "Current"), new("after", "Proposed"), new("detail", "Details")
        ],
        [
            new("import", "Create draft", "Capture the selected file as an immutable draft."),
            new("validate", "Validate", "Check contracts, prior prices and existing customer rights."),
            new("submit", "Submit", "Request independent review of this exact revision."),
            new("approve", "Approve", "Approve only this proposal, scope and effective date for a separate release.", Kind: "approve"),
            new("reject", "Reject", "End this proposal and retain its history.", Kind: "reject")
        ], AdminGroups.Plans);

    private IQueryable<CatalogJournalEntry> Journal => db.CatalogJournal.AsNoTracking()
        .Where(e => e.Scope == context.Scope.Key);

    // Unique (scope, proposal, sequence) protects the first import across replicas.
    public Task PinBaselineAsync(CancellationToken ct) => db.RetryOnConflictAsync(async _ =>
    {
        var prior = await Journal.Where(e => e.Proposal == "baseline").OrderByDescending(e => e.Sequence).FirstOrDefaultAsync(ct);
        if (context.Activation is { } activation)
        {
            if (prior == null) throw new InvalidOperationException("An approved release needs a pinned predecessor.");
            runtime.Activate(context.Baseline.Catalog.Revision(),
                await activation.ApplyAsync(db, context.Baseline, prior, clock.GetUtcNow(), context.SoleOperator, ct));
            return true;
        }
        var digest = CatalogProposal.Digest(context.Baseline);
        if (prior == null)
        {
            db.CatalogJournal.Add(new CatalogJournalEntry
            {
                RequestId = Guid.NewGuid(), Scope = context.Scope.Key, Proposal = "baseline", Sequence = 0,
                State = "baseline", Actor = "system", Reason = "Initial catalog", RecordedAt = clock.GetUtcNow().UtcDateTime,
                Revision = digest, Fingerprint = digest, Document = context.Baseline.Encode()
            });
            await db.SaveChangesAsync(ct);
        }
        else if (prior.Revision != digest || prior.Document != context.Baseline.Encode())
            throw new InvalidOperationException("Catalog review baseline differs. Restore the pinned release before continuing.");
        return true;
    }, ct);

    // A second person approves, unless one person runs the installation.
    private bool Approves(IReadOnlyList<CatalogJournalEntry> history, string actor) =>
        context.SoleOperator || history.All(e => e.Actor != actor);

    private string[] Allowed(IReadOnlyList<CatalogJournalEntry> history, string actor, bool valid)
    {
        if (history.Count == 0) return ["import"];
        return history[^1].State switch
        {
            "draft" => valid ? ["validate", "reject"] : ["reject"],
            "validated" => valid ? ["submit", "reject"] : ["reject"],
            "submitted" => valid && Approves(history, actor) ? ["approve", "reject"] : ["reject"],
            _ => []
        };
    }

    private static string State(string action) => action switch
    {
        "import" => "draft", "validate" => "validated", "submit" => "submitted",
        "approve" => "approved", "reject" => "rejected", _ => throw Invalid()
    };

    private void Require(AdministrationGrant grant, string action)
    {
        if (!grant.Allows(Description.Id + ".read") || !grant.Allows(Description.Id + "." + action))
            throw DomainException.Forbidden("administration-denied", "The operation is unavailable.");
    }

    private static DomainException Invalid() =>
        DomainException.Invalid("validation", "Choose a catalog release and valid review action.");

    private static DomainException Stale() =>
        DomainException.Conflict("stale-revision", "The proposal or its review state has changed. Review it again.");

    public Task<AdminReceipt> ExecuteAsync(AdministrationGrant grant, string action, AdminChange change, CancellationToken ct)
    {
        Require(grant, action);
        if (change.RequestId == Guid.Empty || string.IsNullOrWhiteSpace(change.Reason) ||
            change.Reason.Length > 500 || change.Reason.Any(char.IsControl)) throw Invalid();
        var fingerprint = CatalogProposal.Digest(new { context.Scope, grant.Subject, action, change });
        return db.RetryOnConflictAsync(async _ =>
        {
            var replay = await db.CatalogJournal.AsNoTracking().SingleOrDefaultAsync(e => e.RequestId == change.RequestId, ct);
            if (replay != null)
                return replay.Fingerprint == fingerprint ? Receipt(replay) : throw Stale();
            var history = await Journal.Where(e => e.Proposal == change.ItemId).OrderBy(e => e.Sequence).ToListAsync(ct);
            var document = Resolve(change.ItemId, history);
            if (document == null || change.ItemId == "baseline") throw Invalid();
            if (change.Revision != Revision(document, history)) throw Stale();
            var now = clock.GetUtcNow();
            var analysis = CommercialReview.Assess(context.Baseline.Catalog, context.Scope, document, now);
            if (action == "approve" && !Approves(history, grant.Subject))
                throw DomainException.Forbidden("administration-denied", "A separate reviewer must approve this release.");
            if (!Allowed(history, grant.Subject, analysis.Valid).Contains(action)) throw Stale();

            var entry = new CatalogJournalEntry
            {
                RequestId = change.RequestId, Scope = context.Scope.Key, Proposal = document.Id, Sequence = history.Count,
                State = State(action), Actor = grant.Subject, Reason = change.Reason, RecordedAt = now.UtcDateTime,
                Fingerprint = fingerprint, Revision = CatalogProposal.Digest(new { fingerprint, now }),
                Document = history.Count == 0 ? document.Encode() : null
            };
            db.CatalogJournal.Add(entry);
            await db.SaveChangesAsync(ct);
            return Receipt(entry);
        }, ct);
    }

    private static AdminReceipt Receipt(CatalogJournalEntry entry) =>
        new(entry.RequestId, "applied", $"Catalog {entry.Proposal} recorded as {entry.State}.", entry.Revision);

    private CatalogProposal? Resolve(string id, IReadOnlyList<CatalogJournalEntry> history) =>
        id == "baseline" ? context.Baseline : history.Count == 0 ? context.Proposals.GetValueOrDefault(id) : CatalogProposal.Parse(history[0].Document!);

    private static string Revision(CatalogProposal document, IReadOnlyList<CatalogJournalEntry> history) =>
        history.Count == 0 ? CatalogProposal.Digest(document) : history[^1].Revision;

    public async Task<AdminPage> ListAsync(AdministrationGrant grant, string? query, string? cursor, string? view, CancellationToken ct)
    {
        Require(grant, "read");
        var offset = 0;
        if (cursor != null && (!int.TryParse(cursor, NumberStyles.None, CultureInfo.InvariantCulture, out offset) || offset < 0))
            throw Invalid();
        var persisted = await Journal.Select(e => e.Proposal).Distinct().ToListAsync(ct);
        var releases = persisted.Union(context.Proposals.Keys).OrderBy(id => id == "baseline").ThenBy(id => id, StringComparer.Ordinal).ToList();
        var page = new List<AdminItem>();
        const int size = 12;
        foreach (var id in releases)
        {
            if (query is { Length: > 0 } && !id.Contains(query.Trim(), StringComparison.OrdinalIgnoreCase)) continue;
            var history = await Journal.Where(e => e.Proposal == id).OrderBy(e => e.Sequence).ToListAsync(ct);
            var proposal = Resolve(id, history)!;
            foreach (var row in Rows(grant, proposal, history))
            {
                if (offset > 0) { offset--; continue; }
                if (page.Count == size)
                    return new(page.ToArray(), ((cursor == null ? 0 : int.Parse(cursor, CultureInfo.InvariantCulture)) + size)
                        .ToString(CultureInfo.InvariantCulture));
                page.Add(row);
            }
        }
        return new(page.ToArray(), null);
    }

    private IEnumerable<AdminItem> Rows(AdministrationGrant grant, CatalogProposal proposal, List<CatalogJournalEntry> history)
    {
        var id = proposal.Id;
        var revision = Revision(proposal, history);
        var active = id == context.Activation?.Proposal;
        var state = active ? "activated" : history.LastOrDefault()?.State ?? "available";
        var analysis = active || id == "baseline" ? new CommercialAssessment([], []) :
            CommercialReview.Assess(context.Baseline.Catalog, context.Scope, proposal, clock.GetUtcNow());
        var index = 0;
        AdminItem Row(string topic, string before, string after, string detail, string[]? actions = null) =>
            new(actions == null ? CatalogProposal.Digest(new { id, index = index++ }) : id, revision,
                new() { ["proposal"] = id, ["state"] = state, ["topic"] = topic,
                    ["before"] = before, ["after"] = after, ["detail"] = detail }, actions ?? []);
        var actions = Allowed(history, grant.Subject, analysis.Valid).Where(a => grant.Allows("catalog." + a)).ToArray();
        yield return Row(proposal.Summary, proposal.Scope.Key, proposal.Audience,
            id == "baseline" ? proposal.BaseRevision : $"{proposal.EffectiveAt:O} · {CatalogProposal.Digest(proposal)}", actions);
        foreach (var entry in history)
            yield return Row("History", entry.Actor, entry.State, $"{entry.RecordedAt:O} · {entry.Reason}");
        foreach (var issue in analysis.Errors)
            yield return Row("Blocked", "", "", issue);
        foreach (var change in analysis.Changes)
            yield return Row(change.Kind, Cut(change.Before), Cut(change.After), Cut(change.Key));
        if (!analysis.Valid || context.Scope.StripeAccount == null) yield break;
        foreach (var seats in new[] { 1, 5 })
        {
            var before = CommercialReview.Preview(context.Baseline.Catalog, seats).ToDictionary(c => c.Key);
            var after = CommercialReview.Preview(proposal.Catalog, seats).ToDictionary(c => c.Key);
            foreach (var key in before.Keys.Union(after.Keys).Order(StringComparer.Ordinal))
                yield return Row($"Preview for {seats} seat(s)", before.GetValueOrDefault(key)?.After ?? "Unavailable",
                    after.GetValueOrDefault(key)?.After ?? "Unavailable", Cut(key));
        }
        static string Cut(string text) => text.Length <= 2000 ? text : text[..1999] + "…";
    }
}
