import { Component, computed, inject } from '@angular/core';
import { rxResource } from '@angular/core/rxjs-interop';
import { RouterLink } from '@angular/router';
import { APP_CONFIG } from '@/core/config/app-config';
import { formatDate } from '@jagveerllc/platform/i18n';
import { LoadErrorComponent } from '@jagveerllc/platform/ui';
import { forkJoin, of } from 'rxjs';
import { AccountsApi } from '@/core/services/accounts-api';
import { Agent, Billing } from '@/core/services/api.types';
import { plansLink, runningSubscription } from '@/core/billing/plans';
import { formatAvailable, formatLimit, formatUsd, tierLabel } from '@/core/format';
import { CurrentWorkspace } from './current-workspace';
import { JoinableTeamsComponent } from '@/features/teams/joinable-teams';
import { LoadingComponent } from '@/shared/loading';

/** Where a workspace stands, each part leading to its page: the plan, usage, a Team's members, and what it has in each app. */
@Component({
  selector: 'app-overview-page',
  imports: [RouterLink, JoinableTeamsComponent, LoadErrorComponent, LoadingComponent],
  template: `
    @if (isPersonal()) {
      <app-joinable-teams />
    }
    @if (overview.hasValue()) {
      @let e = overview.value().entitlements;
      @let u = overview.value().usage;
      <div class="grid gap-4 sm:grid-cols-[repeat(auto-fit,minmax(15rem,1fr))]">
        @if (overview.value().billing; as b) {
          <section class="card flex flex-col" aria-labelledby="plan-title">
            <h2 id="plan-title" class="stat-label">Plan</h2>
            <p class="stat-value text-xl" data-testid="plan">
              {{ running(b)?.plan?.label ?? 'Free' }}
            </p>
            <p class="mt-1 text-sm text-fg-2">{{ planNote(b) }}</p>
            <p class="mt-auto flex flex-wrap gap-x-4 pt-4 text-sm">
              <a routerLink="../plans" class="link">{{ plansLink(b) }}</a>
              <a routerLink="../billing" class="link">See billing</a>
            </p>
          </section>
        }

        <section class="card flex flex-col" aria-labelledby="usage-title">
          <h2 id="usage-title" class="stat-label">Available usage</h2>
          <p class="stat-value" data-testid="available-usage">{{ available(u.pool) }}</p>
          <dl class="mt-2 grid grid-cols-[1fr_auto] gap-x-4 gap-y-1 text-sm">
            <dt class="text-fg-3">Included usage</dt>
            <dd class="text-right text-fg tabular-nums">
              @if (u.pool.unlimited) {
                {{ usd(u.pool.includedUsedUsd) }} used
              } @else if (u.pool.membersOwn) {
                each member’s own
              } @else {
                {{ usd(u.pool.includedUsedUsd) }} of {{ usd(u.pool.includedUsd) }}
              }
            </dd>
            <dt class="text-fg-3">Credit</dt>
            <dd class="text-right text-fg tabular-nums">{{ usd(u.pool.creditUsd) }}</dd>
          </dl>
          <a routerLink="../usage" class="link mt-auto inline-flex pt-4 text-sm">See usage</a>
        </section>

        @if (!isPersonal()) {
          <section class="card flex flex-col" aria-labelledby="members-title">
            <h2 id="members-title" class="stat-label">Members</h2>
            <p class="stat-value">
              {{ e.members.count }}
              @if (e.members.limit !== null) {
                <span class="text-base font-normal text-fg-3">of {{ e.members.limit }}</span>
              }
            </p>
            <p class="mt-1 text-sm text-fg-2">
              @if (e.seats.limit !== null) {
                {{ e.seats.count }} of {{ e.seats.limit }} seats in use{{ seatedAgentsPart() }}
              } @else {
                Each person or agent uses one seat unless their role is Viewer.
              }
            </p>
            <a routerLink="../members" class="link mt-auto inline-flex pt-4 text-sm">
              {{ managesMembers() ? 'Manage members' : 'See members' }}
            </a>
          </section>
        }
      </div>

      <section class="mt-8" aria-labelledby="apps-title">
        <div class="section-header">
          <h2 id="apps-title" class="section-title">Apps</h2>
        </div>
        <ul class="card-flush">
          @for (p of e.products; track p.product) {
            <li class="list-row items-start justify-between" [attr.data-product]="p.product">
              <div class="min-w-0">
                <p class="font-display text-[15px] font-semibold text-fg">{{ p.name }}</p>
                @if (p.included) {
                  <p class="mt-1 flex flex-wrap gap-x-4 gap-y-1 text-xs text-fg-3">
                    @for (limit of limitsOf(p.limits); track limit) {
                      <span>{{ limit }}</span>
                    }
                  </p>
                } @else {
                  <p class="mt-1 text-xs text-fg-3">This workspace doesn't include {{ p.name }}.</p>
                }
                @if (linksOf(p.product, p.included); as links) {
                  <p class="mt-2 flex flex-wrap gap-x-4 gap-y-1 text-sm">
                    @if (links.app; as app) {
                      <a [href]="app" class="link" data-testid="open-app">Open {{ p.name }}</a>
                    }
                    @if (links.site; as site) {
                      <a [href]="site.url" class="link" data-testid="website">{{ site.host }}</a>
                    }
                  </p>
                }
              </div>
              <span class="badge" [class.badge-accent]="p.included">{{ tier(p.tier) }}</span>
            </li>
          }
        </ul>
      </section>
    } @else if (overview.error()) {
      <app-load-error
        message="We couldn’t load the overview."
        [busy]="overview.isLoading()"
        (retry)="overview.reload()"
      />
    } @else {
      <app-loading />
    }
  `,
})
export class OverviewPage {
  private readonly api = inject(AccountsApi);
  private readonly current = inject(CurrentWorkspace);
  private readonly settings = inject(APP_CONFIG).settings;
  private readonly products = this.settings.products;
  private readonly billing = this.settings.billing;

  /** With the Team's agents: Member agents take seats, so the seats line says how many. */
  readonly overview = rxResource({
    stream: () => {
      const id = this.current.id()!;
      return forkJoin({
        entitlements: this.api.entitlements(id),
        usage: this.api.usage(id),
        agents: this.current.isTeam() ? this.api.agents(id) : of<Agent[]>([]),
        billing: this.billing ? this.api.billing(id) : of(null),
      });
    },
  });

  readonly tier = tierLabel;
  readonly usd = formatUsd;
  readonly available = formatAvailable;

  readonly running = ({ subscription }: Billing) => runningSubscription(subscription);
  readonly plansLink = plansLink;

  /** A Personal workspace always has one member: that and its apps' limits on members say nothing. */
  readonly isPersonal = computed(() => this.current.workspace()?.kind === 'personal');
  readonly managesMembers = computed(
    () => !!this.current.workspace()?.permissions.canManageMembers
  );

  planNote(billing: Billing): string {
    const running = this.running(billing);
    if (running?.plan) {
      const end = formatDate(running.currentPeriodEnd);
      return running.cancelAtPeriodEnd ? `Ends on ${end}` : `Renews on ${end}`;
    }
    return Number(billing.includedUsageUsd) > 0
      ? `${formatUsd(billing.includedUsageUsd)} of usage is included each period.`
      : 'No included usage.';
  }

  /** " (2 agents)": the seats in use that Member agents hold, or nothing. */
  readonly seatedAgentsPart = computed(() => {
    const seated = (this.overview.value()?.agents ?? []).filter((a) => a.billable).length;
    return seated === 0 ? '' : ` (${seated} ${seated === 1 ? 'agent' : 'agents'})`;
  });

  /**
   * A product's links in this environment (App:ProductLinks): its app, when the workspace includes it, and its
   * website. Null when there are none.
   */
  linksOf(
    product: string,
    included: boolean
  ): { app: string | null; site: { url: string; host: string } | null } | null {
    const p = this.products.find((candidate) => candidate.key === product);
    const app = included ? (p?.appUrl ?? null) : null;
    const site = p?.siteUrl ? { url: p.siteUrl, host: new URL(p.siteUrl).host } : null;
    return app || site ? { app, site } : null;
  }

  /** The limits that have an amount, not the unlimited ones. */
  limitsOf(limits: Record<string, number | null>): string[] {
    return Object.entries(limits).flatMap(([key, value]) =>
      value === null || (key === 'members' && this.isPersonal()) ? [] : [formatLimit(key, value)]
    );
  }
}
