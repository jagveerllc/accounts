using Accounts.Domain.Common;
using Accounts.Domain.Usage;
using Accounts.Domain.Workspaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Accounts.Infrastructure.Persistence;

internal sealed class DeletedAccountUsageConfiguration : IEntityTypeConfiguration<DeletedAccountUsage>
{
    public void Configure(EntityTypeBuilder<DeletedAccountUsage> usage)
    {
        usage.ToTable("DeletedAccountUsages");
        usage.HasKey(u => u.AddressHash);
        usage.Property(u => u.AddressHash).HasMaxLength(DeletedAccountUsage.HashLength);
        usage.HasIndex(u => u.ExpiresAt);
    }
}

internal sealed class WorkspaceLedgerConfiguration : IEntityTypeConfiguration<WorkspaceLedger>
{
    public void Configure(EntityTypeBuilder<WorkspaceLedger> ledger)
    {
        ledger.ToTable("WorkspaceLedgers");
        ledger.HasKey(l => l.WorkspaceId);
        ledger.Property(l => l.WorkspaceId).HasMaxLength(Ids.MaxLength);
        ledger.Property(l => l.Version).IsConcurrencyToken();
        ledger.HasOne<Workspace>().WithOne().HasForeignKey<WorkspaceLedger>(l => l.WorkspaceId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class UsageReservationConfiguration : IEntityTypeConfiguration<UsageReservation>
{
    public void Configure(EntityTypeBuilder<UsageReservation> reservation)
    {
        reservation.ToTable("UsageReservations");
        reservation.HasKey(r => r.Id);
        reservation.Property(r => r.Id).HasMaxLength(Ids.MaxLength);
        reservation.Property(r => r.WorkspaceId).HasMaxLength(Ids.MaxLength);
        reservation.Property(r => r.Product).HasMaxLength(40);
        reservation.Property(r => r.ClientId).HasMaxLength(255);
        reservation.Property(r => r.AccountId).HasMaxLength(Ids.MaxLength);
        reservation.Property(r => r.Meter).HasMaxLength(100);
        reservation.Property(r => r.Quantity).HasPrecision(28, 9);
        reservation.Property(r => r.CommittedQuantity).HasPrecision(28, 9);
        reservation.Property(r => r.IdempotencyKey).HasMaxLength(200);
        reservation.Property(r => r.Status).HasConversion<string>().HasMaxLength(16);
        reservation.Property(r => r.UsageRecordId).HasMaxLength(Ids.MaxLength);
        reservation.HasIndex(r => new { r.Product, r.IdempotencyKey }).IsUnique();
        reservation.HasIndex(r => new { r.Status, r.ExpiresAt });
        reservation.HasIndex(r => r.WorkspaceId);
    }
}

internal sealed class UsageRecordConfiguration : IEntityTypeConfiguration<UsageRecord>
{
    public void Configure(EntityTypeBuilder<UsageRecord> record)
    {
        record.ToTable("UsageRecords");
        record.HasKey(r => r.Id);
        record.Property(r => r.Id).HasMaxLength(Ids.MaxLength);
        record.Property(r => r.WorkspaceId).HasMaxLength(Ids.MaxLength);
        record.Property(r => r.Product).HasMaxLength(40);
        record.Property(r => r.ClientId).HasMaxLength(255);
        record.Property(r => r.AccountId).HasMaxLength(Ids.MaxLength);
        record.Property(r => r.Meter).HasMaxLength(100);
        record.Property(r => r.Quantity).HasPrecision(28, 9);
        record.Property(r => r.ReservationId).HasMaxLength(Ids.MaxLength);
        // The Usage page's recent records and the export read a period newest or oldest first, everyone's or one
        // member's.
        record.HasIndex(r => new { r.WorkspaceId, r.PeriodStart, r.CreatedAt, r.Id });
        record.HasIndex(r => new { r.WorkspaceId, r.AccountId, r.PeriodStart, r.CreatedAt, r.Id });
        record.HasIndex(r => r.ReservationId);
    }
}

internal sealed class UsageDailyRollupConfiguration : IEntityTypeConfiguration<UsageDailyRollup>
{
    public void Configure(EntityTypeBuilder<UsageDailyRollup> rollup)
    {
        rollup.ToTable("UsageDailyRollups");
        rollup.HasKey(r => new { r.WorkspaceId, r.PeriodStart, r.Day, r.Product, r.Meter, r.AccountId });
        rollup.Property(r => r.WorkspaceId).HasMaxLength(Ids.MaxLength);
        rollup.Property(r => r.Product).HasMaxLength(40);
        rollup.Property(r => r.Meter).HasMaxLength(100);
        rollup.Property(r => r.AccountId).HasMaxLength(Ids.MaxLength);
        // A day's sum of quantities can pass a single record's 28 digits.
        rollup.Property(r => r.Quantity).HasPrecision(38, 9);
        rollup.Property(r => r.Version).IsConcurrencyToken();
        // A member's own periods (the Usage page for members who aren't Owners or Admins).
        rollup.HasIndex(r => new { r.WorkspaceId, r.AccountId, r.PeriodStart });
    }
}

internal sealed class CreditGrantConfiguration : IEntityTypeConfiguration<CreditGrant>
{
    public void Configure(EntityTypeBuilder<CreditGrant> grant)
    {
        grant.ToTable("CreditGrants");
        grant.HasKey(g => g.Id);
        grant.Property(g => g.Id).HasMaxLength(Ids.MaxLength);
        grant.Property(g => g.WorkspaceId).HasMaxLength(Ids.MaxLength);
        grant.Property(g => g.Reason).HasMaxLength(200);
        grant.Property(g => g.GrantedByAccountId).HasMaxLength(Ids.MaxLength);
        grant.Property(g => g.SourceReference).HasMaxLength(255);
        grant.HasIndex(g => g.WorkspaceId);
        grant.HasIndex(g => g.SourceReference).IsUnique().HasFilter("\"SourceReference\" IS NOT NULL");
    }
}
