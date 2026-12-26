using Accounts.Domain.Common;
using Accounts.Domain.Connectors;
using Accounts.Domain.Workspaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Accounts.Infrastructure.Persistence;

internal sealed class ConnectorGrantConfiguration : IEntityTypeConfiguration<ConnectorGrant>
{
    public void Configure(EntityTypeBuilder<ConnectorGrant> grant)
    {
        grant.HasKey(g => g.Id);
        grant.Property(g => g.Id).HasMaxLength(Ids.MaxLength);
        grant.Property(g => g.Revision).IsConcurrencyToken();
        grant.HasIndex(g => g.TicketHash).IsUnique();
        grant.HasIndex(g => g.CodeHash).IsUnique();
        grant.HasIndex(g => g.AccessHash).IsUnique();
        grant.HasIndex(g => g.PreviousAccessHash).IsUnique();
        grant.HasIndex(g => g.AccountId);
        grant.HasIndex(g => g.ExpiresAt);
        grant.HasOne<WorkspaceMember>().WithMany().HasForeignKey(g => new { g.WorkspaceId, g.AccountId })
            .OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class ConnectorRefreshConfiguration : IEntityTypeConfiguration<ConnectorRefresh>
{
    public void Configure(EntityTypeBuilder<ConnectorRefresh> refresh)
    {
        refresh.HasKey(r => r.Hash);
        refresh.HasOne<ConnectorGrant>().WithMany().HasForeignKey(r => r.GrantId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
