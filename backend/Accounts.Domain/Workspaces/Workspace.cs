using Accounts.Domain.Accounts;
using Accounts.Domain.Common;
using Accounts.Domain.Invitations;

namespace Accounts.Domain.Workspaces;

/// <summary>
/// Owns content, membership and billing. Every rule about who may change membership lives here:
/// <list type="bullet">
/// <item>Every workspace has at least one Owner.</item>
/// <item>Admins manage members and roles below Owner; they can't change Owners or make new ones.</item>
/// <item>A Personal workspace has exactly one member (its Owner), can't be deleted, left, invited to or transferred.</item>
/// <item>Only an Owner deletes a Team (soft delete) or transfers ownership.</item>
/// <item>A Team may also have agents (<see cref="WorkspaceAgent"/>), which Owners and Admins create through a
/// product. They count at every checkpoint people do: every agent against the members limit, a Member agent
/// against the seats.</item>
/// </list>
/// <see cref="Version"/> changes with every mutation; it is the concurrency token, so two changes based on the
/// same state can't both be saved (for example two invitations accepted into the last free place).
/// </summary>
public sealed class Workspace
{
    public const int NameMaxLength = 80;

    private readonly List<WorkspaceMember> _members = [];
    private readonly List<WorkspaceAgent> _agents = [];
    private readonly List<WorkspaceActivity> _activity = [];

    private Workspace()
    {
    }

    public string Id { get; private set; } = string.Empty;

    /// <summary>
    /// The address in the apps, and the handle of the person or the Team (<see cref="Profiles.TakenHandle"/>). A Personal
    /// workspace's is random until its person picks one.
    /// </summary>
    public string Slug { get; private set; } = string.Empty;

    public string Name { get; private set; } = string.Empty;

    public WorkspaceKind Kind { get; private set; }

    public DateTime CreatedAt { get; private set; }

    public DateTime UpdatedAt { get; private set; }

    /// <summary>Set when a Team is deleted. Deleted workspaces disappear from lists and claims.</summary>
    public DateTime? DeletedAt { get; private set; }

    public uint Version { get; private set; }

    /// <summary>
    /// The revision of the workspace's shared fields in the <c>workspaces</c> claim (<c>v</c>): name, slug, kind and its
    /// entitlements. Starts at 1 and only grows: the database increments it in the same transaction as every such
    /// change (<c>AccountsDbContext</c>), so apps can order updates by it.
    /// </summary>
    public long ClaimRevision { get; private set; }

    public IReadOnlyCollection<WorkspaceMember> Members => _members;

    /// <summary>The products' agents (Teams only). Deleting the Team removes them.</summary>
    public IReadOnlyCollection<WorkspaceAgent> Agents => _agents;

    /// <summary>
    /// Activity entries recorded on this instance, saved with it. Never loaded with the workspace: the log is read on
    /// its own (<c>GET .../activity</c>).
    /// </summary>
    public IReadOnlyCollection<WorkspaceActivity> RecordedActivity => _activity;

    public bool IsDeleted => DeletedAt.HasValue;

    public bool IsPersonal => Kind == WorkspaceKind.Personal;

    /// <summary>What the members limit counts: people and agents.</summary>
    public int MemberCount => _members.Count + _agents.Count;

    /// <summary>What takes a seat: Owners, Admins and Members, people and agents alike (Viewers don't).</summary>
    public int BillableMemberCount => _members.Count(m => m.Role.IsBillable()) + _agents.Count(a => a.Role.IsBillable());

    public static Workspace CreatePersonal(Account owner, string slug, DateTime now) =>
        Create(WorkspaceKind.Personal, owner, "Personal", slug, now);

    public static Workspace CreateTeam(Account owner, string name, string slug, DateTime now) =>
        Create(WorkspaceKind.Team, owner, name, slug, now);

    private static Workspace Create(WorkspaceKind kind, Account owner, string name, string slug, DateTime now)
    {
        var workspace = new Workspace
        {
            Id = Ids.New(Ids.Workspace, now),
            Kind = kind,
            Name = ShownName.Valid(name, NameMaxLength),
            Slug = ValidSlug(slug),
            CreatedAt = now,
            UpdatedAt = now,
            ClaimRevision = 1
        };
        workspace._members.Add(new WorkspaceMember(workspace.Id, owner.Id, WorkspaceRole.Owner, now));
        workspace.Record(WorkspaceActivity.WorkspaceCreated, now, owner.Id, to: workspace.Name);
        return workspace;
    }

    public WorkspaceMember? FindMember(string accountId) => _members.FirstOrDefault(m => m.AccountId == accountId);

    /// <summary>The caller's membership. Non-members get "not found", so they learn nothing about the workspace.</summary>
    public WorkspaceMember RequireMember(string accountId) =>
        FindMember(accountId) ?? throw NotFound();

    public static DomainException NotFound() =>
        DomainException.NotFound("workspace-not-found", "Workspace not found.");

    public void Rename(string actorId, string name, DateTime now)
    {
        RequireManager(actorId);
        var before = Name;
        Name = ShownName.Valid(name, NameMaxLength);
        if (Name != before)
            Record(WorkspaceActivity.WorkspaceRenamed, now, actorId, from: before, to: Name);
        Touch(now);
    }

    /// <summary>Changes the address. The caller checks that the new one is free.</summary>
    public void ChangeSlug(string actorId, string slug, DateTime now)
    {
        RequireManager(actorId);
        MoveTo(slug, now, actorId);
    }

    /// <summary>A moderator takes the handle back: the address is a random one again.</summary>
    public void TakeHandleBack(string slug, DateTime now) => MoveTo(slug, now, actorId: null);

    private void MoveTo(string slug, DateTime now, string? actorId)
    {
        var before = Slug;
        Slug = ValidSlug(slug);
        if (Slug != before)
            Record(WorkspaceActivity.WorkspaceSlugChanged, now, actorId, from: before, to: Slug);
        Touch(now);
    }

    /// <summary>Serializes invitation writes with each other and membership changes via Version.</summary>
    public void RecordInvitation(string action, DateTime now, string actorId, Invitation invitation)
    {
        if (invitation.WorkspaceId != Id)
            throw new InvalidOperationException("Invitation belongs to another workspace.");
        var actor = RequireManager(actorId);
        if (invitation.Role == WorkspaceRole.Owner && actor.Role != WorkspaceRole.Owner)
            throw DomainException.Forbidden("owner-only", "Only an Owner can manage another Owner's invitation.");
        Record(action, now, actorId, subject: invitation.Email, to: RoleName(invitation.Role));
        Touch(now);
    }

    /// <summary>Checks that <paramref name="actorId"/> may invite someone as <paramref name="role"/>.</summary>
    public void EnsureCanInvite(string actorId, WorkspaceRole role, MembershipCaps caps)
    {
        RequireTeam("Personal workspaces can't have other members.");
        var actor = RequireManager(actorId);
        if (role == WorkspaceRole.Owner && actor.Role != WorkspaceRole.Owner)
            throw DomainException.Forbidden("owner-only", "Only an Owner can invite another Owner.");
        if (caps.MaxMembers is { } maxMembers && MemberCount >= maxMembers)
            throw new WorkspaceLimitException(Id, "member-limit",
                $"This workspace has reached its limit of {maxMembers} members.");
        if (role.IsBillable() && caps.MaxSeats is { } maxSeats && BillableMemberCount >= maxSeats)
            throw new WorkspaceLimitException(Id, "seat-limit",
                $"All {maxSeats} seats are taken. Add a seat or invite this person as a Viewer.");
    }

    /// <summary>Adds an account (invitation acceptance). Pending invitations never count against the caps.</summary>
    public WorkspaceMember AddMember(Account account, WorkspaceRole role, MembershipCaps caps, DateTime now) =>
        Join(account, role, caps, now, WorkspaceActivity.MemberJoined);

    /// <summary>
    /// Adds <paramref name="account"/> as a Member because its verified email is on <paramref name="domain"/>, one of
    /// the Team's allowed email domains (the caller found it). Within the member and seat limits, like an invitation.
    /// </summary>
    public WorkspaceMember JoinByEmailDomain(Account account, string domain, MembershipCaps caps, DateTime now)
    {
        RequireTeam("Personal workspaces can't have other members.");
        if (!account.EmailVerified || EmailDomains.Of(account.Email) != domain)
            throw DomainException.Forbidden("email-not-verified",
                $"Joining by email domain needs a verified email address on {domain}.");
        return Join(account, WorkspaceRole.Member, caps, now, WorkspaceActivity.MemberJoinedByDomain, subject: domain);
    }

    /// <summary>
    /// Adds <paramref name="account"/> with the role of <paramref name="link"/>, one of this Team's invite links, and
    /// counts the use. The link must be usable and the account's email verified; the member and seat limits apply.
    /// </summary>
    public WorkspaceMember JoinByInviteLink(Account account, InviteLink link, MembershipCaps caps, DateTime now)
    {
        RequireTeam("Personal workspaces can't have other members.");
        if (link.WorkspaceId != Id)
            throw DomainException.NotFound("invite-link-not-found", "This invite link isn't valid.");
        link.EnsureUsable(now);
        if (!account.EmailVerified)
            throw DomainException.Forbidden("email-not-verified", "Verify your email address before you join a team.");
        var member = Join(account, link.Role, caps, now, WorkspaceActivity.MemberJoinedByLink);
        link.RecordUse(now);
        return member;
    }

    /// <summary>
    /// Creates an invite link (Owners and Admins of a Team). <paramref name="activeLinks"/> is how many of the Team's
    /// links are active now (the caller counts them).
    /// </summary>
    public InviteLink CreateInviteLink(
        string actorId, WorkspaceRole role, int lifetimeDays, int maxUses, int activeLinks, string tokenHash, DateTime now)
    {
        RequireTeam("Personal workspaces can't have other members.");
        RequireManager(actorId);
        if (activeLinks >= InviteLink.MaxActivePerWorkspace)
            throw DomainException.Conflict("invite-link-limit",
                $"A team can have {InviteLink.MaxActivePerWorkspace} active invite links. Revoke one first.");
        var link = InviteLink.Create(Id, role, lifetimeDays, maxUses, actorId, tokenHash, now);
        Record(WorkspaceActivity.InviteLinkCreated, now, actorId, to: RoleName(link.Role));
        Touch(now);
        return link;
    }

    /// <summary>
    /// Gives one of this Team's invite links a new address, expiry and use count (Owners and Admins).
    /// <paramref name="activeLinks"/> counts the Team's other active links.
    /// </summary>
    public void RenewInviteLink(
        string actorId, InviteLink link, int lifetimeDays, int maxUses, int activeLinks, string tokenHash, DateTime now)
    {
        RequireTeam("Personal workspaces can't have other members.");
        RequireManager(actorId);
        RequireOwnLink(link);
        if (link.StatusAt(now) != InviteLinkStatus.Active && activeLinks >= InviteLink.MaxActivePerWorkspace)
            throw DomainException.Conflict("invite-link-limit",
                $"A team can have {InviteLink.MaxActivePerWorkspace} active invite links. Revoke one first.");
        link.Renew(tokenHash, lifetimeDays, maxUses, now);
        Record(WorkspaceActivity.InviteLinkRenewed, now, actorId, to: RoleName(link.Role));
        Touch(now);
    }

    /// <summary>Revokes one of this Team's invite links for good (Owners and Admins).</summary>
    public void RevokeInviteLink(string actorId, InviteLink link, DateTime now)
    {
        RequireTeam("Personal workspaces can't have other members.");
        RequireManager(actorId);
        RequireOwnLink(link);
        link.Revoke(now);
        Record(WorkspaceActivity.InviteLinkRevoked, now, actorId, to: RoleName(link.Role));
        Touch(now);
    }

    /// <summary>
    /// Allows people with a verified email on <paramref name="domain"/> to join as Members. Owners only, and only for a
    /// domain their own verified email is on; public email providers are refused. <paramref name="allowedDomains"/> are
    /// the domains the Team allows already.
    /// </summary>
    public AllowedEmailDomain AllowEmailDomain(Account actor, string domain, IReadOnlyCollection<string> allowedDomains, DateTime now)
    {
        RequireTeam("Personal workspaces can't have other members.");
        RequireOwner(actor.Id, "Only an Owner can change the allowed email domains.");
        var normalized = EmailDomains.Normalize(domain)
            ?? throw DomainException.Invalid("invalid-domain", "Enter a domain name, like example.com.");
        if (EmailDomains.IsPublicProvider(normalized))
            throw DomainException.Invalid("public-email-domain",
                $"{normalized} is a public email provider: anyone can get an address there.");
        if (!actor.EmailVerified || EmailDomains.Of(actor.Email) != normalized)
            throw DomainException.Forbidden("domain-not-verified",
                $"You can allow {normalized} only while your own verified email address is on it.");
        if (allowedDomains.Contains(normalized))
            throw DomainException.Conflict("email-domain-exists", $"The team already allows {normalized}.");
        if (allowedDomains.Count >= AllowedEmailDomain.MaxPerWorkspace)
            throw DomainException.Conflict("email-domain-limit",
                $"A team can allow {AllowedEmailDomain.MaxPerWorkspace} email domains.");
        Record(WorkspaceActivity.EmailDomainAdded, now, actor.Id, subject: normalized);
        Touch(now);
        return new AllowedEmailDomain(Id, normalized, actor.Id, now);
    }

    /// <summary>
    /// Stops allowing an email domain (Owners only); null when the Team doesn't allow it. The caller deletes it; members
    /// who joined by it stay.
    /// </summary>
    public void DisallowEmailDomain(string actorId, AllowedEmailDomain? domain, DateTime now)
    {
        RequireTeam("Personal workspaces can't have other members.");
        RequireOwner(actorId, "Only an Owner can change the allowed email domains.");
        if (domain is null || domain.WorkspaceId != Id)
            throw DomainException.NotFound("email-domain-not-found", "This team doesn't allow that domain.");
        Record(WorkspaceActivity.EmailDomainRemoved, now, actorId, subject: domain.Domain);
        Touch(now);
    }

    private WorkspaceMember Join(
        Account account, WorkspaceRole role, MembershipCaps caps, DateTime now, string action, string? subject = null)
    {
        RequireTeam("Personal workspaces can't have other members.");
        if (FindMember(account.Id) is not null)
            throw DomainException.Conflict("already-member", "You're already a member of this workspace.");
        if (caps.MaxMembers is { } maxMembers && MemberCount >= maxMembers)
            throw new WorkspaceLimitException(Id, "member-limit",
                $"This workspace is full: it has reached its limit of {maxMembers} members.");
        if (role.IsBillable() && caps.MaxSeats is { } maxSeats && BillableMemberCount >= maxSeats)
            throw new WorkspaceLimitException(Id, "seat-limit",
                $"This workspace is full: all {maxSeats} seats are taken.");

        var member = new WorkspaceMember(Id, account.Id, role, now);
        _members.Add(member);
        Record(action, now, account.Id, targetAccountId: account.Id, subject: subject, to: RoleName(role));
        Touch(now);
        return member;
    }

    public void ChangeRole(string actorId, string targetAccountId, WorkspaceRole role, MembershipCaps caps, DateTime now)
    {
        RequireTeam("The Owner of a Personal workspace can't change roles.");
        var actor = RequireManager(actorId);
        var target = FindMember(targetAccountId)
            ?? throw DomainException.NotFound("member-not-found", "Member not found.");

        if (target.Role == role)
            return;
        if (actor.Role == WorkspaceRole.Admin && (target.Role == WorkspaceRole.Owner || role == WorkspaceRole.Owner))
            throw DomainException.Forbidden("owner-only", "Only an Owner can change an Owner or make someone an Owner.");
        if (target.Role == WorkspaceRole.Owner && OwnerCount == 1)
            throw DomainException.Conflict("last-owner",
                "A workspace needs at least one Owner. Make someone else an Owner first.");
        if (!target.Role.IsBillable() && role.IsBillable() &&
            caps.MaxSeats is { } maxSeats && BillableMemberCount >= maxSeats)
            throw new WorkspaceLimitException(Id, "seat-limit", $"All {maxSeats} seats are taken.");

        var before = target.Role;
        target.ChangeRole(role);
        Record(WorkspaceActivity.MemberRoleChanged, now, actorId, targetAccountId: targetAccountId,
            from: RoleName(before), to: RoleName(role));
        Touch(now);
    }

    public void RemoveMember(string actorId, string targetAccountId, DateTime now)
    {
        if (actorId == targetAccountId)
        {
            Leave(actorId, now);
            return;
        }

        RequireTeam("A Personal workspace has exactly one member.");
        var actor = RequireManager(actorId);
        var target = FindMember(targetAccountId)
            ?? throw DomainException.NotFound("member-not-found", "Member not found.");
        if (target.Role == WorkspaceRole.Owner && actor.Role != WorkspaceRole.Owner)
            throw DomainException.Forbidden("owner-only", "Only an Owner can remove an Owner.");
        if (target.Role == WorkspaceRole.Owner && OwnerCount == 1)
            throw DomainException.Conflict("last-owner", "A workspace needs at least one Owner.");

        _members.Remove(target);
        Record(WorkspaceActivity.MemberRemoved, now, actorId, targetAccountId: targetAccountId, from: RoleName(target.Role));
        Touch(now);
    }

    public void Leave(string accountId, DateTime now)
    {
        RequireTeam("You can't leave your Personal workspace.");
        var member = RequireMember(accountId);
        if (member.Role == WorkspaceRole.Owner && OwnerCount == 1)
            throw DomainException.Conflict("last-owner",
                "You're the only Owner. Transfer ownership or make someone else an Owner before you leave.");

        _members.Remove(member);
        Record(WorkspaceActivity.MemberLeft, now, accountId, targetAccountId: accountId, from: RoleName(member.Role));
        Touch(now);
    }

    /// <summary>Makes <paramref name="targetAccountId"/> an Owner and the acting Owner an Admin.</summary>
    public void TransferOwnership(string actorId, string targetAccountId, MembershipCaps caps, DateTime now)
    {
        RequireTeam("A Personal workspace can't be transferred.");
        var actor = RequireMember(actorId);
        if (actor.Role != WorkspaceRole.Owner)
            throw DomainException.Forbidden("owner-only", "Only an Owner can transfer ownership.");
        if (actorId == targetAccountId)
            throw DomainException.Invalid("invalid-target", "Choose another member to transfer ownership to.");
        var target = FindMember(targetAccountId)
            ?? throw DomainException.NotFound("member-not-found", "Member not found.");
        if (!target.Role.IsBillable() && caps.MaxSeats is { } maxSeats && BillableMemberCount >= maxSeats)
            throw new WorkspaceLimitException(Id, "seat-limit", $"All {maxSeats} seats are taken.");

        var before = target.Role;
        target.ChangeRole(WorkspaceRole.Owner);
        actor.ChangeRole(WorkspaceRole.Admin);
        Record(WorkspaceActivity.OwnershipTransferred, now, actorId, targetAccountId: targetAccountId,
            from: RoleName(before), to: RoleName(WorkspaceRole.Owner));
        Touch(now);
    }

    /// <summary>Checks that <paramref name="actorId"/> may delete this workspace: a Team, and an Owner of it.</summary>
    public void EnsureCanDelete(string actorId)
    {
        RequireTeam("Personal workspaces can't be deleted.");
        if (RequireMember(actorId).Role != WorkspaceRole.Owner)
            throw DomainException.Forbidden("owner-only", "Only an Owner can delete a workspace.");
    }

    /// <summary>Soft-deletes a Team. Owners only; Personal workspaces can't be deleted.</summary>
    public void Delete(string actorId, DateTime now)
    {
        EnsureCanDelete(actorId);
        DeletedAt = now;
        _agents.Clear();
        Touch(now);
    }

    /// <summary>
    /// What deleting the account <paramref name="accountId"/> (a member) does to this workspace: a Personal workspace,
    /// or a Team where it is the only person (agents don't count), is deleted with it; from any other Team it leaves,
    /// unless it is the Team's only Owner, which blocks the deletion until it transfers ownership or deletes the Team.
    /// </summary>
    public AccountDeletionEffect EffectOfDeletingAccount(string accountId)
    {
        var member = RequireMember(accountId);
        if (IsPersonal || _members.Count == 1)
            return AccountDeletionEffect.Delete;
        return member.Role == WorkspaceRole.Owner && OwnerCount == 1
            ? AccountDeletionEffect.SoleOwner
            : AccountDeletionEffect.Leave;
    }

    /// <summary>
    /// Deletes this workspace together with the account of its only person (<see cref="AccountDeletionEffect.Delete"/>):
    /// a Personal workspace too, which is otherwise never deleted. Its agents go with it, as with a Team's deletion.
    /// </summary>
    public void DeleteWithAccount(string accountId, DateTime now)
    {
        if (EffectOfDeletingAccount(accountId) != AccountDeletionEffect.Delete)
            throw DomainException.Conflict("workspace-has-members",
                "This workspace has other members, so it isn't deleted with your account.");
        // Of the person's own handle nothing readable may stay.
        if (IsPersonal)
            Slug = $"deleted-{Id[(Ids.Workspace.Length + 1)..]}";
        DeletedAt = now;
        _agents.Clear();
        Touch(now);
    }

    public WorkspaceAgent? FindAgent(string product, string agentId) =>
        _agents.FirstOrDefault(a => a.Id == agentId && a.Product == product);

    public WorkspaceAgent? FindAgentByRef(string product, string agentRef) =>
        _agents.FirstOrDefault(a => a.Product == product && a.AgentRef == agentRef);

    /// <summary>
    /// Checks that the person <paramref name="actorAccountId"/> may manage this Team's agents: a current Owner or
    /// Admin. Null means the subject has no account. The codes are the workspace service API's, which products
    /// branch on: <c>team-only</c>, <c>not-a-member</c>, <c>role-not-allowed</c>.
    /// </summary>
    public void EnsureCanManageAgents(string? actorAccountId)
    {
        if (IsPersonal)
            throw DomainException.Conflict("team-only", "Agents belong to Teams; a Personal workspace can't have any.");
        var actor = actorAccountId is null ? null : FindMember(actorAccountId);
        if (actor is null)
            throw DomainException.Forbidden("not-a-member", "The acting person isn't a member of this workspace.");
        if (!actor.Role.CanManageMembers())
            throw DomainException.Forbidden("role-not-allowed", "Only Owners and Admins manage agents.");
    }

    /// <summary>
    /// Adds a product's agent as a Member or Viewer, counted like a person: against the members limit, and as a
    /// Member against the seats. The caller checks the product's entitlement and answers an existing
    /// <paramref name="agentRef"/> itself; the unique index is the final arbiter.
    /// </summary>
    public WorkspaceAgent AddAgent(
        string actorAccountId, string product, string agentRef, string name, WorkspaceRole role, string createdBySub,
        MembershipCaps caps, DateTime now, string? actorProduct = null)
    {
        EnsureCanManageAgents(actorAccountId);
        role = WorkspaceAgent.ValidRole(role);
        if (FindAgentByRef(product, agentRef) is not null)
            throw DomainException.Conflict("agent-exists", "This agent is already in the workspace.");
        if (caps.MaxMembers is { } maxMembers && MemberCount >= maxMembers)
            throw new WorkspaceLimitException(Id, "member-limit",
                $"This workspace has reached its limit of {maxMembers} members.");
        if (role.IsBillable() && caps.MaxSeats is { } maxSeats && BillableMemberCount >= maxSeats)
            throw new WorkspaceLimitException(Id, "seat-limit",
                $"All {maxSeats} seats are taken. Add a seat or add the agent as a Viewer.");

        var agent = new WorkspaceAgent(Id, product, agentRef, name, role, createdBySub, now);
        _agents.Add(agent);
        Record(WorkspaceActivity.AgentAdded, now, actorAccountId, actorProduct, subject: agent.Name, product: agent.Product,
            to: RoleName(agent.Role));
        Touch(now);
        return agent;
    }

    /// <summary>Renames an agent or changes its role. Raising a Viewer agent to Member needs a free seat.</summary>
    public WorkspaceAgent ChangeAgent(
        string actorAccountId, string product, string agentId, WorkspaceRole? role, string? name, MembershipCaps caps,
        DateTime now, string? actorProduct = null)
    {
        EnsureCanManageAgents(actorAccountId);
        var agent = FindAgent(product, agentId)
            ?? throw DomainException.NotFound("agent-not-found", "Agent not found.");
        var changed = false;
        if (name is not null && ShownName.Valid(name, WorkspaceAgent.NameMaxLength) != agent.Name)
        {
            var before = agent.Name;
            agent.Rename(name);
            Record(WorkspaceActivity.AgentRenamed, now, actorAccountId, actorProduct, subject: agent.Name, product: agent.Product,
                from: before, to: agent.Name);
            changed = true;
        }
        if (role is { } newRole && WorkspaceAgent.ValidRole(newRole) != agent.Role)
        {
            if (!agent.Role.IsBillable() && newRole.IsBillable() &&
                caps.MaxSeats is { } maxSeats && BillableMemberCount >= maxSeats)
                throw new WorkspaceLimitException(Id, "seat-limit", $"All {maxSeats} seats are taken.");
            var before = agent.Role;
            agent.ChangeRole(newRole);
            Record(WorkspaceActivity.AgentRoleChanged, now, actorAccountId, actorProduct, subject: agent.Name, product: agent.Product,
                from: RoleName(before), to: RoleName(agent.Role));
            changed = true;
        }
        if (changed)
            Touch(now);
        return agent;
    }

    /// <summary>Gives an agent this handle, or takes it away. The caller checks that it is free.</summary>
    public void ChangeAgentHandle(WorkspaceAgent agent, string? handle, DateTime now)
    {
        agent.ChangeHandle(handle);
        Touch(now);
    }

    /// <summary>
    /// Removes a product's agent. False when it is already gone. The caller decides who may; the actor is the person
    /// who removed it and, through the workspace service API, the product (which may act on its own).
    /// </summary>
    public bool RemoveAgent(string product, string agentId, DateTime now, string? actorAccountId, string? actorProduct = null)
    {
        if (FindAgent(product, agentId) is not { } agent)
            return false;
        _agents.Remove(agent);
        Record(WorkspaceActivity.AgentRemoved, now, actorAccountId, actorProduct, subject: agent.Name, product: agent.Product,
            from: RoleName(agent.Role));
        Touch(now);
        return true;
    }

    private int OwnerCount => _members.Count(m => m.Role == WorkspaceRole.Owner);

    /// <summary>
    /// Records an activity entry for a change made outside the aggregate (invitations, billing), saved with this
    /// workspace. The caller has checked that the actor may make it.
    /// </summary>
    public void Record(
        string action, DateTime now, string? actorAccountId, string? actorProduct = null, string? targetAccountId = null,
        string? subject = null, string? from = null, string? to = null, string? product = null) =>
        _activity.Add(WorkspaceActivity.Create(Id, action, now, actorAccountId, actorProduct, targetAccountId, subject, from, to, product));

    /// <summary>A role as the API writes it: <c>owner</c>, <c>admin</c>, <c>member</c>, <c>viewer</c>.</summary>
    public static string RoleName(WorkspaceRole role) => role.ToString().ToLowerInvariant();

    /// <summary>The member, who must be an Owner or Admin (403 <c>insufficient-role</c>).</summary>
    public WorkspaceMember RequireManager(string actorId)
    {
        var actor = RequireMember(actorId);
        if (!actor.Role.CanManageMembers())
            throw DomainException.Forbidden("insufficient-role", "Only Owners and Admins can do this.");
        return actor;
    }

    private void RequireOwner(string actorId, string message)
    {
        if (RequireMember(actorId).Role != WorkspaceRole.Owner)
            throw DomainException.Forbidden("owner-only", message);
    }

    private void RequireOwnLink(InviteLink link)
    {
        if (link.WorkspaceId != Id)
            throw DomainException.NotFound("invite-link-not-found", "Invite link not found.");
    }

    private void RequireTeam(string message)
    {
        if (IsPersonal)
            throw DomainException.Conflict("personal-workspace", message);
    }

    private void Touch(DateTime now)
    {
        UpdatedAt = now;
        Version++;
    }

    private static string ValidSlug(string slug)
    {
        if (!Slugs.IsValid(slug))
            throw DomainException.Invalid("invalid-handle", Slugs.Rules);
        return slug;
    }
}
