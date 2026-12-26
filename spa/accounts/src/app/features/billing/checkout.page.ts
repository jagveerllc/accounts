import {
  Component,
  computed,
  effect,
  inject,
  linkedSignal,
  resource,
  untracked,
} from '@angular/core';
import { rxResource, toSignal } from '@angular/core/rxjs-interop';
import { FormsModule } from '@angular/forms';
import { ActivatedRoute, ParamMap, RouterLink } from '@angular/router';
import { firstValueFrom, tap } from 'rxjs';
import { errorMessage, problemCode } from '@jagveerllc/platform/http';
import { LoadErrorComponent } from '@jagveerllc/platform/ui';
import { AccountsApi } from '@/core/services/accounts-api';
import { Billing, PlanPrice, Workspace } from '@/core/services/api.types';
import { WorkspaceStore } from '@/core/services/workspace.store';
import { readLastWorkspace } from '@/core/navigation/entry';
import {
  checkoutWorkspace,
  coverage,
  formatPrice,
  offerName,
  partialBundle,
  priceUnit,
  usesOfferPicker,
  resolveCheckout,
  resolveOffer,
  runningSubscription,
  tierName,
  usageAllowance,
} from '@/core/billing/plans';
import { StripeRedirect } from '@/core/billing/stripe-redirect';
import { PricingTableComponent } from './pricing-table';
import { IconComponent } from '@/shared/icon';
import { LoadingComponent } from '@/shared/loading';

/**
 * `/checkout?product=&tier=&interval=` (saas-design.md 12.6, linked from the sites' pricing pages): confirms the workspace
 * (the Personal workspace for Pro, a team you own for Team), seats for Team, shows Stripe's price and opens Stripe
 * Checkout. A workspace with a subscription goes to its Billing page to change the plan instead; an unknown
 * combination shows the pricing choices.
 */
@Component({
  selector: 'app-checkout-page',
  imports: [
    FormsModule,
    IconComponent,
    LoadErrorComponent,
    LoadingComponent,
    PricingTableComponent,
    RouterLink,
  ],
  template: `
    <div class="page">
      <div class="page-narrow">
        @if (prices(); as p) {
          @if (!p.enabled) {
            <div class="panel empty-state" data-testid="billing-off">
              <p class="empty-title">There are no plans here</p>
              <p class="empty-text">Billing isn't set up on this server.</p>
            </div>
          } @else if (choice(); as c) {
            <div class="page-header">
              <div>
                <nav class="breadcrumb" aria-label="Breadcrumb">
                  <a routerLink="/pricing" [queryParams]="{ workspace: linkedWorkspace() }"
                    >Plans</a
                  >
                  <span aria-hidden="true">/</span>
                  <span class="text-fg-2">Checkout</span>
                </nav>
                <h1 class="page-title">
                  {{ offerName(c) }} · {{ c.interval === 'yearly' ? 'Yearly' : 'Monthly' }}
                </h1>
                @if (coverage(p, c); as includes) {
                  <p class="mt-1 text-sm text-fg-2">{{ includes }}</p>
                }
                <p class="page-subtitle">
                  {{ money(c.unitAmount, c.currency) }} {{ unit(c) }}.
                  @if (usageAllowance(c); as allowance) {
                    {{ allowance }} each period.
                  }
                </p>
              </div>
            </div>

            <section class="card" aria-labelledby="workspace-title">
              <h2 id="workspace-title" class="section-title">Workspace</h2>
              @if (teamUnavailable()) {
                <p
                  class="notice notice-warning mt-3"
                  role="alert"
                  id="team-unavailable"
                  data-testid="team-unavailable"
                >
                  That team is unavailable or you don’t own it.
                  @if (ownedTeams().length) {
                    Choose a team you own to continue.
                  }
                </p>
              }
              @if (c.workspaceKind === 'personal') {
                <p class="mt-1 text-sm text-fg-2">
                  {{ c.custom ? offerName(c) : 'Pro' }} is for your Personal workspace{{
                    personal() ? ': ' + personal()?.name : ''
                  }}.
                </p>
              } @else if (ownedTeams().length === 0) {
                <p class="mt-1 text-sm text-fg-2">
                  Team plans are for teams you own. Create a team first, then come back here.
                </p>
                <a
                  routerLink="/teams/new"
                  [queryParams]="{ next: currentUrl() }"
                  class="btn btn-primary mt-4"
                  >Create team</a
                >
              } @else {
                <div class="field mt-4">
                  <label class="label" for="checkout-team">Team</label>
                  <select
                    id="checkout-team"
                    name="team"
                    class="select truncate sm:max-w-xs"
                    [disabled]="stripe.busy()"
                    [attr.aria-describedby]="teamUnavailable() ? 'team-unavailable' : null"
                    [ngModel]="selectedId() ?? ''"
                    (ngModelChange)="selectedId.set($event)"
                  >
                    @if (!selectedId()) {
                      <option value="" disabled>Choose a team</option>
                    }
                    @for (team of ownedTeams(); track team.id) {
                      <option [value]="team.id">
                        {{ store.needsSlug(team) ? team.slug + ' · ' : '' }}{{ team.name }}
                      </option>
                    }
                  </select>
                  <p class="hint">Only Owners choose a team's plan.</p>
                </div>
              }

              @if (plan(); as b) {
                @if (hasSubscription(b)) {
                  <div
                    class="notice notice-warning mt-5 flex-wrap items-center justify-between"
                    data-testid="has-subscription"
                  >
                    <p>
                      This workspace already has a plan: {{ b.subscription?.plan?.label }}. Change
                      it on its Billing page; it stays one subscription.
                    </p>
                    <a
                      [routerLink]="['/w', b.workspaceId, 'billing']"
                      [queryParams]="changeParams(c)"
                      class="btn btn-sm btn-secondary"
                      >Change the plan</a
                    >
                  </div>
                } @else if (c.perSeat) {
                  <div class="field mt-5">
                    <label class="label" for="checkout-seats">Seats</label>
                    <input
                      id="checkout-seats"
                      [attr.aria-invalid]="validSeats() ? null : 'true'"
                      [attr.aria-describedby]="
                        validSeats()
                          ? 'checkout-seats-hint'
                          : 'checkout-seats-hint checkout-seats-error'
                      "
                      name="seats"
                      type="number"
                      class="input w-32"
                      [min]="minSeats()"
                      [disabled]="stripe.busy()"
                      max="10000"
                      [ngModel]="seats()"
                      (ngModelChange)="seats.set(+$event)"
                    />
                    @if (!validSeats()) {
                      <p id="checkout-seats-error" class="field-error" role="alert">
                        Enter a whole number from {{ minSeats() }} to 10,000.
                      </p>
                    }
                    <p id="checkout-seats-hint" class="hint">
                      {{ b.billableMembers }} {{ b.billableMembers === 1 ? 'seat' : 'seats' }} in
                      use. Each person or agent uses one seat unless their role is Viewer.
                    </p>
                  </div>
                }
              } @else if (billing.error(); as error) {
                <app-load-error
                  compact
                  class="mt-5 block"
                  message="We couldn’t load the workspace’s plan."
                  [detail]="problem(error)"
                  (retry)="billing.reload()"
                />
              } @else if (workspace()) {
                <div class="mt-5 flex items-center gap-2 text-sm text-fg-3">
                  <span class="spinner spinner-sm text-accent-fg"></span> Loading the workspace's
                  plan…
                </div>
              }

              @if (canBuy()) {
                <div class="divider my-5"></div>
                <div class="flex flex-wrap items-center justify-between gap-4">
                  <div class="min-w-0">
                    @if (workspace(); as selected) {
                      @if (selected.kind === 'team') {
                        <p
                          class="mb-1 text-sm wrap-anywhere text-fg-2"
                          data-testid="checkout-team-summary"
                          aria-live="polite"
                        >
                          {{ selected.name }} · {{ selected.slug }}
                        </p>
                      }
                    }
                    <p
                      class="font-display text-xl font-semibold text-fg tabular-nums"
                      data-testid="checkout-total"
                    >
                      {{ total() }} {{ c.interval === 'yearly' ? 'per year' : 'per month' }}
                    </p>
                    <p class="text-xs text-fg-3">
                      Plus tax where it applies. Renews each
                      {{ c.interval === 'yearly' ? 'year' : 'month' }} until an Owner cancels it on
                      the Billing page.
                    </p>
                  </div>
                  <button
                    type="button"
                    class="btn btn-primary"
                    [disabled]="stripe.busy() || !validSeats()"
                    (click)="buy(c)"
                    data-testid="checkout-continue"
                  >
                    @if (stripe.busy()) {
                      <span class="spinner spinner-sm"></span>
                    }
                    Continue to payment
                  </button>
                </div>
              }
              @if (stripe.message(); as message) {
                <p class="field-error" role="alert">{{ message }}</p>
              }
            </section>
          } @else {
            <div class="page-header">
              <div>
                <h1 class="page-title">Choose a plan</h1>
                <p class="page-subtitle">Every workspace starts on Free.</p>
              </div>
            </div>
            @if (asked()) {
              <div class="notice notice-warning mb-6" data-testid="unknown-plan">
                <svg appIcon="info" />
                <p>That plan isn't offered. Choose one of these instead.</p>
              </div>
            }
            <app-pricing-table [pricing]="p" [workspace]="linkedWorkspace()" />
          }
        } @else if (pricing.error(); as error) {
          <app-load-error
            message="We couldn’t load the plans."
            [detail]="problem(error)"
            (retry)="pricing.reload()"
          />
        } @else {
          <app-loading />
        }
      </div>
    </div>
  `,
})
export class CheckoutPage {
  private readonly api = inject(AccountsApi);
  readonly store = inject(WorkspaceStore);
  private readonly route = inject(ActivatedRoute);

  /** The plans on sale, once the account's workspaces are known too. */
  readonly pricing = resource({
    loader: async () => {
      const [pricing] = await Promise.all([firstValueFrom(this.api.pricing()), this.store.load()]);
      return pricing;
    },
  });
  readonly prices = computed(() => (this.pricing.hasValue() ? this.pricing.value() : null));

  private readonly params = toSignal(this.route.queryParamMap, {
    initialValue: this.route.snapshot.queryParamMap,
  });
  readonly offerName = offerName;
  readonly tier = tierName;
  readonly money = formatPrice;
  readonly unit = priceUnit;
  readonly usageAllowance = usageAllowance;
  readonly problem = errorMessage;
  readonly coverage = coverage;
  readonly asked = computed(() =>
    ['lookupKey', 'product', 'tier', 'interval'].some((k) => this.params().has(k))
  );
  readonly choice = computed(() => {
    const pricing = this.prices();
    const q = this.params();
    if (!pricing) return null;
    if (q.has('lookupKey')) {
      const keys = q.getAll('lookupKey');
      return keys.length === 1 && !['product', 'tier', 'interval'].some((k) => q.has(k))
        ? resolveOffer(pricing, keys[0])
        : null;
    }
    return resolveCheckout(pricing, q.get('product'), q.get('tier'), q.get('interval'));
  });
  readonly personal = computed(() => this.store.personal());
  readonly ownedTeams = computed(() =>
    this.store.workspaces().filter((w) => w.kind === 'team' && w.role === 'owner')
  );
  /**
   * The team the plan is for: the one the link names, else the one opened last, else the first one owned. Without that
   * team the person has to choose: a refreshed account never picks a replacement.
   */
  readonly selectedId = linkedSignal<
    { query: ParamMap; known: boolean; teams: Workspace[] },
    string | null
  >({
    source: () => ({
      query: this.params(),
      known: this.store.me() !== null,
      teams: this.ownedTeams(),
    }),
    computation: ({ query, known, teams }, previous) => {
      if (previous?.source.known && previous.source.query === query) {
        return teams.some((team) => team.id === previous.value) ? previous.value : null;
      }
      const requested = checkoutWorkspace(query.getAll('workspace'));
      const last = readLastWorkspace(untracked(this.store.me)?.sub);
      const team =
        requested === undefined
          ? (teams.find((candidate) => candidate.id === last) ?? teams[0])
          : teams.find((candidate) => candidate.id === requested || candidate.slug === requested);
      return known && team ? team.id : null;
    },
  });
  readonly workspace = computed<Workspace | null>(() => {
    const choice = this.choice();
    if (!choice) {
      return null;
    }
    return choice.workspaceKind === 'personal'
      ? this.personal()
      : (this.ownedTeams().find((t) => t.id === this.selectedId()) ?? null);
  });
  private requested(): string | undefined {
    return checkoutWorkspace(this.params().getAll('workspace'));
  }

  readonly teamUnavailable = computed(
    () =>
      this.choice()?.workspaceKind === 'team' &&
      !this.workspace() &&
      (this.requested() !== undefined || this.ownedTeams().length > 0)
  );
  /** The plan the workspace is on. Losing the team while it loads asks for another one. */
  readonly billing = rxResource({
    params: () => (this.prices()?.enabled ? this.workspace()?.id : undefined),
    stream: ({ params: id }) =>
      this.api.billing(id).pipe(
        tap({
          next: ({ kind, permissions }) => {
            if (kind === 'team' && !permissions.canManage) this.loseTeam();
          },
          error: (error) => {
            if (lostAccess(error)) this.loseTeam();
          },
        })
      ),
  });
  readonly plan = computed(() => (this.billing.hasValue() ? this.billing.value() : null));
  readonly canBuy = computed(() => {
    const plan = this.plan();
    return !!plan && !this.hasSubscription(plan) && plan.permissions.canManage;
  });
  readonly minSeats = computed(() => Math.max(1, this.plan()?.billableMembers ?? 1));
  readonly seats = linkedSignal({ source: this.plan, computation: () => this.minSeats() });
  readonly stripe = new StripeRedirect((error) => this.refused(error));
  readonly validSeats = computed(() => {
    const seats = this.seats();
    return (
      !this.choice()?.perSeat ||
      (Number.isInteger(seats) && seats >= this.minSeats() && seats <= 10000)
    );
  });
  readonly total = computed(() => {
    const c = this.choice();
    if (!c?.unitAmount || !this.validSeats()) {
      return '—';
    }
    return formatPrice(String(Number(c.unitAmount) * (c.perSeat ? this.seats() : 1)), c.currency);
  });
  /** The workspace for the links to other plans: a Team plan's team, else the one the link names. */
  readonly linkedWorkspace = computed(() =>
    this.choice()?.workspaceKind === 'team'
      ? (this.workspace()?.id ?? this.requested())
      : this.requested()
  );

  constructor() {
    // What Stripe refused was another plan or another team.
    effect(() => {
      this.params();
      this.selectedId();
      untracked(() => this.stripe.message.set(''));
    });
  }

  /** The server knows about a membership change before the picker does. */
  private loseTeam(): void {
    this.selectedId.set(null);
    void this.store.refresh();
  }

  private refused(error: unknown): string {
    if (this.workspace()?.kind === 'team' && lostAccess(error)) {
      this.loseTeam();
      return '';
    }
    const code = problemCode(error);
    if (['catalog-changed', 'stale-catalog', 'stale-price'].includes(code ?? '')) {
      this.pricing.reload();
    }
    return code === 'subscription-exists'
      ? 'This workspace already has a plan. Change it on its Billing page.'
      : errorMessage(error);
  }

  /** A running subscription is changed on the Billing page; an ended one is bought again here. */
  hasSubscription(billing: Billing): boolean {
    return runningSubscription(billing.subscription) !== null;
  }

  currentUrl(): string {
    return `/checkout?${new URLSearchParams(
      ['lookupKey', 'product', 'tier', 'interval'].flatMap((k) =>
        this.params().get(k) ? [[k, this.params().get(k)!]] : []
      )
    ).toString()}`;
  }

  changeParams(choice: PlanPrice): Record<string, string> {
    return usesOfferPicker(this.prices()) ? { offer: choice.lookupKey } : { add: choice.product };
  }

  async buy(choice: PlanPrice): Promise<void> {
    const workspace = this.workspace();
    if (!workspace || !this.canBuy() || !this.validSeats()) return;
    const query = this.params();
    const pricing = this.prices()!;
    await this.stripe.open(
      this.api.checkout(workspace.id, {
        ...(choice.custom || query.has('lookupKey') || partialBundle(pricing, choice)
          ? { lookupKey: choice.lookupKey, catalogRevision: pricing.catalogRevision }
          : { product: choice.product, tier: choice.tier, interval: choice.interval }),
        seats: choice.perSeat ? this.seats() : undefined,
      }),
      () => query === this.params() && workspace.id === this.workspace()?.id
    );
  }
}

function lostAccess(error: unknown): boolean {
  return ['owner-only', 'not-a-member', 'workspace-not-found', 'workspace-deleted'].includes(
    problemCode(error) ?? ''
  );
}
