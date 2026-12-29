using Accounts.Domain.Billing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Accounts.Infrastructure.Persistence;

internal sealed class CatalogJournalConfiguration : IEntityTypeConfiguration<CatalogJournalEntry>
{
    public void Configure(EntityTypeBuilder<CatalogJournalEntry> entry)
    {
        entry.ToTable("CatalogJournal");
        entry.HasKey(e => e.RequestId);
        entry.Property(e => e.RequestId).ValueGeneratedNever();
        entry.Property(e => e.Scope).HasMaxLength(100);
        entry.Property(e => e.Proposal).HasMaxLength(40);
        entry.Property(e => e.State).HasMaxLength(24);
        entry.Property(e => e.Actor).HasMaxLength(255);
        entry.Property(e => e.Reason).HasMaxLength(500);
        entry.Property(e => e.Fingerprint).HasMaxLength(64);
        entry.Property(e => e.Revision).HasMaxLength(64);
        // Also serializes two decisions based on the same previous revision.
        entry.HasIndex(e => new { e.Scope, e.Proposal, e.Sequence }).IsUnique();
    }
}
