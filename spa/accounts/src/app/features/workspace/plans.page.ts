import { NgTemplateOutlet } from '@angular/common';
import { Component, computed, effect, inject, linkedSignal, signal } from '@angular/core';
import { rxResource } from '@angular/core/rxjs-interop';
import { ActivatedRoute, RouterLink } from '@angular/router';
import { errorMessage } from '@jagveerllc/platform/http';
import { LoadErrorComponent } from '@jagveerllc/platform/ui';
import {
  PlanChange,
  addition,
  intervalChange,
  isSold,
  planChoices,
} from '@/core/billing/plan-choices';
import {
  formatPrice,
  intervalLabel,
  listPrice,
  planBlocked,
  renewalPlan,
  runningSubscription,
  usesOfferPicker,
} from '@/core/billing/plans';
import { AccountsApi } from '@/core/services/accounts-api';
import { BillingInterval } from '@/core/services/api.types';
import { OfferPicker } from '@/features/billing/offer-picker';
import { OwnPlan, PricingTableComponent } from '@/features/billing/pricing-table';
import { IconComponent } from '@/shared/icon';
import { LoadingComponent } from '@/shared/loading';
import { CurrentPlanSection } from './current-plan.section';
import { CurrentWorkspace } from './current-workspace';
import { PlanChangeDialog } from './plan-change.dialog';
import { SeatsSection } from './seats.section';
import { StripeReturn } from './stripe-return';

/**
 * `/w/:workspace/plans`: the plan the workspace has, the others beside it, and every way to change it (saas-design.md
 * 12.7). What is paid, how, and until when is on the Billing page. Owners change the plan, Admins add seats.
 */
@Component({
  selector: 'app-plans-page',
  imports: [
    CurrentPlanSection,
    IconComponent,
    LoadErrorComponent,
    LoadingComponent,
    NgTemplateOutlet,
    OfferPicker,
    PlanChangeDialog,
    PricingTableComponent,
    RouterLink,
    SeatsSection,
  ],
  template: `
    @if (notice(); as n) {
      <div
        class="notice mb-6"
        [class]="n.ok ? 'notice-success' : 'notice-warning'"
        role="status"
        data-testid="checkout-notice"
      >
        <svg [appIcon]="n.ok ? 'success' : 'info'" />
        <p>{{ n.text }}</p>
      </div>
    }
    @if (billing.error(); as error) {
      <app-load-error
        message="We couldn’t load this workspace’s plan."
        [detail]="problem(error)"
        (retry)="billing.reload()"
      />
    } @else if (loaded(); as b) {
      @if (!b.enabled) {
        <div class="panel empty-state" data-testid="billing-off">
          <p class="empty-title">There are no plans here</p>
          <p class="empty-text">Billing isn't set up on this server.</p>
        </div>
      } @else {
        <app-current-plan-section
          [billing]="b"
          [pricing]="prices()"
          (changed)="billing.set($event)"
        />

        @if (prices(); as p) {
          @if (running()?.plan && b.permissions.canManage && offers()) {
            <section class="card mt-6" aria-labelledby="change-title">
              <h2 id="change-title" class="section-title">Change your plan</h2>
              @if (blocked()) {
                <p class="mt-1 text-sm text-fg-2">
                  <ng-container [ngTemplateOutlet]="blockedText" />
                </p>
              } @else {
                <app-offer-picker
                  [billing]="b"
                  [pricing]="p"
                  [renewal]="renewal()!"
                  [suggested]="suggestedOffer"
                  (proposal)="proposal.set({ title: 'Review your plan', request: $event })"
                />
              }
            </section>
          } @else {
            @if (changesSeats()) {
              <app-seats-section [billing]="b" (proposed)="proposal.set($event)" />
            }
            <section class="mt-8" aria-labelledby="compare-title">
              <h2 id="compare-title" class="section-title">
                {{
                  running()?.plan && b.permissions.canManage
                    ? 'Compare and change'
                    : 'Compare plans'
                }}
              </h2>
              <p class="mt-1 mb-4 text-sm text-fg-2">
                @if (!b.permissions.canManage) {
                  {{
                    running()?.plan
                      ? 'Ask an Owner to change the plan.'
                      : 'Ask an Owner to choose a plan.'
                  }}
                } @else if (blocked()) {
                  <ng-container [ngTemplateOutlet]="blockedText" />
                } @else if (running()?.plan) {
                  What you add starts now, and you pay for the rest of the period. What you remove
                  stays until the renewal. You see the price before anything changes.
                } @else {
                  One subscription covers the apps you choose. Cancel it whenever you like.
                }
              </p>
              @if (otherInterval(); as change) {
                <div
                  class="notice notice-info mb-4 flex-wrap items-center justify-between"
                  data-testid="interval-change"
                >
                  <p>
                    These are {{ intervalName(interval()).toLowerCase() }} prices. Your plan is paid
                    {{ intervalName(renewal()!.interval).toLowerCase() }}.
                  </p>
                  <button
                    type="button"
                    class="btn btn-sm btn-secondary"
                    (click)="proposal.set(change)"
                  >
                    {{ change.title }}
                  </button>
                </div>
              }
              <app-pricing-table
                [pricing]="p"
                [kind]="b.kind === 'team' ? 'team' : null"
                [workspace]="b.kind === 'team' ? id : null"
                [own]="own()"
                [buys]="b.permissions.canManage"
                [(interval)]="interval"
                (proposed)="proposal.set($event)"
              />
            </section>
          }
        } @else if (pricing.error()) {
          <app-load-error
            compact
            class="mt-6 block"
            message="We couldn’t load the prices."
            (retry)="pricing.reload()"
          />
        }
      }
    } @else {
      <app-loading />
    }

    <ng-template #blockedText>
      @if (running()?.cancelAtPeriodEnd) {
        The subscription is cancelled. Resume it under
        <a routerLink="../billing" class="link">Billing</a> to change the plan.
      } @else {
        Pay the open invoice under <a routerLink="../billing" class="link">Billing</a> before you
        change the plan.
      }
    </ng-template>

    @if (proposal(); as change) {
      <app-plan-change-dialog
        [change]="change"
        [listPrice]="listPriceOf(change)"
        (changed)="proposal.set(null); billing.set($event)"
        (refused)="reload()"
        (closed)="proposal.set(null)"
      />
    }
  `,
})
export class PlansPage {
  private readonly api = inject(AccountsApi);
  private readonly query = inject(ActivatedRoute).snapshot.queryParamMap;
  private readonly current = inject(CurrentWorkspace);
  readonly id = this.current.id()!;

  readonly billing = rxResource({ stream: () => this.api.billing(this.id) });
  readonly pricing = rxResource({ stream: () => this.api.pricing() });
  readonly loaded = computed(() => (this.billing.hasValue() ? this.billing.value() : null));
  readonly prices = computed(() => (this.pricing.hasValue() ? this.pricing.value() : null));
  /** The subscription while it runs; null on Free and once it has ended. */
  readonly running = computed(() => runningSubscription(this.loaded()?.subscription));
  /** What it renews into: changes start from it. */
  readonly renewal = computed(() => renewalPlan(this.running()));
  readonly offers = computed(() => usesOfferPicker(this.prices()));
  /** The offer that a person who already has a plan chose at checkout. */
  readonly suggestedOffer = this.query.get('offer');

  /** Whether the plan can't be changed at the moment. */
  readonly blocked = computed(() => planBlocked(this.running()));
  readonly changesSeats = computed(
    () =>
      !!this.running()?.plan &&
      !this.blocked() &&
      this.renewal()?.tier === 'team' &&
      !!this.loaded()?.permissions.canAddSeats
  );

  private readonly paidInterval = computed(() => this.renewal()?.interval ?? 'monthly');
  /** The prices that are shown: at first those of the plan. */
  readonly interval = linkedSignal<BillingInterval>(() => this.paidInterval());
  private readonly changes = computed(
    () => !!this.loaded()?.permissions.canManage && !this.blocked()
  );
  readonly own = computed<OwnPlan | null>(() => {
    const billing = this.loaded();
    const pricing = this.prices();
    if (!billing || !pricing || !this.running()?.plan) return null;
    return {
      tier: billing.tier,
      choices: planChoices(billing, pricing),
      // The rows change what is paid now, so they do it beside the prices of that interval.
      changes: this.changes() && this.interval() === this.paidInterval(),
    };
  });
  readonly otherInterval = computed(() => {
    const billing = this.loaded();
    const pricing = this.prices();
    return billing && pricing && this.changes() && this.interval() !== this.paidInterval()
      ? intervalChange(billing, pricing)
      : null;
  });

  readonly proposal = signal<PlanChange | null>(null);
  readonly problem = errorMessage;
  readonly intervalName = intervalLabel;

  private readonly stripe = new StripeReturn(
    'checkout',
    this.billing,
    (now) => !!runningSubscription(now.subscription)?.entitled
  );
  readonly notice = computed(() => {
    if (this.stripe.cancelled) {
      return { ok: false, text: 'Payment cancelled. Nothing was charged.' };
    }
    if (!this.stripe.paid) return null;
    return {
      ok: true,
      text: this.running()?.entitled
        ? 'Payment received. The plan is active.'
        : 'Payment received. The plan shows here as soon as Stripe confirms it.',
    };
  });

  constructor() {
    // An app's "add this product" link opens the review once.
    let wanted = this.query.get('add');
    effect(() => {
      const billing = this.loaded();
      const pricing = this.prices();
      if (!wanted || !billing || !pricing) return;
      const plan = this.renewal();
      if (
        plan &&
        this.changes() &&
        !this.offers() &&
        isSold(billing, pricing, wanted, plan.interval)
      ) {
        this.proposal.set(addition(plan, pricing, wanted));
      }
      wanted = null;
    });
  }

  /** What the page shows was out of date. */
  reload(): void {
    this.billing.reload();
    this.pricing.reload();
  }

  listPriceOf({ request }: PlanChange): string | null {
    const billing = this.loaded();
    // Offers aren't priced here: their total comes with the quote.
    if (!billing || 'lookupKeys' in request) return null;
    const price = listPrice(this.prices(), billing.tier, request);
    return price === null ? null : formatPrice(String(price), this.prices()?.currency);
  }
}
