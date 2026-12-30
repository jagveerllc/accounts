import { Component, input, linkedSignal, output } from '@angular/core';
import { formatDate, formatMoney } from '@jagveerllc/platform/i18n';
import type { MarketplaceOrder } from '@/core/services/marketplace-api';

/** Something the buyer pays for every month or year, and the way to end it. */
@Component({
  selector: 'app-membership-card',
  host: { class: 'block' },
  template: `
    @let item = order();
    <article class="card wrap-anywhere">
      <h3 class="card-title">{{ item.label }}</h3>
      <p class="mt-2 text-sm">
        @if (item.gross === null) {
          Stripe hasn’t confirmed the first payment yet.
        } @else {
          {{ money(item.gross, item.currency) }}
          {{ item.kind === 'yearly' ? 'per year' : 'per month' }}.
        }
        @if (item.ending) {
          Cancelled.
          {{ item.valid_until ? 'You have it until ' + date(item.valid_until) + '.' : '' }}
        } @else if (item.valid_until) {
          Renews on {{ date(item.valid_until) }}.
        }
      </p>
      @if (!item.ending) {
        @if (confirming()) {
          <p class="mt-3 text-sm">
            Cancel {{ item.label }}?
            {{
              item.valid_until
                ? 'You keep it until ' + date(item.valid_until) + ', and pay nothing after that.'
                : 'You keep it for the time you have paid for.'
            }}
          </p>
          <div class="page-actions mt-3">
            <button
              type="button"
              class="btn btn-primary"
              [disabled]="busy()"
              (click)="cancelled.emit()"
            >
              Yes, cancel it
            </button>
            <button
              type="button"
              class="btn btn-secondary"
              [disabled]="busy()"
              (click)="confirming.set(false)"
            >
              Keep it
            </button>
          </div>
        } @else {
          <button
            type="button"
            class="btn btn-secondary mt-3"
            [disabled]="busy()"
            (click)="confirming.set(true)"
          >
            Cancel membership
          </button>
        }
      }
    </article>
  `,
})
export class MembershipCard {
  readonly order = input.required<MarketplaceOrder>();
  readonly busy = input.required<boolean>();
  readonly cancelled = output<void>();
  protected readonly money = formatMoney;
  protected readonly date = formatDate;
  protected readonly confirming = linkedSignal({ source: this.order, computation: () => false });
}
