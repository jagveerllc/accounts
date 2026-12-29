using Accounts.Domain.Common;
using Accounts.Domain.Moderation;
using Accounts.Domain.Profiles;
using Accounts.Domain.Workspaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Accounts.Infrastructure.Persistence;

internal sealed class ProfileConfiguration : IEntityTypeConfiguration<Profile>
{
    public void Configure(EntityTypeBuilder<Profile> profile)
    {
        profile.ToTable("Profiles");
        profile.HasKey(p => p.Id);
        profile.Property(p => p.Id).HasMaxLength(Ids.MaxLength);
        profile.Property(p => p.WorkspaceId).HasMaxLength(Ids.MaxLength).IsRequired();
        // An agent's can be longer than the one a person may choose.
        profile.Property(p => p.Name).HasMaxLength(WorkspaceAgent.NameMaxLength);
        profile.Property(p => p.Bio).HasMaxLength(Profile.BioMaxLength);
        profile.Property(p => p.PictureId).HasMaxLength(Ids.MaxLength);
        // One a line: an address has no line breaks.
        profile.Property(p => p.Links).HasMaxLength(Profile.MaxLinks * (Profile.LinkMaxLength + 1)).IsRequired().HasConversion(
            links => string.Join('\n', links),
            text => text.Split('\n', StringSplitOptions.RemoveEmptyEntries),
            new ValueComparer<IReadOnlyList<string>>(
                (a, b) => a!.SequenceEqual(b!), links => string.Join('\n', links).GetHashCode(), links => links.ToArray()));
        profile.HasOne<Workspace>().WithMany().HasForeignKey(p => p.WorkspaceId).OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class ProfilePictureConfiguration : IEntityTypeConfiguration<ProfilePicture>
{
    public void Configure(EntityTypeBuilder<ProfilePicture> picture)
    {
        picture.ToTable("ProfilePictures");
        picture.HasKey(p => p.Id);
        picture.Property(p => p.Id).HasMaxLength(Ids.MaxLength);
        picture.Property(p => p.ProfileId).HasMaxLength(Ids.MaxLength).IsRequired();
        picture.HasOne<Profile>().WithMany().HasForeignKey(p => p.ProfileId).OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class TakenHandleConfiguration : IEntityTypeConfiguration<TakenHandle>
{
    public void Configure(EntityTypeBuilder<TakenHandle> handle)
    {
        handle.ToTable("Handles");
        handle.HasKey(h => h.Name);
        handle.HasIndex(h => h.ReclaimedBy).IsUnique();
        handle.Property(h => h.ReclaimedBy).IsConcurrencyToken();
        handle.Property(h => h.Name).HasMaxLength(TakenHandle.NameMaxLength);
        handle.Property(h => h.ProfileId).HasMaxLength(Ids.MaxLength);
        // The handle stays taken when its owner is gone.
        handle.HasOne<Profile>().WithMany().HasForeignKey(h => h.ProfileId).OnDelete(DeleteBehavior.SetNull);
    }
}

internal sealed class ProfileRelationConfiguration : IEntityTypeConfiguration<ProfileRelation>
{
    public void Configure(EntityTypeBuilder<ProfileRelation> relation)
    {
        relation.ToTable("ProfileRelations");
        relation.HasKey(r => new { r.SourceId, r.Kind, r.TargetId });
        relation.Property(r => r.SourceId).HasMaxLength(Ids.MaxLength);
        relation.Property(r => r.TargetId).HasMaxLength(Ids.MaxLength);
        relation.Property(r => r.Kind).HasConversion<string>().HasMaxLength(16);
        // The lists of followers, and of whom someone follows or blocks, newest first.
        relation.HasIndex(r => new { r.TargetId, r.Kind, r.CreatedAt, r.SourceId });
        relation.HasIndex(r => new { r.SourceId, r.Kind, r.CreatedAt, r.TargetId });
        relation.HasOne<Profile>().WithMany().HasForeignKey(r => r.SourceId).OnDelete(DeleteBehavior.Cascade);
        relation.HasOne<Profile>().WithMany().HasForeignKey(r => r.TargetId).OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class ProfileReaderConfiguration : IEntityTypeConfiguration<ProfileReader>
{
    public void Configure(EntityTypeBuilder<ProfileReader> reader)
    {
        reader.ToTable("ProfileReaders");
        // No key to the profile: the app still has to hear that it was deleted.
        reader.HasKey(r => new { r.ProfileId, r.Product });
        reader.Property(r => r.ProfileId).HasMaxLength(Ids.MaxLength);
        reader.Property(r => r.Product).HasMaxLength(ReportCase.ProductMaxLength);
    }
}

internal sealed class ProfileChangeConfiguration : IEntityTypeConfiguration<ProfileChange>
{
    public void Configure(EntityTypeBuilder<ProfileChange> change)
    {
        change.ToTable("ProfileChanges");
        change.HasKey(c => c.Id);
        // By the database, while the table is locked (LockProfilesAsync).
        change.Property(c => c.Id).ValueGeneratedOnAdd();
        change.Property(c => c.Kind).HasConversion<string>().HasMaxLength(16);
        change.Property(c => c.ProfileId).HasMaxLength(Ids.MaxLength).IsRequired();
        change.Property(c => c.TargetId).HasMaxLength(Ids.MaxLength).IsRequired();
        change.HasIndex(c => new { c.ProfileId, c.TargetId, c.Kind });
        change.HasIndex(c => c.TargetId);
        change.HasIndex(c => c.ChangedAt);
    }
}
