using Accounts.Domain.ClaimSync;
using Accounts.Domain.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Accounts.Infrastructure.Persistence;

internal sealed class ClaimSyncRequestConfiguration : IEntityTypeConfiguration<ClaimSyncRequest>
{
    public void Configure(EntityTypeBuilder<ClaimSyncRequest> request)
    {
        request.ToTable("ClaimSyncRequests");
        request.HasKey(r => r.Id);
        request.Property(r => r.Id).ValueGeneratedOnAdd();
        request.Property(r => r.AccountId).HasMaxLength(Ids.MaxLength);
        request.Property(r => r.LastError).HasMaxLength(2000);
        request.HasIndex(r => r.NextAttemptAt);
        request.HasIndex(r => r.AccountId);
    }
}

internal sealed class IdentityEventCursorConfiguration : IEntityTypeConfiguration<IdentityEventCursor>
{
    public void Configure(EntityTypeBuilder<IdentityEventCursor> cursor)
    {
        cursor.ToTable("IdentityEventCursors");
        cursor.HasKey(c => c.Source);
        cursor.Property(c => c.Source).HasMaxLength(40);
    }
}

internal sealed class IdentityProvisioningRetryConfiguration : IEntityTypeConfiguration<IdentityProvisioningRetry>
{
    public void Configure(EntityTypeBuilder<IdentityProvisioningRetry> retry)
    {
        retry.ToTable("IdentityProvisioningRetries");
        retry.HasKey(r => r.Sub);
        retry.Property(r => r.Sub).HasMaxLength(255);
        retry.Property(r => r.LastError).HasMaxLength(200);
        retry.Ignore(r => r.GaveUp);
    }
}

internal sealed class SystemStateConfiguration : IEntityTypeConfiguration<SystemState>
{
    public void Configure(EntityTypeBuilder<SystemState> state)
    {
        state.ToTable("SystemStates");
        state.HasKey(x => x.Key);
        state.Property(x => x.Key).HasMaxLength(100);
        state.Property(x => x.Value).HasMaxLength(2000);
    }
}
