using System.Text.Json;
using Accounts.Application.Abstractions;
using Accounts.Application.Billing;
using Accounts.Application.Catalog;
using Accounts.Domain.Billing;
using Microsoft.EntityFrameworkCore;

namespace Accounts.Application.Administration;

public sealed class CatalogActivation
{
    public string Proposal { get; set; } = "";
    public string ApprovedDigest { get; set; } = "";
    public string EvidenceDigest { get; set; } = "";
    public string? EvidenceFile { get; set; }

    private static void Check(bool ok)
    {
        if (!ok) throw new InvalidOperationException("Catalog activation requires the exact approved release, scope, time and provider evidence.");
    }

    /// <param name="sole">
    /// Whether whoever proposed it may also have approved it: one operator runs the installation, or the caller can't know
    /// and relies on the service, which refuses such an approval otherwise.
    /// </param>
    public static bool Approved(IReadOnlyList<CatalogJournalEntry> entries, CatalogProposal proposal, bool sole) =>
        proposal.Id != "baseline" && proposal.Audience == "new-buyers" &&
        entries.Select(e => e.State).SequenceEqual(["draft", "validated", "submitted", "approved"]) &&
        entries.Select(e => e.Sequence).SequenceEqual([0, 1, 2, 3]) &&
        entries.All(e => e.Scope == proposal.Scope.Key && e.Proposal == proposal.Id &&
            !string.IsNullOrWhiteSpace(e.Actor) && e.RequestId != Guid.Empty) &&
        entries[0].Document == proposal.Encode() && entries.Skip(1).All(e => e.Document == null) &&
        entries.Zip(entries.Skip(1)).All(pair => pair.First.RecordedAt <= pair.Second.RecordedAt) &&
        (sole || entries.Take(3).All(e => e.Actor != entries[3].Actor)) &&
        entries[3].RecordedAt < proposal.EffectiveAt.UtcDateTime;

    public async Task<CatalogPins> ApplyAsync(IAccountsDbContext db, CatalogProposal current,
        CatalogJournalEntry previous, DateTimeOffset now, bool sole, CancellationToken ct, bool preflight = false)
    {
        var journal = db.CatalogJournal.AsNoTracking().Where(e => e.Scope == current.Scope.Key);
        var decisions = await journal.Where(e => e.Proposal == Proposal).OrderBy(e => e.Sequence).ToListAsync(ct);
        Check(decisions.Count == 4 && Proposal != "baseline");
        var release = CatalogProposal.Parse(decisions[0].Document!);
        Check(Approved(decisions, release, sole) && release.Scope == current.Scope &&
            release.EffectiveAt <= now && CatalogProposal.Digest(release) == ApprovedDigest &&
            CatalogProposal.Digest(current.Catalog) == CatalogProposal.Digest(release.Catalog));
        if (previous.State == "activated" && previous.Reason == Proposal)
        {
            var pins = JsonSerializer.Deserialize<CatalogPins>(previous.Document!, CatalogProposal.Json)!;
            Check(!preflight && previous.Revision == ApprovedDigest && pins.EvidenceDigest == EvidenceDigest &&
                previous.Fingerprint == CatalogProposal.Digest(pins));
            return pins;
        }
        var before = previous.State == "baseline" ? CatalogProposal.Parse(previous.Document!) :
            CatalogProposal.Parse((await journal.SingleAsync(e => e.Proposal == previous.Reason && e.Sequence == 0, ct)).Document!);
        Check(previous.Revision == CatalogProposal.Digest(before) && before.Scope == release.Scope &&
            CommercialReview.Assess(before.Catalog, current.Scope, release,
                new DateTimeOffset(decisions[^1].RecordedAt, TimeSpan.Zero)).Valid);
        Check(!string.IsNullOrEmpty(EvidenceFile) && Path.IsPathFullyQualified(EvidenceFile));
        var (evidence, digest) = CatalogEvidence.Read(EvidenceFile!);
        Check(digest == EvidenceDigest);
        var receipt = await evidence.ReconcileAsync(db, release, new DateTimeOffset(decisions[^1].RecordedAt, TimeSpan.Zero),
            now, digest, ct);
        if (previous.State == "activated")
        {
            var priorPins = JsonSerializer.Deserialize<CatalogPins>(previous.Document!, CatalogProposal.Json)!;
            Check(previous.Fingerprint == CatalogProposal.Digest(priorPins) && priorPins.MeterId == receipt.MeterId &&
                priorPins.PriceIds.All(p => receipt.PriceIds.GetValueOrDefault(p.Key) == p.Value));
        }
        if (preflight) return receipt;
        db.CatalogJournal.Add(new CatalogJournalEntry
        {
            Scope = current.Scope.Key, RequestId = Guid.NewGuid(), Proposal = "baseline", Sequence = previous.Sequence + 1,
            State = "activated", Actor = "deployment", Reason = release.Id, RecordedAt = now.UtcDateTime,
            Revision = ApprovedDigest, Fingerprint = CatalogProposal.Digest(receipt),
            Document = JsonSerializer.Serialize(receipt, CatalogProposal.Json)
        });
        await db.SaveChangesAsync(ct);
        return receipt;
    }
}
