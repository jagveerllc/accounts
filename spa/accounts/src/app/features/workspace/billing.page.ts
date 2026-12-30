import { Component, computed, inject } from '@angular/core';
import { rxResource } from '@angular/core/rxjs-interop';
import { RouterLink } from '@angular/router';
import { errorMessage } from '@jagveerllc/platform/http';
import { formatDate } from '@jagveerllc/platform/i18n';
import { LoadErrorComponent } from '@jagveerllc/platform/ui';
import { catchError, of } from 'rxjs';
import { runningSubscription } from '@/core/billing/plans';
import { StripeRedirect } from '@/core/billing/stripe-redirect';
import { APP_CONFIG } from '@/core/config/app-config';
import { AccountsApi } from '@/core/services/accounts-api';
import { Billing } from '@/core/services/api.types';
import { IconComponent } from '@/shared/icon';
import { LoadingComponent } from '@/shared/loading';
import { CancelPlanSection } from './cancel-plan.section';
import { CreditSection } from './credit.section';
import { CurrentWorkspace } from './current-workspace';
import { InvoicesSection } from './invoices.section';
import { NextPaymentSection } from './next-payment.section';
import { OnDemandSection } from './on-demand.section';
import { StripeReturn } from './stripe-return';

/**
 * `/w/:workspace/billing`: what the workspace pays, how, until when, and what it has paid (saas-design.md 12.7). The
 * plan itself is on the Plans page. Owners change payment methods; Admins buy credit and set the spend limit; Members and Viewers read.
 */
@Component({
  selector: 'app-billing-page',
  imports: [
    CancelPlanSection,
    CreditSection,
    IconComponent,
    InvoicesSection,
    LoadErrorComponent,
    LoadingComponent,
    NextPaymentSection,
    OnDemandSection,
    RouterLink,
  ],
  template: `
    @if (notice; as n) {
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
          <p class="empty-title">Nothing to pay here</p>
          <p class="empty-text">Billing isn't set up on this server.</p>
        </div>
      } @else {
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
                }}; your plan is unchanged.
              } @else {
                It's being
                {{ duplicate.refunded ? 'cancelled' : 'refunded and cancelled' }} automatically;
                your plan is unchanged.
              }
            </p>
          </div>
        }

        <app-next-payment-section
          [billing]="b"
          [upcoming]="upcoming.value() ?? null"
          [customer]="customer()"
        />
        <app-credit-section [billing]="b" [pricing]="prices()" />
        @if (pricing.error() && b.permissions.canBuyCredit) {
          <app-load-error
            compact
            class="mt-6 block"
            message="We couldn’t load the prices of credit."
            (retry)="pricing.reload()"
          />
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
        @if (running()?.plan && b.permissions.canManage) {
          <app-cancel-plan-section [billing]="b" (changed)="update($event)" />
        }
        @if (marketplace && b.kind === 'personal') {
          <p class="mt-6 text-sm text-fg-3">
            What you bought from creators is under
            <a routerLink="/marketplace" class="link">Purchases</a>, with its receipts.
          </p>
        }
      }
    } @else {
      <app-loading />
    }
  `,
})
export class BillingPage {
  private readonly api = inject(AccountsApi);
  private readonly current = inject(CurrentWorkspace);
  readonly id = this.current.id()!;
  readonly marketplace = inject(APP_CONFIG).settings.marketplace;

  readonly billing = rxResource({ stream: () => this.api.billing(this.id) });
  /** For the credit packs. */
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
  /** Without it the page just doesn't say how much the next payment is. */
  readonly upcoming = rxResource({
    params: () => this.readsInvoices(),
    stream: () => this.api.upcomingInvoice(this.id).pipe(catchError(() => of(null))),
  });
  readonly customer = computed(() =>
    this.invoices.hasValue() ? (this.invoices.value().customer ?? null) : null
  );

  readonly stripe = new StripeRedirect();
  readonly date = formatDate;
  readonly problem = errorMessage;

  private readonly credit = new StripeReturn(
    'credit',
    this.billing,
    (now, before) => Number(now.creditUsd) > Number(before.creditUsd),
    () => this.reloadInvoices()
  );
  readonly notice = this.credit.paid
    ? { ok: true, text: 'Payment received. The credit is added as soon as Stripe confirms it.' }
    : this.credit.cancelled
      ? { ok: false, text: 'Payment cancelled. Nothing was charged.' }
      : null;

  /** A section changed the billing: its invoices may have changed with it. */
  update(billing: Billing): void {
    this.billing.set(billing);
    this.reloadInvoices();
  }

  private reloadInvoices(): void {
    this.invoices.reload();
    this.upcoming.reload();
  }

  portal(): Promise<void> {
    return this.stripe.open(this.api.portal(this.id));
  }
}
