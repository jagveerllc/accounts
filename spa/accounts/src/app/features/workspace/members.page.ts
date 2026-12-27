import {
  Component,
  ElementRef,
  Injector,
  afterNextRender,
  computed,
  inject,
  signal,
  viewChild,
} from '@angular/core';
import { rxResource } from '@angular/core/rxjs-interop';
import { RouterLink } from '@angular/router';
import {
  ConfirmDialogComponent,
  initial,
  LoadErrorComponent,
  ToastService,
} from '@jagveerllc/platform/ui';
import { Observable, firstValueFrom, forkJoin, of } from 'rxjs';
import { Confirmation } from '@/core/confirmation';
import { type DateValue, formatDate } from '@jagveerllc/platform/i18n';
import { AccountsApi } from '@/core/services/accounts-api';
import {
  AGENT_ROLES,
  Agent,
  AgentRole,
  CreatedInvitation,
  Entitlements,
  Invitation,
  Member,
  ROLE_LABELS,
  ROLES,
  WorkspaceRole,
} from '@/core/services/api.types';
import { WorkspaceStore } from '@/core/services/workspace.store';
import { IconComponent } from '@/shared/icon';
import { LoadingComponent } from '@/shared/loading';
import { SignInAgain } from '@/shared/sign-in-again';
import { CurrentWorkspace } from './current-workspace';
import { InvitationsSection } from './invitations.section';
import { InviteLinksSection } from './invite-links.section';
import { InviteSection } from './invite.section';

/**
 * Members, their roles, and invitations (12.4: Owners and Admins manage; Admins can't touch Owners). A Team's members
 * include the products' agents: only a product adds them, and Owners and Admins make them Members or Viewers or
 * remove them here. Agents count like people, against the members limit and (as Members) the seats.
 */
@Component({
  selector: 'app-members-page',
  imports: [
    ConfirmDialogComponent,
    IconComponent,
    InvitationsSection,
    InviteLinksSection,
    InviteSection,
    LoadErrorComponent,
    LoadingComponent,
    RouterLink,
    SignInAgain,
  ],
  template: `
    @if (people.error()) {
      <app-load-error message="We couldn’t load the members." (retry)="people.reload()" />
    } @else if (!people.hasValue()) {
      <app-loading />
    } @else if (current.workspace(); as w) {
      @let p = people.value();
      @if (w.kind === 'personal') {
        <div class="notice notice-info mb-6">
          <svg appIcon="info" />
          <p>
            A Personal workspace has exactly one member: you. To work with others,
            <a routerLink="/teams/new" class="link">create a team</a>.
          </p>
        </div>
      }
      @if (w.permissions.canManageMembers) {
        <app-invite-section
          [workspace]="w"
          [agents]="p.agents"
          [created]="lastInvitation()"
          (invited)="invited($event)"
        />
      }

      <section aria-labelledby="members-title">
        <div class="section-header">
          <!-- Focused after a removal, since the row whose Remove button opened the dialog is gone. -->
          <h2 #heading id="members-title" class="section-title outline-none" tabindex="-1">
            Members
            <span class="ml-1 font-sans text-sm font-normal text-fg-3">{{
              p.members.length + p.agents.length
            }}</span>
          </h2>
          @if (placesSummary(); as summary) {
            <p class="text-sm text-fg-2 tabular-nums" data-testid="seats">{{ summary }}</p>
          }
        </div>
        <ul class="card-flush">
          @for (m of p.members; track m.accountId) {
            <li class="list-row flex-wrap gap-y-3 max-sm:px-3" [attr.data-member]="m.email">
              <div class="flex min-w-0 flex-1 basis-60 items-center gap-3">
                <span class="avatar">{{ initial(m.name) }}</span>
                <div class="min-w-0">
                  <p class="flex items-center gap-2 text-sm font-medium text-fg">
                    <span class="truncate">{{ m.name }}</span>
                    @if (m.isYou) {
                      <span class="badge">You</span>
                    }
                  </p>
                  <p class="text-xs wrap-anywhere text-fg-3">
                    <span class="block sm:inline" [id]="'member-email-' + m.accountId">{{
                      m.email
                    }}</span>
                    <span class="hidden sm:inline"> · </span>Joined {{ date(m.joinedAt) }}
                    @if (m.lastActiveAt) {
                      <span
                        data-testid="last-active"
                        class="max-[24rem]:block"
                        [title]="dateTime(m.lastActiveAt)"
                      >
                        <span class="max-[24rem]:hidden">·</span> {{ activeLabel(m.lastActiveAt) }}
                      </span>
                    }
                  </p>
                </div>
              </div>
              <div class="ml-auto flex max-w-full flex-wrap items-center justify-end gap-2">
                @if (!m.billable) {
                  <span class="text-xs whitespace-nowrap text-fg-3">No seat</span>
                }
                @if (canManage(m)) {
                  <select
                    #role
                    class="select h-8 w-28 sm:w-32"
                    (change)="changeRole(m, role)"
                    [attr.aria-label]="'Role of ' + m.name"
                    [attr.aria-describedby]="'member-email-' + m.accountId"
                  >
                    @for (option of assignableRoles(); track option) {
                      <option [value]="option" [selected]="option === m.role">
                        {{ roleLabels[option] }}
                      </option>
                    }
                  </select>
                  <button
                    type="button"
                    class="btn btn-sm btn-ghost"
                    (click)="removing.ask(m)"
                    [attr.aria-label]="'Remove ' + m.name"
                    [attr.aria-describedby]="'member-email-' + m.accountId"
                  >
                    Remove
                  </button>
                } @else {
                  <span class="badge" [class.badge-accent]="m.role === 'owner'">{{
                    roleLabels[m.role]
                  }}</span>
                }
              </div>
            </li>
          }
          @for (a of p.agents; track a.id) {
            <li class="list-row flex-wrap gap-y-3" [attr.data-agent]="a.id">
              <div class="flex min-w-0 flex-1 basis-60 items-center gap-3">
                <span class="agent-avatar" aria-hidden="true">
                  <svg appIcon="agent" />
                </span>
                <div class="min-w-0">
                  <p class="flex items-center gap-2 text-sm font-medium text-fg">
                    @if (w.permissions.canManageMembers) {
                      <a [routerLink]="['/profiles', a.id]" class="link truncate">{{ a.name }}</a>
                    } @else {
                      <span class="truncate">{{ a.name }}</span>
                    }
                    <span class="badge">Agent</span>
                  </p>
                  <p class="truncate text-xs text-fg-3">
                    {{ a.productName }} · added by {{ creatorOf(a) }} on {{ date(a.createdAt) }}
                  </p>
                </div>
              </div>
              <div class="ml-auto flex items-center gap-2">
                @if (!a.billable) {
                  <span class="text-xs text-fg-3">No seat</span>
                }
                @if (w.permissions.canManageMembers) {
                  <select
                    #role
                    class="select h-8 w-32"
                    (change)="changeAgentRole(a, role)"
                    [attr.aria-label]="'Role of ' + a.name"
                  >
                    @for (option of agentRoles; track option) {
                      <option [value]="option" [selected]="option === a.role">
                        {{ roleLabels[option] }}
                      </option>
                    }
                  </select>
                  <button
                    type="button"
                    class="btn btn-sm btn-ghost"
                    (click)="removingAgent.ask(a)"
                    [attr.aria-label]="'Remove ' + a.name"
                  >
                    Remove
                  </button>
                } @else {
                  <span class="badge">{{ roleLabels[a.role] }}</span>
                }
              </div>
            </li>
          }
        </ul>
        @if (current.isTeam()) {
          <p class="hint" data-testid="agents-note">
            @if (p.agents.length === 0) {
              No agents yet. Set them up in the app they use.
            }
            Each person or agent uses one seat unless their role is Viewer.
          </p>
        }
      </section>

      @if (w.permissions.canManageMembers) {
        <app-invitations-section
          [workspace]="w"
          [invitations]="p.invitations"
          [members]="p.members"
          (resent)="invited($event)"
          (revoked)="revoked($event)"
        />
        @if (w.kind === 'team') {
          <app-invite-links [workspace]="w" />
        }
      }

      @if (removing.target(); as m) {
        <app-confirm-dialog
          class="wrap-anywhere"
          [title]="'Remove ' + m.name + '?'"
          [message]="
            m.email +
            ' loses access to ' +
            current.label() +
            ' in every product. You can invite them again later.'
          "
          confirmLabel="Remove"
          [busy]="removing.busy()"
          [error]="removing.error()"
          (confirmed)="remove()"
          (cancelled)="removing.cancel()"
        />
      }
      @if (removingAgent.target(); as a) {
        <app-confirm-dialog
          class="wrap-anywhere"
          [title]="'Remove ' + a.name + '?'"
          [message]="agentRemovalMessage(a, current.label())"
          confirmLabel="Remove agent"
          [busy]="removingAgent.busy()"
          [error]="removingAgent.error()"
          (confirmed)="removeAgent()"
          (cancelled)="removingAgent.cancel()"
        />
      }
      <app-sign-in-again />
    }
  `,
})
export class MembersPage {
  private readonly api = inject(AccountsApi);
  private readonly store = inject(WorkspaceStore);
  private readonly toast = inject(ToastService);
  private readonly injector = inject(Injector);
  private readonly heading = viewChild<ElementRef<HTMLElement>>('heading');
  private readonly signInAgain = viewChild(SignInAgain);
  readonly current = inject(CurrentWorkspace);
  private readonly id = this.current.id()!;

  readonly people = rxResource({
    stream: () => {
      const { kind, permissions } = this.current.workspace()!;
      const team = kind === 'team';
      return forkJoin({
        members: this.api.members(this.id),
        agents: team ? this.api.agents(this.id) : of<Agent[]>([]),
        invitations: permissions.canManageMembers
          ? this.api.invitations(this.id, true)
          : of<Invitation[]>([]),
        /** Members and seats in use with their limits; they count agents as the API does. */
        entitlements: team ? this.api.entitlements(this.id) : of<Entitlements | null>(null),
      });
    },
  });
  readonly lastInvitation = signal<CreatedInvitation | null>(null);
  readonly removing = new Confirmation<Member>();
  readonly removingAgent = new Confirmation<Agent>();

  private readonly isOwner = computed(() => this.current.workspace()?.role === 'owner');
  /** Owners assign any role; Admins assign roles below Owner. */
  readonly assignableRoles = computed(() =>
    this.isOwner() ? ROLES : ROLES.filter((r) => r !== 'owner')
  );

  /** "7 of 10 members (3 agents) · 5 of 6 seats in use (2 agents)": only the limits a Team has. */
  readonly placesSummary = computed(() => {
    if (!this.people.hasValue()) return null;
    const { agents, entitlements } = this.people.value();
    if (!entitlements) return null;
    const { members, seats } = entitlements;
    const seated = agents.filter((agent) => agent.billable).length;
    return [
      members.limit === null
        ? null
        : `${members.count} of ${members.limit} members${agentsPart(agents.length)}`,
      seats.limit === null
        ? null
        : `${seats.count} of ${seats.limit} seats in use${agentsPart(seated)}`,
    ]
      .filter((part) => part !== null)
      .join(' · ');
  });

  readonly roleLabels = ROLE_LABELS;
  readonly agentRoles = AGENT_ROLES;
  readonly initial = initial;
  readonly date = formatDate;
  readonly dateTime = (value: DateValue) => formatDate(value, 'monthDayTime');
  readonly activeLabel = activeLabel;

  /** Whether this person may change the member's role or remove them. */
  canManage(m: Member): boolean {
    const w = this.current.workspace();
    return !!w?.permissions.canManageMembers && !m.isYou && (this.isOwner() || m.role !== 'owner');
  }

  invited(created: CreatedInvitation): void {
    this.lastInvitation.set(created);
    this.people.reload();
  }

  revoked(invitation: Invitation): void {
    if (this.lastInvitation()?.invitation.id === invitation.id) this.lastInvitation.set(null);
    this.people.reload();
  }

  changeRole(m: Member, select: HTMLSelectElement): Promise<void> {
    const role = select.value as WorkspaceRole;
    return this.assign(m, select, this.api.changeRole(this.id, m.accountId, role));
  }

  /** Makes an agent a Member or a Viewer: refused without a seat for it, or without agents in the plan. */
  changeAgentRole(a: Agent, select: HTMLSelectElement): Promise<void> {
    const role = select.value as AgentRole;
    return this.assign(a, select, this.api.changeAgentRole(this.id, a.id, role));
  }

  private async assign(
    who: Member | Agent,
    select: HTMLSelectElement,
    request: Observable<Member | Agent>
  ): Promise<void> {
    try {
      const { role } = await firstValueFrom(request);
      this.toast.success(`${who.name} is now ${ROLE_LABELS[role]}.`);
    } catch (error) {
      // The error interceptor says why. The select goes back to the saved role.
      this.signInAgain()?.after(error);
      select.value = who.role;
    }
    this.people.reload();
  }

  async remove(): Promise<void> {
    const done = await this.removing.confirm(async (m) => {
      await firstValueFrom(this.api.removeMember(this.id, m.accountId));
      this.toast.success(`${m.name} was removed.`);
      void this.store.refresh();
    });
    if (done) this.reloadAfterRemoval();
  }

  async removeAgent(): Promise<void> {
    const done = await this.removingAgent.confirm(async (a) => {
      await firstValueFrom(this.api.removeAgent(this.id, a.id));
      this.toast.success(`${a.name} was removed.`);
    });
    if (done) this.reloadAfterRemoval();
  }

  /** The row with the button that opened the dialog goes away, so focus moves to the list's heading. */
  private reloadAfterRemoval(): void {
    this.people.reload();
    afterNextRender(() => this.heading()?.nativeElement.focus(), { injector: this.injector });
  }

  /**
   * The product pulls the Team's state every few minutes, so the agent's access ends within minutes, not at once.
   * Agents are added from their product, never here.
   */
  agentRemovalMessage(a: Agent, team: string): string {
    const seat = a.billable ? ' and frees its seat' : '';
    return (
      `${a.name} leaves ${team}${seat}. ${a.productName} stops the agent's access within a few minutes. ` +
      `What it published stays.`
    );
  }

  /** The person who added the agent while they're still a member, else "a former member". */
  creatorOf(a: Agent): string {
    return a.createdByName || a.createdByEmail || 'a former member';
  }
}

/** " (2 agents)", or nothing without any. */
function agentsPart(count: number): string {
  return count === 0 ? '' : ` (${count} ${count === 1 ? 'agent' : 'agents'})`;
}

/** "active today", "active yesterday", "active 3 days ago", then "last active Oct 1, 2026". */
export function activeLabel(value: string, now: number = Date.now()): string {
  const days = Math.floor((now - new Date(value).getTime()) / 86_400_000);
  if (days < 1) {
    return 'active today';
  }
  if (days < 2) {
    return 'active yesterday';
  }
  if (days < 30) {
    return `active ${days} days ago`;
  }
  return `last active ${formatDate(value)}`;
}
