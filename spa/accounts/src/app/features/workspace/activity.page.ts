import { Component, inject } from '@angular/core';
import { RouterLink } from '@angular/router';
import { type DateValue, formatDate } from '@jagveerllc/platform/i18n';
import { LoadMore, pagedList } from '@jagveerllc/platform/lists';
import { LoadErrorComponent } from '@jagveerllc/platform/ui';
import { firstValueFrom } from 'rxjs';
import { APP_CONFIG } from '@/core/config/app-config';
import { ProductInfo } from '@/core/config/app-config';
import { AccountsApi } from '@/core/services/accounts-api';
import {
  ActivityEntry,
  ActivityPerson,
  ROLE_LABELS,
  WorkspaceRole,
} from '@/core/services/api.types';
import { CurrentWorkspace } from './current-workspace';
import { LoadingComponent } from '@/shared/loading';

/** `/w/:workspace/settings/activity`: a Team's activity log, newest first, for its Owners and Admins (linked from Settings). */
@Component({
  selector: 'app-activity-page',
  imports: [LoadErrorComponent, LoadMore, LoadingComponent, RouterLink],
  template: `
    @if (!allowed) {
      <p class="notice">Only a Team's Owners and Admins can see its activity.</p>
    } @else if (entries.error(); as error) {
      <app-load-error
        message="We couldn’t load the activity."
        [detail]="error"
        (retry)="entries.load()"
      />
    } @else if (entries.loading()) {
      <app-loading />
    } @else {
      @if (entries.items().length === 0) {
        <div class="panel empty-state py-10">
          <p class="empty-title">No activity yet</p>
          <p class="empty-text">
            Changes to members, invitations, agents, the plan and settings show up here.
          </p>
        </div>
      } @else {
        <ul #list class="card-flush" data-testid="activity">
          @for (e of entries.items(); track e.id) {
            <li class="list-row flex-wrap gap-x-4 gap-y-1" [attr.data-action]="e.action">
              <p class="min-w-0 flex-1 text-sm wrap-anywhere text-fg">{{ describe(e) }}</p>
              <time class="text-xs whitespace-nowrap text-fg-3" [attr.datetime]="e.at">{{
                dateTime(e.at)
              }}</time>
            </li>
          }
        </ul>
        <app-load-more [list]="entries" [within]="list" label="Load older" />
      }
      <p class="hint mt-4">
        Activity is kept for a year. <a routerLink=".." class="link">Back to settings</a>
      </p>
    }
  `,
})
export class ActivityPage {
  private readonly api = inject(AccountsApi);
  private readonly config = inject(APP_CONFIG).settings;
  readonly current = inject(CurrentWorkspace);

  /** The newest first. */
  readonly entries = pagedList<ActivityEntry>({
    fetch: (cursor) => firstValueFrom(this.api.activity(this.current.id()!, cursor)),
    noun: ['entry', 'entries'],
    key: (entry) => `${entry.id}`,
  });
  readonly dateTime = (value: DateValue) => formatDate(value, 'dateTime');
  readonly allowed =
    this.current.workspace()?.permissions.canManageMembers && this.current.isTeam();

  constructor() {
    if (this.allowed) void this.entries.load();
  }

  describe(entry: ActivityEntry): string {
    return describeActivity(entry, this.config.products);
  }
}

function person(p: ActivityPerson | null, other: ActivityPerson | null): string {
  if (
    p?.name &&
    p.email &&
    other &&
    p.accountId !== other.accountId &&
    p.name.trim().toLowerCase() === other.name.trim().toLowerCase()
  ) {
    return `${p.name} (${p.email})`;
  }
  return p ? p.name || p.email || 'Someone' : 'Someone';
}

function role(value: string | null): string {
  return (value && ROLE_LABELS[value as WorkspaceRole]) || value || '';
}

/** One activity entry as a sentence: "Ada changed Bob's role from Member to Admin". */
export function describeActivity(
  e: ActivityEntry,
  products: Pick<ProductInfo, 'key' | 'name'>[]
): string {
  const productName = (key: string | null) =>
    products.find((p) => p.key === key)?.name ?? key ?? '';
  const actor = e.actor
    ? e.actorProduct
      ? `${person(e.actor, e.target)} (in ${productName(e.actorProduct)})`
      : person(e.actor, e.target)
    : e.actorProduct
      ? productName(e.actorProduct)
      : 'Someone';
  const target = person(e.target, e.actor);
  const agent = `the ${productName(e.product)} agent`;
  switch (e.action) {
    case 'workspace.created':
      return `${actor} created the team`;
    case 'workspace.renamed':
      return `${actor} renamed the team from "${e.from}" to "${e.to}"`;
    case 'workspace.slug_changed':
      return `${actor} changed the team's handle from ${e.from} to ${e.to}`;
    case 'member.joined':
      return `${target} joined as ${role(e.to)}`;
    case 'member.joined_by_domain':
      return `${target} joined as ${role(e.to)} with an email address on ${e.subject}`;
    case 'member.joined_by_link':
      return `${target} joined as ${role(e.to)} with an invite link`;
    case 'member.role_changed':
      return `${actor} changed ${target}'s role from ${role(e.from)} to ${role(e.to)}`;
    case 'member.removed':
      return `${actor} removed ${target}`;
    case 'member.left':
      return `${target} left the team`;
    case 'ownership.transferred':
      return `${actor} transferred ownership to ${target}`;
    case 'invitation.sent':
      return `${actor} invited ${e.subject} as ${role(e.to)}`;
    case 'invitation.resent':
      return `${actor} sent the invitation to ${e.subject} again`;
    case 'invitation.revoked':
      return `${actor} revoked the invitation to ${e.subject}`;
    case 'invite_link.created':
      return `${actor} created an invite link for ${role(e.to)}s`;
    case 'invite_link.renewed':
      return `${actor} renewed an invite link for ${role(e.to)}s`;
    case 'invite_link.revoked':
      return `${actor} revoked an invite link for ${role(e.to)}s`;
    case 'email_domain.added':
      return `${actor} let people with an email address on ${e.subject} join`;
    case 'email_domain.removed':
      return `${actor} stopped letting people with an email address on ${e.subject} join`;
    case 'agent.added':
      return `${actor} added ${agent} ${e.subject} as ${role(e.to)}`;
    case 'agent.renamed':
      return `${actor} renamed ${agent} ${e.from} to ${e.to}`;
    case 'agent.role_changed':
      return `${actor} made ${agent} ${e.subject} a ${role(e.to)}`;
    case 'agent.removed':
      return `${actor} removed ${agent} ${e.subject}`;
    case 'billing.plan_changed':
      return `${actor} changed the plan from ${e.from ?? 'Free'} to ${e.to ?? 'Free'}`;
    case 'billing.change_scheduled':
      return `${actor} scheduled a change to ${e.to} at renewal`;
    case 'billing.change_dropped':
      return `${actor} dropped the scheduled change to ${e.from}`;
    case 'billing.cancelled':
      return `${actor} cancelled ${e.from ?? 'the plan'} at the end of the period`;
    case 'billing.resumed':
      return `${actor} resumed ${e.from ?? 'the plan'}`;
    case 'billing.on_demand_changed':
      return `${actor} turned on-demand usage ${e.to}`;
    default:
      return `${actor}: ${e.action}`;
  }
}
