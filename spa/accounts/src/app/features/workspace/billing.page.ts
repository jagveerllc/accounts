import { Component, computed, effect, inject, signal } from '@angular/core';
import { rxResource } from '@angular/core/rxjs-interop';
import { ActivatedRoute } from '@angular/router';
import { errorMessage } from '@jagveerllc/platform/http';
import { LoadErrorComponent } from '@jagveerllc/platform/ui';
import { catchError, of } from 'rxjs';
import { formatPrice, listPrice, runningSubscription } from '@/core/billing/plans';
import { StripeRedirect } from '@/core/billing/stripe-redirect';
import { formatDate } from '@jagveerllc/platform/i18n';
import { AccountsApi } from '@/core/services/accounts-api';
import { Billing } from '@/core/services/api.types';
import { PricingTableComponent } from '@/features/billing/pricing-table';
import { IconComponent } from '@/shared/icon';
import { LoadingComponent } from '@/shared/loading';
import { CancelPlanSection } from './cancel-plan.section';
import { CurrentWorkspace } from './current-workspace';
import { InvoicesSection } from './invoices.section';
import { OnDemandSection } from './on-demand.section';
import { PaymentsSection } from './payments.section';
import { PlanChange, PlanChangeDialog } from './plan-change.dialog';
import { PlanOptionsSection } from './plan-options.section';
import { PlanSection } from './plan.section';

/**
 * After a payment, billing is read again until Stripe has confirmed it: usually within seconds, sometimes only after
 * minutes, so the page looks less and less often, for five minutes.
 */
const CONFIRMATION_WAITS_MS = [2, 2, 2, 2, 2, 5, 5, 10, 10, 20, 30, 30, 60, 60, 60].map(
  (seconds) => seconds * 1000
);

/**
 * The workspace's plan, credit, on-demand usage and invoices (saas-design.md 12.7). Owners change billing; Admins add
 * seats, buy credit and set the spend limit; Members and Viewers read. Each section makes its own requests and hands
 * back the billing they answer with.
 */
@Component({
  selector: 'app-billing-page',
  imports: [
    CancelPlanSection,
    IconComponent,
    InvoicesSection,
    LoadErrorComponent,
    LoadingComponent,
    OnDemandSection,
    PaymentsSection,
    PlanChangeDialog,
    PlanOptionsSection,
    PlanSection,
    PricingTableComponent,
  ],
  template: `
    @if (notice(); as n) {
      <div
        class="notice mb-6"
        [class]="n.ok ? 'notice-success' : 'notice-warning'"
        role="status"
        data-testid="billing-notice"
      >
        <svg [appIcon]="n.ok ? 'success' : 'info'" />
        <p>{{ n.text }}</p>
      </div>
    }
    @if (billing.error(); as error) {
      <app-load-error
        message="We couldn’t load this workspace’s billing."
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
        @if (pricing.error()) {
          <app-load-error
            compact
            class="mb-6 block"
            message="We couldn’t load prices."
            (retry)="pricing.reload()"
          />
        }
        @if (running()?.pastDue) {
          <div class="notice notice-danger mb-6" role="alert" data-testid="past-due">
            <svg appIcon="warning" />
            <p>
              <span class="font-medium text-fg">Payment failed.</span>
              @if (running()?.entitled) {
                Update the payment method by {{ date(running()?.graceEndsAt) }} to keep
                {{ running()?.plan?.label }}.
              } @else {
                The grace period is over and this workspace is on Free until the invoice is paid.
              }
              @if (b.permissions.canManage) {
                <button type="button" class="link" [disabled]="stripe.busy()" (click)="portal()">
                  Manage payment methods
                </button>
              } @else {
                Ask an Owner to update it.
              }
              @if (stripe.message(); as message) {
                <span class="mt-1 block text-danger-fg">{{ message }}</span>
              }
            </p>
          </div>
        }
        @if (b.duplicateSubscription; as duplicate) {
          <div class="notice notice-warning mb-6" role="status" data-testid="duplicate-notice">
            <svg appIcon="info" />
            <p>
              A second subscription for this workspace started on
              {{ date(duplicate.detectedAt) }} (two checkouts at once).
              @if (duplicate.status === 'cancelled') {
                It was cancelled automatically{{
                  duplicate.refunded ? ' and its payment refunded' : ''
                }}; the plan below is unchanged.
              } @else {
                It's being
                {{ duplicate.refunded ? 'cancelled' : 'refunded and cancelled' }} automatically; the
                plan below is unchanged.
              }
            </p>
          </div>
        }

        <app-plan-section
          [billing]="b"
          [pricing]="prices()"
          [upcoming]="upcoming.value() ?? null"
          (changed)="update($event)"
        />
        <app-payments-section [billing]="b" [pricing]="prices()" [customer]="customer()" />

        @if (running()?.plan) {
          @if (!b.permissions.canManage && !b.permissions.canAddSeats) {
            <p class="mt-6 text-sm text-fg-3">Ask an Owner to change the plan or seats.</p>
          } @else if (prices(); as p) {
            <app-plan-options-section
              [billing]="b"
              [pricing]="p"
              (proposed)="proposal.set($event)"
            />
          }
        } @else if (b.permissions.canManage) {
          @if (prices(); as p) {
            <section class="mt-8" aria-labelledby="choose-title">
              <div class="section-header">
                <h2 id="choose-title" class="section-title">Choose a plan</h2>
              </div>
              <app-pricing-table [pricing]="p" [kind]="b.kind" [workspace]="id" />
            </section>
          }
        }

        <!-- Once the plan has ended, on-demand usage (a paid feature) is off, whatever was set. -->
        @if (running()?.plan || (b.onDemand.enabled && !b.subscription?.ended)) {
          <app-on-demand-section [billing]="b" (changed)="update($event)" />
        }
        @if (invoices.error()) {
          <app-load-error
            compact
            class="mt-6 block"
            message="We couldn’t load the invoices."
            (retry)="invoices.reload()"
          />
        } @else if (invoices.value()?.invoices; as list) {
          @if (list.length > 0) {
            <app-invoices-section [invoices]="list" />
          }
        }
        @if (running()?.plan && !running()?.cancelAtPeriodEnd && b.permissions.canManage) {
          <app-cancel-plan-section [billing]="b" (changed)="update($event)" />
        }
      }
    } @else {
      <app-loading />
    }

    @if (proposal(); as change) {
      <app-plan-change-dialog
        [change]="change"
        [listPrice]="listPriceOf(change)"
        (changed)="proposal.set(null); update($event)"
        (refused)="reload()"
        (closed)="proposal.set(null)"
      />
    }
  `,
})
export class BillingPage {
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

  private readonly readsInvoices = computed(
    () => this.loaded()?.permissions.canViewInvoices || undefined
  );
  readonly invoices = rxResource({
    params: () => this.readsInvoices(),
    stream: () => this.api.invoices(this.id),
  });
  /** Without it the plan just doesn't mention the next invoice. */
  readonly upcoming = rxResource({
    params: () => this.readsInvoices(),
    stream: () => this.api.upcomingInvoice(this.id).pipe(catchError(() => of(null))),
  });
  readonly customer = computed(() =>
    this.invoices.hasValue() ? (this.invoices.value().customer ?? null) : null
  );

  readonly proposal = signal<PlanChange | null>(null);
  readonly stripe = new StripeRedirect();
  readonly date = formatDate;
  readonly problem = errorMessage;

  /** What Stripe's page led to, from the address it came back on. */
  private readonly paid = (['checkout', 'credit'] as const).find(
    (kind) => this.query.get(kind) === 'success'
  );
  readonly notice = computed(() => {
    if (this.paid === 'credit') {
      return {
        ok: true,
        text: 'Payment received. The credit is added as soon as Stripe confirms it.',
      };
    }
    if (this.paid === 'checkout') {
      return {
        ok: true,
        text: this.running()?.entitled
          ? 'Payment received. The plan is active.'
          : 'Payment received. The plan shows here as soon as Stripe confirms it.',
      };
    }
    return [this.query.get('checkout'), this.query.get('credit')].includes('cancelled')
      ? { ok: false, text: 'Payment cancelled. Nothing was charged.' }
      : null;
  });

  constructor() {
    if (this.paid) this.awaitConfirmation(this.paid);
  }

  private awaitConfirmation(kind: 'checkout' | 'credit'): void {
    const waits = signal(CONFIRMATION_WAITS_MS);
    let creditBefore: number | null = null;
    const watch = effect((onCleanup) => {
      const billing = this.loaded();
      if (!billing || this.billing.isLoading()) return;
      const credit = Number(billing.creditUsd);
      creditBefore ??= credit;
      const [wait, ...later] = waits();
      if (kind === 'credit' ? credit > creditBefore : this.running()?.entitled) {
        watch.destroy();
        // Unless billing had it at once: then the invoices, read after it, had too.
        if (waits() !== CONFIRMATION_WAITS_MS) this.reloadInvoices();
        return;
      }
      if (!wait) return;
      const timer = setTimeout(() => {
        waits.set(later);
        this.billing.reload();
      }, wait);
      onCleanup(() => clearTimeout(timer));
    });
  }

  /** A section changed the billing: its invoices may have changed with it. */
  update(billing: Billing): void {
    this.billing.set(billing);
    this.reloadInvoices();
  }

  private reloadInvoices(): void {
    this.invoices.reload();
    this.upcoming.reload();
  }

  /** What the page shows was out of date. */
  reload(): void {
    this.billing.reload();
    this.pricing.reload();
  }

  portal(): Promise<void> {
    return this.stripe.open(this.api.portal(this.id));
  }

  listPriceOf({ request }: PlanChange): string | null {
    const billing = this.loaded();
    // Offers aren't priced here: their total comes with the quote.
    if (!billing || 'lookupKeys' in request) return null;
    const price = listPrice(this.prices(), billing.tier, request);
    return price === null ? null : formatPrice(String(price), this.prices()?.currency);
  }
}
