import { Component, computed, inject, input } from '@angular/core';
import { StripeRedirect } from '@/core/billing/stripe-redirect';
import { formatUsd } from '@/core/format';
import { AccountsApi } from '@/core/services/accounts-api';
import { Billing, BillingCustomer, Pricing } from '@/core/services/api.types';
import { CurrentWorkspace } from './current-workspace';

/** Prepaid credit, and the way to the payment methods and billing details Stripe keeps. */
@Component({
  selector: 'app-payments-section',
  template: `
    <section class="card mt-6" aria-labelledby="payments-title">
      <h2 id="payments-title" class="section-title">Credit and payments</h2>
      <div class="mt-3 flex flex-wrap items-end justify-between gap-4">
        <div>
          <p class="stat-value mt-0" data-testid="credit">{{ usd(billing().creditUsd) }}</p>
          <p class="text-xs text-fg-3">credit, carries over between periods</p>
        </div>
        @if (packs().length > 0) {
          <div class="flex flex-wrap gap-2">
            @for (pack of packs(); track pack.key) {
              <button
                type="button"
                class="btn btn-sm btn-secondary"
                [disabled]="stripe.busy()"
                (click)="buy(pack.key)"
                [attr.data-testid]="'buy-' + pack.key"
              >
                Buy {{ usd(pack.creditUsd) }}
              </button>
            }
          </div>
        }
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
              Payment methods, billing details and invoices are kept by Stripe.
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
export class PaymentsSection {
  private readonly api = inject(AccountsApi);
  private readonly current = inject(CurrentWorkspace);

  readonly billing = input.required<Billing>();
  readonly pricing = input<Pricing | null>(null);
  readonly customer = input<BillingCustomer | null>(null);
  readonly packs = computed(() =>
    this.billing().permissions.canBuyCredit
      ? (this.pricing()?.creditPacks.filter((pack) => pack.available) ?? [])
      : []
  );
  readonly stripe = new StripeRedirect();
  readonly usd = formatUsd;

  buy(pack: string): Promise<void> {
    return this.stripe.open(this.api.buyCredit(this.current.id()!, pack));
  }

  portal(): Promise<void> {
    return this.stripe.open(this.api.portal(this.current.id()!));
  }
}
