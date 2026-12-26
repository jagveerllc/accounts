using Accounts.Domain.Accounts;
using Accounts.Domain.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Accounts.Infrastructure.Persistence;

internal sealed class AccountConfiguration : IEntityTypeConfiguration<Account>
{
    public void Configure(EntityTypeBuilder<Account> account)
    {
        account.ToTable("Accounts");
        account.HasKey(a => a.Id);
        account.Property(a => a.Id).HasMaxLength(Ids.MaxLength);
        account.Property(a => a.Sub).HasMaxLength(255).IsRequired();
        account.HasIndex(a => a.Sub).IsUnique();
        account.Property(a => a.Email).HasMaxLength(254).IsRequired();
        account.Property(a => a.EmailNormalized).HasMaxLength(254).IsRequired();
        account.HasIndex(a => a.EmailNormalized);
        account.Property(a => a.Name).HasMaxLength(255).IsRequired();
        account.Property(a => a.Username).HasMaxLength(255);
        account.Property(a => a.ClaimSyncError).HasMaxLength(2000);
        // A profile, sign-in or claim refresh started before deletion cannot refill a tombstone.
        account.Property(a => a.DeletedAt).IsConcurrencyToken();
        account.Ignore(a => a.IsDeleted);
        account.Ignore(a => a.LastActiveAt);
    }
}

internal sealed class AccountDeletionConfiguration : IEntityTypeConfiguration<AccountDeletion>
{
    public void Configure(EntityTypeBuilder<AccountDeletion> deletion)
    {
        deletion.ToTable("AccountDeletions");
        deletion.HasKey(d => d.Id);
        // Assigned in commit order on save (AssignAccountDeletionIdsAsync), never by the database.
        deletion.Property(d => d.Id).ValueGeneratedNever();
        deletion.Property(d => d.AccountId).HasMaxLength(Ids.MaxLength);
        deletion.HasIndex(d => d.AccountId).IsUnique();
        deletion.Property(d => d.Sub).HasMaxLength(Account.SubMaxLength).IsRequired();
        deletion.Property(d => d.IdentityError).HasMaxLength(AccountDeletion.ErrorMaxLength);
        deletion.HasIndex(d => d.IdentityNextAttemptAt).HasFilter("\"IdentityDeletedAt\" IS NULL");
    }
}
