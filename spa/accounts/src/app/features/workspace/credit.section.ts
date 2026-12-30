import { Component, computed, inject, input } from '@angular/core';
import { StripeRedirect } from '@/core/billing/stripe-redirect';
import { formatUsd } from '@/core/format';
import { AccountsApi } from '@/core/services/accounts-api';
import { Billing, Pricing } from '@/core/services/api.types';
import { CurrentWorkspace } from './current-workspace';

/** Prepaid credit: what is left, and more of it. */
@Component({
  selector: 'app-credit-section',
  template: `
    <section class="card mt-6" aria-labelledby="credit-title">
      <h2 id="credit-title" class="section-title">Credit</h2>
      <div class="mt-3 flex flex-wrap items-end justify-between gap-4">
        <div>
          <p class="stat-value mt-0" data-testid="credit">{{ usd(billing().creditUsd) }}</p>
          <p class="text-sm text-fg-2">
            Prepaid, used after the included usage. It doesn't expire.
          </p>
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
      @if (stripe.message(); as message) {
        <p class="field-error" role="alert">{{ message }}</p>
      }
    </section>
  `,
})
export class CreditSection {
  private readonly api = inject(AccountsApi);
  private readonly current = inject(CurrentWorkspace);

  readonly billing = input.required<Billing>();
  readonly pricing = input<Pricing | null>(null);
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
}
