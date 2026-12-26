using Accounts.Domain.Accounts;
using Accounts.Domain.Common;
using Accounts.Domain.Workspaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Accounts.Infrastructure.Persistence;

internal sealed class WorkspaceConfiguration : IEntityTypeConfiguration<Workspace>
{
    public void Configure(EntityTypeBuilder<Workspace> workspace)
    {
        workspace.ToTable("Workspaces");
        workspace.HasKey(w => w.Id);
        workspace.Property(w => w.Id).HasMaxLength(Ids.MaxLength);
        workspace.Property(w => w.Slug).HasMaxLength(Slugs.MaxLength).IsRequired();
        // Slugs stay reserved after a soft delete, so a deleted team's links never point at a new one.
        workspace.HasIndex(w => w.Slug).IsUnique();
        workspace.Property(w => w.Name).HasMaxLength(Workspace.NameMaxLength).IsRequired();
        workspace.Property(w => w.Kind).HasConversion<string>().HasMaxLength(16);
        workspace.Property(w => w.Version).IsConcurrencyToken();
        workspace.Ignore(w => w.IsDeleted);
        workspace.Ignore(w => w.IsPersonal);
        workspace.Ignore(w => w.BillableMemberCount);
        workspace.Ignore(w => w.MemberCount);
        workspace.HasMany(w => w.Members).WithOne().HasForeignKey(m => m.WorkspaceId).OnDelete(DeleteBehavior.Cascade);
        workspace.Navigation(w => w.Members).UsePropertyAccessMode(PropertyAccessMode.Field);
        // Agents count at every seat and member check, so a loaded workspace always has them: no query that
        // materializes a Workspace can forget them (projections and counts in SQL count them themselves).
        workspace.HasMany(w => w.Agents).WithOne().HasForeignKey(a => a.WorkspaceId).OnDelete(DeleteBehavior.Cascade);
        workspace.Navigation(w => w.Agents).UsePropertyAccessMode(PropertyAccessMode.Field).AutoInclude();
        // Only for saving what the aggregate records; the log is read on its own, never with the workspace.
        workspace.HasMany(w => w.RecordedActivity).WithOne().HasForeignKey(a => a.WorkspaceId).OnDelete(DeleteBehavior.Cascade);
        workspace.Navigation(w => w.RecordedActivity).HasField("_activity").UsePropertyAccessMode(PropertyAccessMode.Field);
    }
}

internal sealed class WorkspaceMemberConfiguration : IEntityTypeConfiguration<WorkspaceMember>
{
    public void Configure(EntityTypeBuilder<WorkspaceMember> member)
    {
        member.ToTable("WorkspaceMembers");
        member.HasKey(m => new { m.WorkspaceId, m.AccountId });
        member.Property(m => m.WorkspaceId).HasMaxLength(Ids.MaxLength);
        member.Property(m => m.AccountId).HasMaxLength(Ids.MaxLength);
        member.Property(m => m.Role).HasConversion<string>().HasMaxLength(16);
        member.HasIndex(m => m.AccountId);
        member.HasOne<Account>().WithMany().HasForeignKey(m => m.AccountId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class WorkspaceAgentConfiguration : IEntityTypeConfiguration<WorkspaceAgent>
{
    public void Configure(EntityTypeBuilder<WorkspaceAgent> agent)
    {
        agent.ToTable("WorkspaceAgents");
        agent.HasKey(a => a.Id);
        agent.Property(a => a.Id).HasMaxLength(Ids.MaxLength);
        agent.Property(a => a.WorkspaceId).HasMaxLength(Ids.MaxLength);
        agent.Property(a => a.Product).HasMaxLength(WorkspaceAgent.ProductMaxLength).IsRequired();
        agent.Property(a => a.AgentRef).HasMaxLength(WorkspaceAgent.AgentRefMaxLength).IsRequired();
        agent.Property(a => a.Name).HasMaxLength(WorkspaceAgent.NameMaxLength).IsRequired();
        agent.Property(a => a.Handle).HasMaxLength(Slugs.MaxLength);
        agent.Property(a => a.Role).HasConversion<string>().HasMaxLength(16);
        agent.Property(a => a.CreatedBySub).HasMaxLength(Account.SubMaxLength).IsRequired();
        agent.HasIndex(a => new { a.WorkspaceId, a.Product, a.AgentRef }).IsUnique();
    }
}

internal sealed class WorkspaceActivityConfiguration : IEntityTypeConfiguration<WorkspaceActivity>
{
    public void Configure(EntityTypeBuilder<WorkspaceActivity> activity)
    {
        activity.ToTable("WorkspaceActivity");
        activity.HasKey(a => a.Id);
        activity.Property(a => a.Id).ValueGeneratedOnAdd();
        activity.Property(a => a.WorkspaceId).HasMaxLength(Ids.MaxLength);
        activity.Property(a => a.Action).HasMaxLength(64).IsRequired();
        activity.Property(a => a.ActorAccountId).HasMaxLength(Ids.MaxLength);
        activity.Property(a => a.ActorProduct).HasMaxLength(64);
        activity.Property(a => a.TargetAccountId).HasMaxLength(Ids.MaxLength);
        activity.Property(a => a.Subject).HasMaxLength(WorkspaceActivity.SubjectMaxLength);
        activity.Property(a => a.Product).HasMaxLength(64);
        activity.Property(a => a.From).HasMaxLength(WorkspaceActivity.ValueMaxLength);
        activity.Property(a => a.To).HasMaxLength(WorkspaceActivity.ValueMaxLength);
        activity.HasIndex(a => new { a.WorkspaceId, a.Id });
        activity.HasIndex(a => a.At);
        // What one person did lately, for the limits on inviting and on new Teams.
        activity.HasIndex(a => new { a.ActorAccountId, a.At });
    }
}
