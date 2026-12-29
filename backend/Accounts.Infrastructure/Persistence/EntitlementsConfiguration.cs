using Accounts.Domain.Billing;
using Accounts.Domain.Common;
using Accounts.Domain.Entitlements;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Accounts.Infrastructure.Persistence;

internal sealed class OperatorDecisionConfiguration : IEntityTypeConfiguration<OperatorDecision>
{
    public void Configure(EntityTypeBuilder<OperatorDecision> entry)
    {
        entry.ToTable("OperatorDecisions");
        entry.HasKey(e => e.Id);
        entry.Property(e => e.Id).ValueGeneratedNever();
        entry.Property(e => e.ReplacedAt).IsConcurrencyToken();
        entry.Property(e => e.ReviewFingerprint).HasMaxLength(64);
        entry.HasIndex(e => new { e.Scope, e.Target, e.Revision }).IsUnique();
        entry.HasIndex(e => new { e.SettledAt, e.ExpiresAt });
        entry.HasIndex(e => new { e.Target, e.ReplacedAt });
    }
}

internal sealed class ServingDeadlineConfiguration : IEntityTypeConfiguration<ServingDeadline>
{
    public void Configure(EntityTypeBuilder<ServingDeadline> deadline)
    {
        deadline.ToTable("ServingDeadlines");
        deadline.HasKey(d => new { d.InstanceId, d.WorkspaceId });
        deadline.Property(d => d.InstanceId).HasMaxLength(40);
        deadline.Property(d => d.WorkspaceId).HasMaxLength(Ids.MaxLength);
        deadline.HasIndex(d => new { d.InstanceId, d.Deadline, d.WorkspaceId });
        deadline.HasOne<WorkspaceBilling>().WithMany().HasForeignKey(d => d.WorkspaceId);
    }
}

internal sealed class ServingLossEventConfiguration : IEntityTypeConfiguration<ServingLossEvent>
{
    public void Configure(EntityTypeBuilder<ServingLossEvent> eventRow)
    {
        eventRow.ToTable("ServingLossEvents");
        eventRow.HasKey(e => e.Id);
        eventRow.Property(e => e.Id).ValueGeneratedNever();
        eventRow.Property(e => e.SourceKey).HasMaxLength(160).IsRequired();
        eventRow.HasIndex(e => e.SourceKey).IsUnique();
        eventRow.Property(e => e.Product).HasMaxLength(40).IsRequired();
        eventRow.Property(e => e.WorkspaceId).HasMaxLength(Ids.MaxLength).IsRequired();
        eventRow.HasIndex(e => new { e.Product, e.Id });
        eventRow.HasIndex(e => e.WorkspaceId);
    }
}
