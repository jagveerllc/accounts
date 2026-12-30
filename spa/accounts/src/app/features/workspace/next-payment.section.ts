import { Component, computed, inject, input } from '@angular/core';
import { RouterLink } from '@angular/router';
import { formatDate } from '@jagveerllc/platform/i18n';
import { formatPrice, plansLink, runningSubscription } from '@/core/billing/plans';
import { StripeRedirect } from '@/core/billing/stripe-redirect';
import { AccountsApi } from '@/core/services/accounts-api';
import { Billing, BillingCustomer, UpcomingInvoice } from '@/core/services/api.types';
import { CurrentWorkspace } from './current-workspace';

/** What is charged next and when, and the way to the payment methods and billing details that Stripe keeps. */
@Component({
  selector: 'app-next-payment-section',
  imports: [RouterLink],
  template: `
    <section class="card" aria-labelledby="payment-title">
      <h2 id="payment-title" class="section-title">Next payment</h2>
      <div class="mt-3 flex flex-wrap items-end justify-between gap-4">
        <div class="min-w-0">
          @if (amount(); as total) {
            <p class="stat-value mt-0" data-testid="next-invoice">{{ total }}</p>
          }
          <p class="text-sm text-fg-2" data-testid="next-payment">{{ explanation() }}</p>
        </div>
        <a routerLink="../plans" class="btn btn-sm btn-secondary" data-testid="see-plans">{{
          plansLink(billing())
        }}</a>
      </div>
      @if (billing().hasCustomer && (billing().permissions.canManage || customer()?.email)) {
        <div class="divider my-5"></div>
        <div class="flex flex-wrap items-center justify-between gap-3">
          <div class="text-sm text-fg-2">
            @if (customer()?.email; as email) {
              <p data-testid="billing-email">
                Invoices and receipts go to <span class="text-fg">{{ email }}</span>{{
                  customer()?.name ? ', for ' + customer()?.name : ''
                }}.
              </p>
            }
            <p>
              Stripe keeps the payment methods and billing details.
              @if (billing().permissions.canManage) {
                Change the billing name and email under Manage payments.
              }
            </p>
          </div>
          @if (billing().permissions.canManage) {
            <button
              type="button"
              class="btn btn-secondary"
              [disabled]="stripe.busy()"
              (click)="portal()"
              data-testid="portal"
            >
              Manage payments
            </button>
          }
        </div>
      }
      @if (stripe.message(); as message) {
        <p class="field-error" role="alert">{{ message }}</p>
      }
    </section>
  `,
})
export class NextPaymentSection {
  private readonly api = inject(AccountsApi);
  private readonly current = inject(CurrentWorkspace);

  readonly billing = input.required<Billing>();
  readonly upcoming = input<UpcomingInvoice | null>(null);
  readonly customer = input<BillingCustomer | null>(null);

  readonly running = computed(() => runningSubscription(this.billing().subscription));
  readonly stripe = new StripeRedirect();
  readonly plansLink = plansLink;
  readonly amount = computed(() => {
    const invoice = this.upcoming();
    const running = this.running();
    // Beside "an invoice is unpaid" it would look like the amount of that invoice.
    if (!running?.plan || running.pastDue || running.cancelAtPeriodEnd) return null;
    return invoice?.exists ? formatPrice(invoice.amountDue, invoice.currency) : null;
  });
  readonly explanation = computed(() => {
    const running = this.running();
    if (!running?.plan) return 'Nothing to pay. This workspace is on Free.';
    const label = (running.pending ?? running.plan).label;
    const end = formatDate(running.currentPeriodEnd);
    if (running.cancelAtPeriodEnd) {
      return `${running.plan.label} ends on ${end}. Nothing is charged for it after that.`;
    }
    if (running.pastDue) return `${running.plan.label}: an invoice is unpaid.`;
    return this.amount()
      ? `On ${formatDate(this.upcoming()?.nextPaymentAt ?? running.currentPeriodEnd)}, for ${label}.`
      : `${label} renews on ${end}.`;
  });

  portal(): Promise<void> {
    return this.stripe.open(this.api.portal(this.current.id()!));
  }
}
