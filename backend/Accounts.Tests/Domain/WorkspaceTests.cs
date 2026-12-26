using Accounts.Domain.Accounts;
using Accounts.Domain.Common;
using Accounts.Domain.Workspaces;
using FluentAssertions;

namespace Accounts.Tests.Domain;

public class WorkspaceTests
{
    private static readonly DateTime Now = new(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc);

    private static Account NewAccount(string name) =>
        Account.Create($"sub-{name}", $"{name}@example.com", true, name, name, Now);

    private static (Workspace Team, Account Owner) NewTeam()
    {
        var owner = NewAccount("owner");
        return (Workspace.CreateTeam(owner, "Acme", "acme", Now), owner);
    }

    private static DomainException Fails(Action action) => action.Should().Throw<DomainException>().Which;

    [Fact]
    public void Personal_HasExactlyOneOwner_AndRefusesMembershipChanges()
    {
        var owner = NewAccount("ada");
        var personal = Workspace.CreatePersonal(owner, "ada", Now);

        personal.Kind.Should().Be(WorkspaceKind.Personal);
        personal.Members.Should().ContainSingle(m => m.AccountId == owner.Id && m.Role == WorkspaceRole.Owner);
        personal.Id.Should().MatchRegex("^ws_[0-9a-hjkmnp-tv-z]{26}$");

        Fails(() => personal.AddMember(NewAccount("bob"), WorkspaceRole.Member, MembershipCaps.None, Now)).Code.Should().Be("personal-workspace");
        Fails(() => personal.EnsureCanInvite(owner.Id, WorkspaceRole.Member, MembershipCaps.None)).Code.Should().Be("personal-workspace");
        Fails(() => personal.Delete(owner.Id, Now)).Code.Should().Be("personal-workspace");
        Fails(() => personal.Leave(owner.Id, Now)).Code.Should().Be("personal-workspace");
        Fails(() => personal.TransferOwnership(owner.Id, "acc_x", MembershipCaps.None, Now)).Code.Should().Be("personal-workspace");
    }

    [Fact]
    public void LastOwner_CannotLeave_BeDemoted_OrRemoved()
    {
        var (team, owner) = NewTeam();
        var admin = NewAccount("admin");
        team.AddMember(admin, WorkspaceRole.Admin, MembershipCaps.None, Now);

        Fails(() => team.Leave(owner.Id, Now)).Code.Should().Be("last-owner");
        Fails(() => team.ChangeRole(owner.Id, owner.Id, WorkspaceRole.Admin, MembershipCaps.None, Now)).Code.Should().Be("last-owner");
        Fails(() => team.RemoveMember(owner.Id, owner.Id, Now)).Code.Should().Be("last-owner");

        team.ChangeRole(owner.Id, admin.Id, WorkspaceRole.Owner, MembershipCaps.None, Now);
        team.Leave(owner.Id, Now);
        team.Members.Should().ContainSingle().Which.Role.Should().Be(WorkspaceRole.Owner);
    }

    [Fact]
    public void Admins_ManageRolesBelowOwner_ButNotOwners()
    {
        var (team, owner) = NewTeam();
        var admin = NewAccount("admin");
        var member = NewAccount("member");
        team.AddMember(admin, WorkspaceRole.Admin, MembershipCaps.None, Now);
        team.AddMember(member, WorkspaceRole.Member, MembershipCaps.None, Now);

        team.ChangeRole(admin.Id, member.Id, WorkspaceRole.Viewer, MembershipCaps.None, Now);
        team.FindMember(member.Id)!.Role.Should().Be(WorkspaceRole.Viewer);

        Fails(() => team.ChangeRole(admin.Id, owner.Id, WorkspaceRole.Member, MembershipCaps.None, Now)).Code.Should().Be("owner-only");
        Fails(() => team.ChangeRole(admin.Id, member.Id, WorkspaceRole.Owner, MembershipCaps.None, Now)).Code.Should().Be("owner-only");
        Fails(() => team.RemoveMember(admin.Id, owner.Id, Now)).Code.Should().Be("owner-only");
        Fails(() => team.EnsureCanInvite(admin.Id, WorkspaceRole.Owner, MembershipCaps.None)).Code.Should().Be("owner-only");

        team.RemoveMember(admin.Id, member.Id, Now);
        team.FindMember(member.Id).Should().BeNull();
    }

    [Theory]
    [InlineData(WorkspaceRole.Member)]
    [InlineData(WorkspaceRole.Viewer)]
    public void MembersAndViewers_CannotManage(WorkspaceRole role)
    {
        var (team, owner) = NewTeam();
        var someone = NewAccount("someone");
        team.AddMember(someone, role, MembershipCaps.None, Now);

        Fails(() => team.Rename(someone.Id, "New", Now)).Kind.Should().Be(DomainErrorKind.Forbidden);
        Fails(() => team.ChangeRole(someone.Id, owner.Id, WorkspaceRole.Member, MembershipCaps.None, Now)).Code.Should().Be("insufficient-role");
        Fails(() => team.EnsureCanInvite(someone.Id, WorkspaceRole.Viewer, MembershipCaps.None)).Code.Should().Be("insufficient-role");
        Fails(() => team.Delete(someone.Id, Now)).Code.Should().Be("owner-only");
    }

    [Fact]
    public void TransferOwnership_MakesTargetOwner_AndActorAdmin()
    {
        var (team, owner) = NewTeam();
        var member = NewAccount("member");
        team.AddMember(member, WorkspaceRole.Member, MembershipCaps.None, Now);

        Fails(() => team.TransferOwnership(member.Id, owner.Id, MembershipCaps.None, Now)).Code.Should().Be("owner-only");
        Fails(() => team.TransferOwnership(owner.Id, owner.Id, MembershipCaps.None, Now)).Code.Should().Be("invalid-target");

        team.TransferOwnership(owner.Id, member.Id, MembershipCaps.None, Now);

        team.FindMember(member.Id)!.Role.Should().Be(WorkspaceRole.Owner);
        team.FindMember(owner.Id)!.Role.Should().Be(WorkspaceRole.Admin);
    }

    [Fact]
    public void Delete_IsOwnerOnly_AndSoft()
    {
        var (team, owner) = NewTeam();
        var admin = NewAccount("admin");
        team.AddMember(admin, WorkspaceRole.Admin, MembershipCaps.None, Now);

        Fails(() => team.Delete(admin.Id, Now)).Code.Should().Be("owner-only");
        team.Delete(owner.Id, Now);
        team.IsDeleted.Should().BeTrue();
        team.Members.Should().HaveCount(2);
    }

    [Fact]
    public void MemberLimit_CountsEveryone_SeatsCountBillableOnly()
    {
        var (team, owner) = NewTeam();
        var caps = new MembershipCaps(MaxMembers: 3, MaxSeats: 2);
        team.AddMember(NewAccount("b"), WorkspaceRole.Member, caps, Now);

        // Two billable members fill both seats; a Viewer still fits under the member limit.
        Fails(() => team.AddMember(NewAccount("c"), WorkspaceRole.Member, caps, Now)).Code.Should().Be("seat-limit");
        var viewer = NewAccount("viewer");
        team.AddMember(viewer, WorkspaceRole.Viewer, caps, Now);

        Fails(() => team.AddMember(NewAccount("d"), WorkspaceRole.Viewer, caps, Now)).Code.Should().Be("member-limit");
        Fails(() => team.EnsureCanInvite(owner.Id, WorkspaceRole.Viewer, caps)).Code.Should().Be("member-limit");
        Fails(() => team.ChangeRole(owner.Id, viewer.Id, WorkspaceRole.Member, caps, Now)).Code.Should().Be("seat-limit");
    }

    [Fact]
    public void AddMember_Twice_IsAConflict()
    {
        var (team, _) = NewTeam();
        var bob = NewAccount("bob");
        team.AddMember(bob, WorkspaceRole.Member, MembershipCaps.None, Now);

        Fails(() => team.AddMember(bob, WorkspaceRole.Member, MembershipCaps.None, Now)).Code.Should().Be("already-member");
    }

    [Fact]
    public void EveryMutation_ChangesTheConcurrencyVersion()
    {
        var (team, owner) = NewTeam();
        var version = team.Version;

        team.Rename(owner.Id, "Acme 2", Now);

        team.Version.Should().NotBe(version);
        Fails(() => team.Rename(owner.Id, "Acme\nBcc: x@example.com", Now)).Code.Should().Be("invalid-name");
        Fails(() => team.Rename(owner.Id, "Acme\u0007", Now)).Code.Should().Be("invalid-name");
        Fails(() => team.Rename(owner.Id, "Ac\u200Bme", Now)).Code.Should().Be("invalid-name", "it looks like Acme");
        Fails(() => team.AddAgent(owner.Id, "caxadia", "r9", "Bot\r\nX", WorkspaceRole.Viewer, owner.Sub, MembershipCaps.None, Now))
            .Code.Should().Be("invalid-name");
    }

    [Fact]
    public void NonMembers_GetNotFound()
    {
        var (team, _) = NewTeam();

        Fails(() => team.RequireMember("acc_stranger")).Code.Should().Be("workspace-not-found");
    }
    [Fact]
    public void Agents_AreMembersOrViewers_OfTeamsOnly_ManagedByOwnersAndAdmins()
    {
        var (team, owner) = NewTeam();
        var member = NewAccount("member");
        team.AddMember(member, WorkspaceRole.Member, MembershipCaps.None, Now);
        var personal = Workspace.CreatePersonal(owner, "owner", Now);

        var agent = team.AddAgent(owner.Id, "caxadia", "ref", " Scout ", WorkspaceRole.Member, owner.Sub, MembershipCaps.None, Now);
        agent.Id.Should().MatchRegex("^agt_[0-9a-hjkmnp-tv-z]{26}$");
        agent.Name.Should().Be("Scout");
        agent.CreatedBySub.Should().Be(owner.Sub);
        team.FindAgentByRef("caxadia", "ref").Should().BeSameAs(agent);
        team.FindAgentByRef("chaox", "ref").Should().BeNull("agents are product-scoped");
        team.FindAgent("chaox", agent.Id).Should().BeNull();

        Fails(() => team.AddAgent(owner.Id, "caxadia", "ref", "Again", WorkspaceRole.Member, owner.Sub, MembershipCaps.None, Now)).Code.Should().Be("agent-exists");
        Fails(() => team.AddAgent(owner.Id, "caxadia", "r2", "x", WorkspaceRole.Admin, owner.Sub, MembershipCaps.None, Now)).Code.Should().Be("invalid-role");
        Fails(() => team.AddAgent(owner.Id, "caxadia", "r2", "x", WorkspaceRole.Owner, owner.Sub, MembershipCaps.None, Now)).Code.Should().Be("invalid-role");
        Fails(() => team.ChangeAgent(owner.Id, "caxadia", agent.Id, WorkspaceRole.Admin, null, MembershipCaps.None, Now)).Code.Should().Be("invalid-role");
        Fails(() => team.AddAgent(member.Id, "caxadia", "r2", "x", WorkspaceRole.Viewer, owner.Sub, MembershipCaps.None, Now)).Code.Should().Be("role-not-allowed");
        Fails(() => team.AddAgent("acc_stranger", "caxadia", "r2", "x", WorkspaceRole.Viewer, owner.Sub, MembershipCaps.None, Now)).Code.Should().Be("not-a-member");
        Fails(() => team.EnsureCanManageAgents(null)).Code.Should().Be("not-a-member");
        Fails(() => personal.AddAgent(owner.Id, "caxadia", "r2", "x", WorkspaceRole.Viewer, owner.Sub, MembershipCaps.None, Now)).Code.Should().Be("team-only");
        Fails(() => team.AddAgent(owner.Id, "caxadia", "r2", "", WorkspaceRole.Viewer, owner.Sub, MembershipCaps.None, Now)).Code.Should().Be("invalid-name");
        Fails(() => team.AddAgent(owner.Id, "caxadia", "r2", new string('x', 101), WorkspaceRole.Viewer, owner.Sub, MembershipCaps.None, Now)).Code.Should().Be("invalid-name");
    }

    [Fact]
    public void Agents_CountAgainstSeatsAndMembers_LikePeople()
    {
        var (team, owner) = NewTeam();
        var viewer = NewAccount("viewer");
        team.AddMember(viewer, WorkspaceRole.Viewer, MembershipCaps.None, Now);
        var caps = new MembershipCaps(MaxMembers: 4, MaxSeats: 2);

        var agent = team.AddAgent(owner.Id, "caxadia", "a", "A", WorkspaceRole.Member, owner.Sub, caps, Now);
        team.BillableMemberCount.Should().Be(2);
        team.MemberCount.Should().Be(3);

        // Seats are full: people and Member agents are refused, Viewers of both kinds aren't.
        Fails(() => team.AddAgent(owner.Id, "caxadia", "b", "B", WorkspaceRole.Member, owner.Sub, caps, Now))
            .Should().BeOfType<WorkspaceLimitException>().Which.WorkspaceId.Should().Be(team.Id);
        Fails(() => team.EnsureCanInvite(owner.Id, WorkspaceRole.Member, caps)).Code.Should().Be("seat-limit");
        Fails(() => team.AddMember(NewAccount("c"), WorkspaceRole.Member, caps, Now)).Code.Should().Be("seat-limit");
        Fails(() => team.ChangeRole(owner.Id, viewer.Id, WorkspaceRole.Member, caps, Now)).Code.Should().Be("seat-limit");
        Fails(() => team.TransferOwnership(owner.Id, viewer.Id, caps, Now)).Code.Should().Be("seat-limit");
        var second = team.AddAgent(owner.Id, "caxadia", "b", "B", WorkspaceRole.Viewer, owner.Sub, caps, Now);
        Fails(() => team.ChangeAgent(owner.Id, "caxadia", second.Id, WorkspaceRole.Member, null, caps, Now)).Code.Should().Be("seat-limit");

        // Members are full (4): every kind is refused.
        Fails(() => team.AddAgent(owner.Id, "caxadia", "c", "C", WorkspaceRole.Viewer, owner.Sub, caps, Now)).Code.Should().Be("member-limit");
        Fails(() => team.AddMember(NewAccount("d"), WorkspaceRole.Viewer, caps, Now)).Code.Should().Be("member-limit");

        // A Member agent made a Viewer frees its seat; removing an agent frees its place.
        team.ChangeAgent(owner.Id, "caxadia", agent.Id, WorkspaceRole.Viewer, "A2", caps, Now).Name.Should().Be("A2");
        team.BillableMemberCount.Should().Be(1);
        team.RemoveAgent("caxadia", second.Id, Now, owner.Id).Should().BeTrue();
        team.RemoveAgent("caxadia", second.Id, Now, owner.Id).Should().BeFalse("already gone");
        team.MemberCount.Should().Be(3);
    }

    [Fact]
    public void AgentChanges_RaiseTheVersion_AndDeletingTheTeamRemovesThem()
    {
        var (team, owner) = NewTeam();
        var version = team.Version;
        var agent = team.AddAgent(owner.Id, "caxadia", "a", "A", WorkspaceRole.Member, owner.Sub, MembershipCaps.None, Now);
        team.Version.Should().Be(version + 1);
        team.ChangeAgent(owner.Id, "caxadia", agent.Id, WorkspaceRole.Member, "A", MembershipCaps.None, Now);
        team.Version.Should().Be(version + 1, "nothing changed");
        team.ChangeAgent(owner.Id, "caxadia", agent.Id, null, "B", MembershipCaps.None, Now);
        team.Version.Should().Be(version + 2);

        team.Delete(owner.Id, Now);

        team.Agents.Should().BeEmpty();
        team.Members.Should().ContainSingle("people stay, so their claims can drop the deleted team");
    }

    [Fact]
    public void AccountDeletion_DeletesOwnWorkspaces_LeavesShared_AndWaitsForASoleOwner()
    {
        var ada = NewAccount("ada");
        var bob = NewAccount("bob");
        var personal = Workspace.CreatePersonal(ada, "ada", Now);
        var solo = Workspace.CreateTeam(ada, "Solo", "solo", Now);
        solo.AddAgent(ada.Id, "caxadia", "agent-1", "Helper", WorkspaceRole.Member, ada.Sub, MembershipCaps.None, Now);
        var shared = Workspace.CreateTeam(ada, "Shared", "shared", Now);
        shared.AddMember(bob, WorkspaceRole.Member, MembershipCaps.None, Now);
        var coOwned = Workspace.CreateTeam(ada, "Co", "co-owned", Now);
        coOwned.AddMember(bob, WorkspaceRole.Owner, MembershipCaps.None, Now);

        personal.EffectOfDeletingAccount(ada.Id).Should().Be(AccountDeletionEffect.Delete);
        solo.EffectOfDeletingAccount(ada.Id).Should().Be(AccountDeletionEffect.Delete, "agents aren't people");
        shared.EffectOfDeletingAccount(ada.Id).Should().Be(AccountDeletionEffect.SoleOwner);
        shared.EffectOfDeletingAccount(bob.Id).Should().Be(AccountDeletionEffect.Leave);
        coOwned.EffectOfDeletingAccount(ada.Id).Should().Be(AccountDeletionEffect.Leave);
        Fails(() => personal.EffectOfDeletingAccount(bob.Id)).Code.Should().Be("workspace-not-found");

        personal.DeleteWithAccount(ada.Id, Now);
        personal.IsDeleted.Should().BeTrue();
        solo.DeleteWithAccount(ada.Id, Now);
        solo.Agents.Should().BeEmpty();
        Fails(() => shared.DeleteWithAccount(ada.Id, Now)).Code.Should().Be("workspace-has-members");
        shared.IsDeleted.Should().BeFalse();
    }

    [Fact]
    public void DeletedAccount_KeepsOnlyItsIdAndSubject()
    {
        var ada = NewAccount("ada");
        ada.MarkDeleted(Now);

        ada.IsDeleted.Should().BeTrue();
        ada.Sub.Should().Be("sub-ada");
        ada.Email.Should().BeEmpty();
        ada.EmailVerified.Should().BeFalse();
        ada.HasVerifiedEmail("ada@example.com").Should().BeFalse();
        ada.Name.Should().Be(Account.DeletedName);
        ada.Username.Should().BeNull();
    }
}
