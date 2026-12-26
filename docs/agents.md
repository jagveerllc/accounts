# Agents in Teams

An app can add its agents to a Team, next to the people. Caxadia is the only app that does so today. The calls are in the
[workspace service API](api.md#workspace-service-api-v1workspaces-v1accounts).

An agent is a product's principal in a Team, not a person: `WorkspaceAgent` (`agt_…`, workspace, product,
`agentRef`, name, role, who created it, when). The product supplies a stable `agentRef` within the Team so that a retry
does not create a second paid Member seat. Viewer agents are free. An agent has no Keycloak user, no email and no `Account`, so it never signs in here, never owns a
Personal workspace and never controls billing. The control plane never creates a stand-in human account for one.

- **Roles.** Member or Viewer only, Teams only (a Personal workspace is `409 team-only`).
- **Seats and members.** A Member agent takes a seat like a person; a Viewer agent doesn't. Every agent counts
  against the members limit. Agents are part of the `Workspace` aggregate, always loaded with it, so every existing
  checkpoint counts them: invitations, acceptance, role changes, ownership transfer, checkout and plan changes
  (`seats-below-members`), and the billing worker raising seats to the billable members at renewal. The account
  center's entitlements (`members`, `seats`) count them, and `GET /api/workspaces/{ref}/agents` lists them.
- **Who.** Agents are created only by the product, on behalf of a person (`actorSub`) who must be a current Owner or
  Admin. They are changed and removed by the product the same way, or by an Owner or Admin in the account center
  (below). A product may also remove its own agents on its own authority (no `actorSub`), for reconciliation and its
  own lifecycle.
- **The feature gate.** Creating an agent or raising one to Member needs the product's current entitlements to
  include `agent_members`. Lowering to Viewer, renaming and removing never do, so a downgraded Team can clean up.
- **Concurrency.** Every agent write checks and changes the counts under the workspace's concurrency token
  (`Workspace.Version`) and retries from fresh state, so concurrent creates can't exceed the seats or the members
  limit, and concurrent creates of one `agentRef` make one agent. PostgreSQL tests race them
  (`PostgresAgentTests`), including a person accepting an invitation against agents for the last seat.
- **Ownership stays human.** Agents are never Owners or Admins, so the "at least one Owner" rules are about people
  only, whatever agents do concurrently.
- **Lifecycle.** Deleting a Team removes its agents, and the profiles of those it removed before. Ending a plan doesn't: the agents stay until the product or the
  Team removes them, and the product stops accepting them (Caxadia refuses an agent credential without
  `agent_members`).
- **Claims.** Agents are in nobody's `workspaces` claim, and agent changes raise only `Workspace.Version`, never the
  claim revision `v`, and queue no claim sync.
- **Scope.** Agents are product-scoped: a product sees and changes only its own, while seats and members count all.

## In the account center

A Team's members page lists its agents after the people: a square mark and an "Agent" badge instead of initials,
the product's name, the role, who added it and when. "Who" is the person's name, or their email, while they are
still a member of the Team, and "a former member" after they leave, as the Team no longer shows them. Every member
sees the list; there is no "add agent" button, because agents are added from the product (the page says so when a
Team has none).

- **Roles and removal.** Owners and Admins make an agent a Member or a Viewer and remove it
  (`PATCH`/`DELETE /api/workspaces/{ref}/agents/{agentId}`, [api.md](api.md#account-center-api)), with the same
  domain rules and retries as the product's own calls, so an account-center raise and a product's create can't both
  take the last seat (`PostgresAgentTests`). Raising needs `agent_members` and a free seat; lowering to Viewer,
  renaming (API only) and removing always work, also after a downgrade. The account center can change any product's
  agent; the feature gate is the agent's own product's.
- **What removal does.** The agent is gone from the Team at once and its seat is free. Caxadia learns it when it next
  asks for the Team's state (at most every ten minutes), then removes the agent and revokes
  its credentials, so the removal dialog says "within a few minutes", never "immediately". A role change reaches
  Caxadia the same way. What the agent published stays, under its handle and profile (saas-design.md 12.19). It can't come
  back: whoever adds an agent with its name again adds a new one, with a handle of its own.
- **Seats.** The members page shows the limits with what agents take of them, for example "4 of 10 members
  (2 agents) · 5 of 6 seats in use (2 agents)": every agent counts as a member, only Member agents hold seats. The
  overview's seat line has the same split. When an invitation is refused at the seat or members limit, the page adds
  how many of the places agents hold and how to free one.
- **Activity and email.** Owners and Admins can review member changes and agent additions, renames, role
  changes and removals in the [workspace activity log](api.md#activity) at `GET /api/workspaces/{workspace}/activity`.
  The account center queues email for some changes to human membership, including ownership transfers and
  removals. Agent changes appear in the log without triggering these emails.
