using Accounts.Domain.Common;
using Accounts.Domain.Profiles;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Accounts.Infrastructure.Persistence;

internal sealed class ProfileRestrictionConfiguration : IEntityTypeConfiguration<ProfileRestriction>
{
    public void Configure(EntityTypeBuilder<ProfileRestriction> restriction)
    {
        restriction.ToTable("ProfileRestrictions");
        restriction.HasKey(r => new { r.Source, r.ProfileId });
        restriction.Property(r => r.Source).HasMaxLength(63);
        restriction.Property(r => r.ProfileId).HasMaxLength(Ids.MaxLength);
        restriction.HasOne<Profile>().WithMany().HasForeignKey(r => r.ProfileId).OnDelete(DeleteBehavior.Cascade);
        restriction.Property(r => r.Position).IsConcurrencyToken();
        restriction.HasIndex(r => r.FeedId).IsUnique();
    }
}

internal sealed class ProfileRestrictionCursorConfiguration : IEntityTypeConfiguration<ProfileRestrictionCursor>
{
    public void Configure(EntityTypeBuilder<ProfileRestrictionCursor> cursor)
    {
        cursor.ToTable("ProfileRestrictionCursors");
        cursor.HasKey(c => c.Source);
        cursor.Property(c => c.Source).HasMaxLength(63);
        cursor.Property(c => c.Position).IsConcurrencyToken();
        cursor.Property(c => c.Acknowledged).IsConcurrencyToken();
    }
}
