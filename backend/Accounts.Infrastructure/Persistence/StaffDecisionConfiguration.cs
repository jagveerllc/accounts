using Accounts.Domain.Common;
using Accounts.Domain.Entitlements;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Accounts.Infrastructure.Persistence;

internal sealed class StaffDecisionConfiguration : IEntityTypeConfiguration<StaffDecision>
{
    public void Configure(EntityTypeBuilder<StaffDecision> entry)
    {
        entry.ToTable("StaffDecisions");
        entry.HasKey(e => e.Id);
        entry.Property(e => e.Id).ValueGeneratedNever();
        entry.Property(e => e.Resource).HasMaxLength(63);
        entry.Property(e => e.Action).HasMaxLength(63);
        entry.Property(e => e.Stage).HasMaxLength(24);
        entry.Property(e => e.ActorId).HasMaxLength(Ids.MaxLength);
        entry.Property(e => e.Target).HasMaxLength(128);
        entry.Property(e => e.Revision).HasMaxLength(128);
        entry.Property(e => e.ScopeId).HasMaxLength(128);
        entry.Property(e => e.Value).HasMaxLength(500);
        entry.Property(e => e.Reason).HasMaxLength(500);
        entry.Property(e => e.Fingerprint).HasMaxLength(64);
        // A proposal is settled only once. An uncertain external operation fences the exact reviewed target.
        entry.HasIndex(e => e.Previous).IsUnique();
        entry.HasIndex(e => new { e.Resource, e.Target, e.Revision }).IsUnique().HasFilter("\"Stage\" = 'dispatch'");
        entry.HasIndex(e => new { e.Resource, e.Stage, e.RecordedAt });
    }
}
