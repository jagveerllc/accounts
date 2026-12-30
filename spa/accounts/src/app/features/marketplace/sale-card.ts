import { Component, input } from '@angular/core';
import { formatDate, formatMoney } from '@jagveerllc/platform/i18n';
import type { MarketplaceOrder } from '@/core/services/marketplace-api';

/** A sale or tip as its creator sees it: what is theirs, what was taken off, and when it is paid. */
@Component({
  selector: 'app-sale-card',
  host: { class: 'block' },
  template: `
    @let item = order();
    <article class="card wrap-anywhere">
      <div class="flex flex-wrap items-baseline justify-between gap-x-4">
        <h3 class="card-title">{{ item.label }}</h3>
        <p class="font-medium tabular-nums">You earn {{ money(item.payable, item.currency) }}</p>
      </div>
      <p class="hint">{{ item.kind === 'tip' ? 'Tip' : 'Sale' }} · {{ date(item.paid_at) }}</p>
      <p class="mt-2 text-sm">
        {{ money((item.gross ?? 0) - (item.tax ?? 0), item.currency) }} paid
        @if (item.platform_fee) {
          − {{ money(item.platform_fee, item.currency) }} platform fee
        }
        @if (item.processing_fee) {
          − {{ money(item.processing_fee, item.balance_currency || item.currency) }} card fee
        }
      </p>
      @if (item.refunded) {
        <p class="mt-2 text-sm">
          {{
            item.refunded === item.gross
              ? 'The buyer got a full refund.'
              : money(item.refunded, item.currency) + ' went back to the buyer.'
          }}
        </p>
      }
      @if (item.review) {
        <p class="mt-2 text-sm">On hold while we look at this payment.</p>
      } @else if (item.payable > item.transferred) {
        <p class="hint mt-2">Ready for your payout account on {{ date(item.release_at) }}.</p>
      } @else if (item.transferred) {
        <p class="hint mt-2">Sent to your payout account.</p>
      }
      @if (item.support_notice === 'open') {
        <p class="hint mt-2">The buyer has asked us for help with this order.</p>
      } @else if (item.support_notice === 'closed') {
        <p class="hint mt-2">The buyer asked us for help with this order. That is settled.</p>
      }
    </article>
  `,
})
export class SaleCard {
  readonly order = input.required<MarketplaceOrder>();
  protected readonly money = formatMoney;
  protected readonly date = formatDate;
}
