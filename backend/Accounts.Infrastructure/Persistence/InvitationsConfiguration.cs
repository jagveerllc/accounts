using Accounts.Domain.Common;
using Accounts.Domain.Invitations;
using Accounts.Domain.Workspaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Accounts.Infrastructure.Persistence;

internal sealed class InvitationConfiguration : IEntityTypeConfiguration<Invitation>
{
    public void Configure(EntityTypeBuilder<Invitation> invitation)
    {
        invitation.ToTable("Invitations");
        invitation.HasKey(i => i.Id);
        invitation.Property(i => i.Id).HasMaxLength(Ids.MaxLength);
        invitation.Property(i => i.WorkspaceId).HasMaxLength(Ids.MaxLength);
        invitation.Property(i => i.Email).HasMaxLength(Invitation.EmailMaxLength).IsRequired();
        invitation.Property(i => i.EmailNormalized).HasMaxLength(Invitation.EmailMaxLength).IsRequired();
        invitation.Property(i => i.Role).HasConversion<string>().HasMaxLength(16);
        invitation.Property(i => i.TokenHash).HasMaxLength(64).IsRequired();
        invitation.HasIndex(i => i.TokenHash).IsUnique();
        invitation.HasIndex(i => new { i.WorkspaceId, i.EmailNormalized });
        invitation.Property(i => i.InvitedByAccountId).HasMaxLength(Ids.MaxLength);
        invitation.Property(i => i.AcceptedByAccountId).HasMaxLength(Ids.MaxLength);
        invitation.HasOne<Workspace>().WithMany().HasForeignKey(i => i.WorkspaceId).OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class InvitedAddressConfiguration : IEntityTypeConfiguration<InvitedAddress>
{
    public void Configure(EntityTypeBuilder<InvitedAddress> address)
    {
        address.ToTable("InvitedAddresses");
        address.HasKey(a => a.AddressHash);
        address.Property(a => a.AddressHash).HasMaxLength(InvitedAddress.HashLength);
        address.Property(a => a.UnsubscribeToken).HasMaxLength(InvitedAddress.UnsubscribeTokenMaxLength).IsRequired();
        address.HasIndex(a => a.UnsubscribeToken).IsUnique();
        address.HasIndex(a => a.LastInvitedAt).HasFilter("\"BlockedAt\" IS NULL");
        // Two invitations at once are both counted.
        address.Property(a => a.LastInvitedAt).IsConcurrencyToken();
        address.Property(a => a.Reinstatement).IsConcurrencyToken();
        address.Property(a => a.BlockedAt).IsConcurrencyToken();
        address.HasIndex(a => a.Reinstatement).IsUnique();
        address.Ignore(a => a.IsBlocked);
    }
}

internal sealed class InviteLinkConfiguration : IEntityTypeConfiguration<InviteLink>
{
    public void Configure(EntityTypeBuilder<InviteLink> link)
    {
        link.ToTable("InviteLinks");
        link.HasKey(l => l.Id);
        link.Property(l => l.Id).HasMaxLength(Ids.MaxLength);
        link.Property(l => l.WorkspaceId).HasMaxLength(Ids.MaxLength);
        link.Property(l => l.Role).HasConversion<string>().HasMaxLength(16);
        link.Property(l => l.TokenHash).HasMaxLength(64).IsRequired();
        link.HasIndex(l => l.TokenHash).IsUnique();
        link.HasIndex(l => new { l.WorkspaceId, l.CreatedAt });
        link.Property(l => l.CreatedByAccountId).HasMaxLength(Ids.MaxLength);
        // Two people joining with the last use can't both be counted.
        link.Property(l => l.UseCount).IsConcurrencyToken();
        link.HasOne<Workspace>().WithMany().HasForeignKey(l => l.WorkspaceId).OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class AllowedEmailDomainConfiguration : IEntityTypeConfiguration<AllowedEmailDomain>
{
    public void Configure(EntityTypeBuilder<AllowedEmailDomain> domain)
    {
        domain.ToTable("AllowedEmailDomains");
        domain.HasKey(d => new { d.WorkspaceId, d.Domain });
        domain.Property(d => d.WorkspaceId).HasMaxLength(Ids.MaxLength);
        domain.Property(d => d.Domain).HasMaxLength(EmailDomains.MaxLength);
        // "Teams you can join" looks Teams up by the domain of a person's email.
        domain.HasIndex(d => d.Domain);
        domain.Property(d => d.AddedByAccountId).HasMaxLength(Ids.MaxLength);
        domain.HasOne<Workspace>().WithMany().HasForeignKey(d => d.WorkspaceId).OnDelete(DeleteBehavior.Cascade);
    }
}
