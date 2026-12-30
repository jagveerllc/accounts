using System.Globalization;
using Accounts.Application.Abstractions;
using Accounts.Application.Catalog;
using Accounts.Application.Common;
using Accounts.Domain.Common;
using Accounts.Domain.Entitlements;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Accounts.Application.Administration;

/// <summary>
/// Two-person authorization bound to live grants and the exact target state. With <see cref="AdministrationOptions.SoleOperator"/>
/// there is nobody to wait for: one person's decision is request and approval at once, also about what is their own.
/// </summary>
public abstract class ReviewedResource(IAccountsDbContext db, IOptions<AdministrationOptions> settings,
    TimeProvider time, AdminResource description) : IAdministrationResource
{
    public AdminResource Description => SoleOperator ? description.ForOneOperator() : description;
    protected IAccountsDbContext Database => db;
    protected DateTime Now => time.GetUtcNow().UtcDateTime;
    protected virtual bool External => false;
    protected bool SoleOperator => settings.Value.SoleOperator;
    /// <summary>Who may have no part in the target. A sole operator has nobody to leave it to.</summary>
    protected string[] MustBeIndependent(params string[] staff) => SoleOperator ? [] : staff;
    protected virtual bool RequiresIndependentReader => false;
    protected virtual bool CanPropose(AdministrationGrant grant) => true;

    /// <summary>Only known rejections before dispatch. Do not use for unknown provider outcomes.</summary>
    protected sealed class NotDispatched(DomainException failure) : Exception(failure.Message, failure)
    {
        public DomainException Failure => failure;
    }

    protected abstract Task<bool> IndependentAsync(string? scopeId, string actor, CancellationToken ct);
    private IQueryable<StaffDecision> History => db.StaffDecisions.AsNoTracking().Where(d => d.Resource == Description.Id);
    protected static DomainException Stale() =>
        DomainException.Conflict("stale-revision", "Review this target again. The decision or its eligibility has changed.");
    protected static DomainException Denied() =>
        DomainException.Forbidden("administration-denied", "This decision requires independent authorized operators.");
    protected static DomainException Invalid() =>
        DomainException.Invalid("invalid-decision", "Select an eligible target and provide the requested information.");

    protected const string Requests = AdminResource.Requests;
    protected const string Past = "history";

    /// <summary>
    /// A resource with its <paramref name="facts"/> about each record and its tabs of records, then what waits for a second person
    /// and what was decided. Without facts of its own a record has a type, a status and details.
    /// </summary>
    protected static AdminResource Define(string id, string group, string label, string detail, AdminColumn[] facts, AdminView[] records,
        params AdminAction[] actions) =>
        new(id, label, detail, [.. facts, new("operation", "Decision"), new("at", "When"), new("actor", "By"), new("reason", "Reason")],
            [.. actions, new("approve", "Approve and apply", "Recheck eligibility and apply this exact request.", RequiresReason: false, Kind: "approve"),
                new("reject", "Reject", "End this request without applying it.", Kind: "reject")],
            group, [.. records, new(Requests, "Waiting for a second person", Queue: true), new(Past, "History")]);

    protected static readonly AdminColumn[] Plain = [new("target", "Reference"), new("kind", "Type"), new("state", "Status"), new("details", "Details")];

    protected static string Usd(long cents) => (cents / 100m).ToString("$#,##0.00", CultureInfo.InvariantCulture);

    /// <summary>The view that a record is in. A resource with more than one for its records says which.</summary>
    protected virtual string ViewOf(AdminItem target) => Description.Views![0].Id;

    protected static AdminItem Row(string id, string revision, string kind, string target, string state,
        string details, string[] actions, params (string Key, string Value)[] facts)
    {
        var values = new Dictionary<string, string> { ["kind"] = kind, ["target"] = target, ["state"] = state, ["details"] = details };
        foreach (var (key, value) in facts) values[key] = value;
        return new(id, revision, values, actions);
    }

    /// <summary>What only another service knows about the records of a page. A decision never waits for it.</summary>
    protected virtual Task AddAsync(IReadOnlyList<AdminItem> page, CancellationToken ct) => Task.CompletedTask;

    // Exactly the declared columns, whatever a record has to say about each.
    private AdminItem Complete(AdminItem item) => item with
    {
        Values = Description.Columns.ToDictionary(c => c.Key, c => item.Values.GetValueOrDefault(c.Key, ""))
    };

    private string Label(string action) => Description.Actions.FirstOrDefault(a => a.Id == action)?.Label ?? action;

    protected abstract Task<List<AdminItem>> TargetsAsync(string query, CancellationToken ct);
    // A precise lookup may span far more records than the ordinary work queue. Page it
    // at the source while retaining the same authorization, conflict and replay checks.
    protected virtual Task<List<AdminItem>?> RecordPageAsync(string query, int offset, int take, CancellationToken ct) =>
        Task.FromResult<List<AdminItem>?>(null);
    protected abstract Task<AdminItem> VerifyAsync(string target, string action, string? value,
        string[] staffIds, CancellationToken ct);
    protected abstract Task ApplyAsync(StaffDecision request, string approver, CancellationToken ct);

    // Whether this person may end a request.
    private bool Decides(StaffDecision request, string actor) => SoleOperator || request.ActorId != actor;
    private async Task<bool> MayReviewAsync(string? scopeId, string actor, CancellationToken ct) =>
        SoleOperator || await IndependentAsync(scopeId, actor, ct);
    private static string ReviewId(StaffDecision decision) => decision.Id.ToString("N");
    private bool Can(AdministrationGrant grant, string action) => grant.Allows(Description.Id + "." + action);
    private async Task<string> ActorIdAsync(AdministrationGrant grant, CancellationToken ct) =>
        await db.Accounts.AsNoTracking().Where(a => a.Sub == grant.Subject && a.DeletedAt == null)
            .Select(a => a.Id).SingleOrDefaultAsync(ct) ?? throw Denied();

    // Persist the console's policy digest in the proposal fingerprint. A reviewer cannot
    // complete a request made under a different set of grants, even if Accounts still
    // lists the original author. The signed digest also pins the manifest's field names.
    private string ProposalFingerprint(AdministrationGrant grant, string actorId, string action, Guid requestId,
        string target, string revision, string reason, string? value) =>
        CatalogProposal.Digest(new { grants = grant.ResourceGrantsDigest ?? throw Denied(), Description.Id,
            actorId, action, requestId, target, revision, reason, value });

    private bool CurrentProposal(AdministrationGrant grant, StaffDecision proposal) =>
        proposal.Fingerprint == ProposalFingerprint(grant, proposal.ActorId, proposal.Action, proposal.Id,
            proposal.Target, proposal.Revision, proposal.Reason, proposal.Value);

    public async Task<AdminPage> ListAsync(AdministrationGrant grant, string? query, string? cursor, string? view, CancellationToken ct)
    {
        if (!Can(grant, "read")) throw Denied();
        var actor = await ActorIdAsync(grant, ct);
        query = query?.Trim() ?? "";
        var offset = 0;
        if (cursor != null && (!int.TryParse(cursor, NumberStyles.None, CultureInfo.InvariantCulture, out offset) ||
            offset > 1_000_000)) throw Invalid();
        const int size = 20;
        var records = view is null or "records" ? await RecordPageAsync(query, offset, size + 1, ct) : null;
        var targets = records ?? await TargetsAsync(query, ct);
        if (records != null) view = "records";
        var skip = records == null ? offset : 0;
        var rows = new List<Func<Task<AdminItem>>>();
        var ids = targets.Select(t => t.Id).ToArray();
        if (view is null or Requests && !SoleOperator)
        {
            var pending = await History.Where(d => d.Stage == "requested" && !History.Any(next => next.Previous == d.Id) &&
                (query == "" || d.Target == query || ids.Contains(d.Target))).OrderBy(d => d.RecordedAt).ThenBy(d => d.Id).Take(200).ToListAsync(ct);
            rows.AddRange(pending.Select(entry => (Func<Task<AdminItem>>)(async () => RequestRow(grant, entry, actor,
                targets.FirstOrDefault(t => t.Id == entry.Target) ??
                (await TargetsAsync(entry.Target, ct)).FirstOrDefault(t => t.Id == entry.Target)))));
        }
        // The same decision is never sent twice (ExecuteAsync), so it isn't offered either while its answer is missing.
        var sent = !External ? [] : (await History.Where(d => d.Stage == "dispatch" && ids.Contains(d.Target))
            .Select(d => new { d.Target, d.Revision }).ToListAsync(ct)).Select(d => (d.Target, d.Revision)).ToHashSet();
        rows.AddRange(targets.Where(t => view == null || ViewOf(t) == view).Select(t => (Func<Task<AdminItem>>)(() =>
            Task.FromResult(sent.Contains((t.Id, t.Revision))
                ? t with { Actions = [], Values = new(t.Values) { ["state"] = "Sent to Stripe, no answer yet" } }
                : t with { Actions = CanPropose(grant) ? t.Actions.Where(a => Can(grant, a)).ToArray() : [] }))));
        if (view is null or Past)
        {
            var audit = await History.Where(d => d.Stage != "requested" && (query == "" || d.Target == query || ids.Contains(d.Target)))
                .OrderByDescending(d => d.RecordedAt).ThenBy(d => d.Id).Take(100).ToListAsync(ct);
            rows.AddRange(audit.Select(d => (Func<Task<AdminItem>>)(() => Task.FromResult(Row(ReviewId(d), d.Fingerprint, "Audit",
                targets.FirstOrDefault(t => t.Id == d.Target)?.Values["target"] ?? d.Target, Outcome(d.Stage), d.Value ?? "", [],
                ("operation", Label(d.Action)), ("at", $"{d.RecordedAt:O}"), ("actor", d.ActorId), ("reason", d.Reason))
                with { ScopeId = d.ScopeId }))));
        }
        var page = new List<AdminItem>();
        foreach (var read in rows.Skip(skip).Take(size))
        {
            var row = await read();
            if ((RequiresIndependentReader || row.Actions.Length > 0) && !await MayReviewAsync(row.ScopeId, actor, ct))
            {
                // Private correspondence and staff notes must also be hidden on reviews and audit rows.
                if (!RequiresIndependentReader) page.Add(row with { Actions = [] });
            }
            else page.Add(row);
        }
        await AddAsync(page, ct);
        return new(page.Select(Complete).ToArray(), skip + size < rows.Count
            ? (offset + size).ToString(CultureInfo.InvariantCulture) : null);
    }

    private static string Outcome(string stage) => stage switch
    {
        "approved" => "Done", "rejected" => "Rejected", "dispatch" => "Sent to Stripe", "confirmed" => "Confirmed by Stripe",
        "aborted" => "Refused, nothing changed", _ => stage
    };

    private AdminItem RequestRow(AdministrationGrant grant, StaffDecision entry, string actor, AdminItem? target)
    {
        var actions = new List<string>();
        var expired = entry.RecordedAt.AddHours(24) <= Now;
        var current = CurrentProposal(grant, entry);
        var eligible = current && target?.Revision == entry.Revision && target.Actions.Contains(entry.Action);
        var review = string.Join(" · ", new[] { entry.Value, target?.Values["details"] }.Where(s => !string.IsNullOrEmpty(s)));
        if (Decides(entry, actor))
        {
            if (eligible && !expired && review.Length <= 2000 && Can(grant, "approve") && Can(grant, entry.Action)) actions.Add("approve");
            if (Can(grant, "reject")) actions.Add("reject");
        }
        // The facts of its target, as they are now, with what was asked for.
        var facts = (target?.Values ?? []).Where(v => v.Key is not ("kind" or "target" or "state" or "details")).Select(v => (v.Key, v.Value));
        return Row(ReviewId(entry), entry.Fingerprint, "Request", target?.Values["target"] ?? entry.Target,
            expired ? "Expired" : !current ? "Permissions changed. Submit a new request." :
                eligible ? "Waiting for approval" : "The record has changed. Reject this and request it again.",
            review.Length > 2000 ? review[..1999] + "…" : review, actions.ToArray(),
            [.. facts, ("operation", Label(entry.Action)), ("at", $"{entry.RecordedAt:O}"), ("actor", entry.ActorId), ("reason", entry.Reason)])
            with { ScopeId = entry.ScopeId };
    }

    public async Task<AdminReceipt> ExecuteAsync(AdministrationGrant grant, string action, AdminChange change, CancellationToken ct)
    {
        if (!Can(grant, "read") || !Can(grant, action) ||
            action is not ("approve" or "reject") && !CanPropose(grant)) throw Denied();
        if (Description.Actions.SingleOrDefault(a => a.Id == action)?.Accepts(change) != true) throw Invalid();
        var outcome = await db.RetryTransactionAsync(async (_, token) =>
        {
            var actor = await ActorIdAsync(grant, token);
            var value = change.Values?.Values.SingleOrDefault();
            var fingerprint = action is "approve" or "reject"
                ? CatalogProposal.Digest(new { grant.Subject, Description.Id, action, change })
                : ProposalFingerprint(grant, actor, action, change.RequestId, change.ItemId, change.Revision, change.Reason, value);
            var replay = await db.StaffDecisions.AsNoTracking().SingleOrDefaultAsync(d => d.Id == change.RequestId, token);
            if (replay != null)
            {
                if (replay.Fingerprint != fingerprint || replay.Resource != Description.Id || replay.ActorId != actor)
                    throw Stale();
                if (action == "approve" && !Can(grant, replay.Action)) throw Denied();
                // What one operator asked for was decided with it.
                if (SoleOperator) replay = await History.SingleOrDefaultAsync(d => d.Previous == replay.Id, token) ?? throw Stale();
                if (replay.Stage == "dispatch" && !await History.AnyAsync(d =>
                        d.Previous == replay.Id && d.Stage == "confirmed", token)) throw Stale();
                return (Decision: replay, Dispatch: false);
            }

            var approved = External ? "dispatch" : "approved";
            var stage = "requested";
            var target = change.ItemId;
            var revision = change.Revision;
            var operation = action;
            StaffDecision? source = null;
            if (action is "approve" or "reject")
            {
                if (!Guid.TryParseExact(change.ItemId, "N", out var id)) throw Invalid();
                source = await History.SingleOrDefaultAsync(d => d.Id == id && d.Stage == "requested", token) ?? throw Stale();
                if (source.Fingerprint != change.Revision || await History.AnyAsync(d => d.Previous == source.Id, token))
                    throw Stale();
                stage = action == "reject" ? "rejected" : approved;
                (operation, target, revision, value) = (source.Action, source.Target, source.Revision, source.Value);
            }
            var scope = source?.ScopeId;
            if (stage == "rejected")
            {
                if (!Decides(source!, actor) || !await MayReviewAsync(scope, actor, token)) throw Denied();
            }
            else
            {
                if (source != null)
                {
                    if (!Decides(source, actor) || !Can(grant, source.Action)) throw Denied();
                    if (source.RecordedAt.AddHours(24) <= Now || !CurrentProposal(grant, source)) throw Stale();
                    var author = await db.Accounts.AsNoTracking().Where(a => a.Id == source.ActorId && a.DeletedAt == null)
                        .Select(a => a.Sub).SingleOrDefaultAsync(token);
                    if (author == null || settings.Value.For(author) is not { } prior || !Can(prior, operation) || !CanPropose(prior))
                        throw Denied();
                }
                if (!External) await db.LockProfilesAsync(token);
                var item = await VerifyAsync(target, operation, value, MustBeIndependent(source == null ? [actor] : [actor, source.ActorId]), token);
                if (item.Id != target || item.Revision != revision || !item.Actions.Contains(operation) ||
                    source != null && item.ScopeId != source.ScopeId) throw Stale();
                scope = item.ScopeId;
                if (External && (source != null || SoleOperator) && await History.AnyAsync(e => e.Stage == "dispatch" &&
                    e.Target == target && e.Revision == revision, token)) throw Stale();
            }

            var entry = new StaffDecision
            {
                Id = change.RequestId, Previous = source?.Id, Resource = Description.Id, ActorId = actor,
                Action = operation, Stage = stage, Target = target, ScopeId = scope, Revision = revision, Value = value,
                Reason = change.Reason, Fingerprint = fingerprint, RecordedAt = Now
            };
            db.StaffDecisions.Add(entry);
            if (SoleOperator)
            {
                // The journal keeps both steps, so that everything after it reads the same with one operator and with two.
                (source, stage) = (entry, approved);
                entry = new StaffDecision
                {
                    Id = Guid.NewGuid(), Previous = source.Id, Resource = source.Resource, ActorId = actor, Action = operation,
                    Stage = stage, Target = target, ScopeId = scope, Revision = revision, Value = value,
                    Reason = source.Reason, Fingerprint = fingerprint, RecordedAt = source.RecordedAt
                };
                db.StaffDecisions.Add(entry);
            }
            await db.SaveChangesAsync(token);
            if (stage == "approved") await ApplyAsync(source!, actor, token);
            return (Decision: entry, Dispatch: stage == "dispatch");
        }, ct);
        var saved = outcome.Decision;
        if (outcome.Dispatch)
        {
            // Never hold an EF transaction over a payment call. Unknown outcomes require reconciliation.
            DomainException? failure = null;
            try
            {
                await ApplyAsync(saved, saved.ActorId, ct);
            }
            catch (NotDispatched ex)
            {
                failure = ex.Failure;
            }
            db.StaffDecisions.Add(new StaffDecision
            {
                Id = Guid.NewGuid(), Previous = saved.Id, Resource = saved.Resource, ActorId = saved.ActorId,
                Action = saved.Action, Stage = failure == null ? "confirmed" : "aborted",
                Target = saved.Target, ScopeId = saved.ScopeId, Revision = saved.Revision,
                Reason = failure == null ? "Provider operation confirmed" : "Rejected before dispatch",
                Fingerprint = saved.Fingerprint, RecordedAt = Now
            });
            await db.SaveChangesAsync(ct);
            if (failure != null) throw failure;
        }
        return new(change.RequestId, "applied", saved.Stage switch
        {
            "requested" => "Requested. A second person approves it.", "rejected" => "Rejected.", _ => "Done."
        }, saved.Fingerprint);
    }
}
