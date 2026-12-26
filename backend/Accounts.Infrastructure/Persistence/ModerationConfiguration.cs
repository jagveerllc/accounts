using Accounts.Domain.Accounts;
using Accounts.Domain.Common;
using Accounts.Domain.Moderation;
using Accounts.Domain.Profiles;
using Accounts.Domain.Workspaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Accounts.Infrastructure.Persistence;

internal sealed class ProfileClearanceConfiguration : IEntityTypeConfiguration<ProfileClearance>
{
    public void Configure(EntityTypeBuilder<ProfileClearance> action)
    {
        action.ToTable("ProfileClearances");
        action.HasKey(c => c.Id);
        action.Property(c => c.ProfileId).HasMaxLength(Ids.MaxLength);
        action.Property(c => c.ModeratorAccountId).HasMaxLength(Ids.MaxLength);
        action.Property(c => c.Parts).HasMaxLength(64);
        action.Property(c => c.Reason).HasMaxLength(ReportDecision.ReasonMaxLength);
        action.HasOne<Profile>().WithMany().HasForeignKey(c => c.ProfileId).OnDelete(DeleteBehavior.Cascade);
        action.HasIndex(c => c.ModeratorAccountId);
    }
}

internal sealed class ReportCaseConfiguration : IEntityTypeConfiguration<ReportCase>
{
    public void Configure(EntityTypeBuilder<ReportCase> item)
    {
        item.ToTable("ReportCases");
        item.HasKey(c => c.Id);
        item.Property(c => c.Id).HasMaxLength(Ids.MaxLength);
        item.Property(c => c.Product).HasMaxLength(ReportCase.ProductMaxLength).IsRequired();
        item.Property(c => c.Kind).HasMaxLength(ReportCase.KindMaxLength).IsRequired();
        item.Property(c => c.ItemId).HasMaxLength(ReportCase.ItemIdMaxLength).IsRequired();
        item.Property(c => c.AuthorWorkspaceId).HasMaxLength(Ids.MaxLength).IsRequired();
        item.Property(c => c.Version).HasMaxLength(ReportCase.VersionMaxLength).IsRequired();
        item.Property(c => c.Url).HasMaxLength(ReportCase.UrlMaxLength);
        item.Property(c => c.Title).HasMaxLength(ReportCase.TitleMaxLength);
        item.Property(c => c.Text).HasMaxLength(ReportCase.TextMaxLength);
        item.Property(c => c.Context).HasMaxLength(ReportCase.ContextMaxLength);
        item.Property(c => c.State).HasConversion<string>().HasMaxLength(16);
        item.Property(c => c.Revision).IsConcurrencyToken();
        item.HasIndex(c => new { c.Product, c.Kind, c.ItemId }).IsUnique();
        item.HasIndex(c => c.AuthorWorkspaceId);
        item.HasIndex(c => new { c.OpenedAt, c.Id }).HasFilter("\"State\" <> 'Closed'");
        item.HasIndex(c => new { c.ClosedAt, c.Id });
        item.HasOne<Workspace>().WithMany().HasForeignKey(c => c.AuthorWorkspaceId).OnDelete(DeleteBehavior.Cascade);
        item.HasMany(c => c.Reports).WithOne().HasForeignKey(r => r.CaseId).OnDelete(DeleteBehavior.Cascade);
        item.HasMany(c => c.Decisions).WithOne().HasForeignKey(d => d.CaseId).OnDelete(DeleteBehavior.Cascade);
        item.Navigation(c => c.Reports).UsePropertyAccessMode(PropertyAccessMode.Field);
        item.Navigation(c => c.Decisions).UsePropertyAccessMode(PropertyAccessMode.Field);
    }
}

internal sealed class ReportConfiguration : IEntityTypeConfiguration<Report>
{
    public void Configure(EntityTypeBuilder<Report> report)
    {
        report.ToTable("Reports");
        report.HasKey(r => r.Id);
        report.Property(r => r.Id).HasMaxLength(Ids.MaxLength).ValueGeneratedNever();
        report.Property(r => r.CaseId).HasMaxLength(Ids.MaxLength);
        report.Property(r => r.ReporterAccountId).HasMaxLength(Ids.MaxLength).IsRequired();
        report.Property(r => r.Product).HasMaxLength(ReportCase.ProductMaxLength).IsRequired();
        report.Property(r => r.Category).HasConversion<string>().HasMaxLength(16);
        report.Property(r => r.Reason).HasMaxLength(Report.ReasonMaxLength);
        report.Property(r => r.Version).HasMaxLength(ReportCase.VersionMaxLength).IsRequired();
        report.HasIndex(r => new { r.CaseId, r.ReporterAccountId }).IsUnique();
        report.HasIndex(r => new { r.ReporterAccountId, r.CreatedAt });
        report.HasOne<Account>().WithMany().HasForeignKey(r => r.ReporterAccountId).OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class ReportImageConfiguration : IEntityTypeConfiguration<ReportImage>
{
    public void Configure(EntityTypeBuilder<ReportImage> image)
    {
        image.ToTable("ReportImages");
        image.HasKey(i => i.Id);
        image.Property(i => i.Id).ValueGeneratedOnAdd();
        image.Property(i => i.CaseId).HasMaxLength(Ids.MaxLength).IsRequired();
        image.Property(i => i.Type).HasMaxLength(16).IsRequired();
        image.HasOne<ReportCase>().WithMany().HasForeignKey(i => i.CaseId).OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class ReportDecisionConfiguration : IEntityTypeConfiguration<ReportDecision>
{
    public void Configure(EntityTypeBuilder<ReportDecision> decision)
    {
        decision.ToTable("ReportDecisions");
        decision.HasKey(d => d.Id);
        // By the database, while the table is locked (LockFeedAsync).
        decision.Property(d => d.Id).ValueGeneratedOnAdd();
        decision.Property(d => d.Reason).HasMaxLength(ReportDecision.ReasonMaxLength);
        decision.Property(d => d.ModeratorAccountId).HasMaxLength(Ids.MaxLength);
        decision.Property(d => d.Version).HasMaxLength(ReportCase.VersionMaxLength).IsRequired();
        decision.HasOne(d => d.Appeal).WithOne().HasForeignKey<ReportAppeal>(a => a.DecisionId).OnDelete(DeleteBehavior.Cascade);
        decision.Navigation(d => d.Appeal).AutoInclude();
    }
}

internal sealed class ReportAppealConfiguration : IEntityTypeConfiguration<ReportAppeal>
{
    public void Configure(EntityTypeBuilder<ReportAppeal> appeal)
    {
        appeal.ToTable("ReportAppeals");
        appeal.HasKey(a => a.DecisionId);
        appeal.Property(a => a.DecisionId).ValueGeneratedNever();
        appeal.Property(a => a.AccountId).HasMaxLength(Ids.MaxLength).IsRequired();
        appeal.Property(a => a.Text).HasMaxLength(ReportAppeal.TextMaxLength).IsRequired();
    }
}
