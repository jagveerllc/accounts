import { Component, computed, inject, input, linkedSignal, output } from '@angular/core';
import { formatDate, formatMoney } from '@jagveerllc/platform/i18n';
import { APP_CONFIG } from '@/core/config/app-config';
import type { MarketplaceOrder, OrderSupportRequest } from '@/core/services/marketplace-api';
import { canViewSupport, OrderSupport } from './order-support';
import { describeTitle, isActive, titleLink } from './titles';

/** A payment of the buyer: what it was for, where to open it, and how to get the money back or help. */
@Component({
  selector: 'app-purchase-card',
  imports: [OrderSupport],
  host: { class: 'block' },
  template: `
    @let item = order();
    @let tip = item.kind === 'tip';
    <article class="card wrap-anywhere">
      <div class="flex flex-wrap items-baseline justify-between gap-x-4">
        <h3 class="card-title">{{ item.label }}</h3>
        @if (item.gross !== null) {
          <p class="font-medium tabular-nums">{{ money(item.gross, item.currency) }}</p>
        }
      </div>
      <p class="hint">
        {{ tip ? 'Tip' : about() }}
        @if (item.paid_at) {
          · {{ date(item.paid_at) }}
        }
      </p>
      @if (item.gross === null) {
        <p class="mt-2 text-sm">
          {{
            item.closed
              ? 'This checkout ended without a payment.'
              : 'Stripe hasn’t confirmed this payment yet.'
          }}
        </p>
      } @else {
        @for (line of status(); track line) {
          <p class="mt-2 text-sm">{{ line }}</p>
        }
        <div class="page-actions mt-3">
          @if (link(); as url) {
            <a class="btn btn-primary" [href]="url" rel="noreferrer">Open {{ item.label }}</a>
          }
          @if (item.receipt) {
            <button
              class="btn btn-secondary"
              type="button"
              [disabled]="busy()"
              (click)="receipt.emit()"
            >
              Receipt<span class="sr-only"> for {{ item.label }}, opens in a new tab</span>
            </button>
          }
          @if (refundable() && !confirming()) {
            <button
              class="btn btn-secondary"
              type="button"
              [disabled]="busy()"
              (click)="confirming.set(true)"
            >
              Request a refund
            </button>
          }
          @if (!confirming() && canViewSupport(item)) {
            <app-order-support
              class="contents"
              [order]="item"
              [busy]="busy()"
              (send)="help.emit($event)"
            />
          }
        </div>
        @if (refundable() && confirming()) {
          <div class="mt-3 border-t border-line pt-3 text-sm">
            <p>
              Ask for your {{ money(item.gross - item.refunded, item.currency) }} back?
              @if (!tip) {
                You can’t open {{ item.label }} any more once it is refunded.
              }
              @if (!guaranteed()) {
                The time for a full refund without a reason is over, so we look at your request
                first.
              }
            </p>
            <div class="page-actions mt-3">
              <button
                type="button"
                class="btn btn-primary"
                [disabled]="busy()"
                (click)="refund.emit()"
              >
                Send the request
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
          </div>
        }
        <details class="mt-3 text-sm">
          <summary class="cursor-pointer text-fg-2">Order number and terms</summary>
          @if (item.tax) {
            <p class="mt-2">
              {{ money(item.gross - item.tax, item.currency) }} and
              {{ money(item.tax, item.currency) }} sales tax
            </p>
          }
          @if (item.license) {
            <p class="mt-2">{{ item.license }}</p>
          }
          <p class="hint mt-2">
            Order {{ item.id }}
            @if (item.terms_version) {
              · Terms {{ item.terms_version }}
            }
            @if (item.version) {
              · Version {{ item.version }}
            }
          </p>
        </details>
      }
    </article>
  `,
})
export class PurchaseCard {
  readonly order = input.required<MarketplaceOrder>();
  readonly busy = input.required<boolean>();
  readonly receipt = output<void>();
  readonly refund = output<void>();
  readonly help = output<OrderSupportRequest>();
  private readonly products = inject(APP_CONFIG).settings.products;
  protected readonly canViewSupport = canViewSupport;
  protected readonly money = formatMoney;
  protected readonly date = formatDate;
  protected readonly confirming = linkedSignal({ source: this.order, computation: () => false });
  protected readonly about = computed(() => {
    const { product, artifact_type } = this.order();
    return describeTitle(this.products, product, artifact_type) || 'Purchase';
  });
  protected readonly link = computed(() => {
    const order = this.order();
    return order.kind === 'sale' && isActive(order)
      ? titleLink(this.products, order.product, order.resource, order.artifact_type)
      : null;
  });
  protected readonly refundable = computed(() => {
    const { refund_status, refund_requested_at, gross, refunded } = this.order();
    return (
      (refund_status == null || refund_status === 'available' || refund_status === 'disputed') &&
      !refund_requested_at &&
      gross != null &&
      refunded < gross
    );
  });
  /** Until when everything comes back without a question. Null where nothing promises that, or no longer. */
  private readonly deadline = computed(() => {
    const { license, paid_at, refund_days } = this.order();
    const end = license && refund_days ? Date.parse(paid_at ?? '') + refund_days * 86_400_000 : NaN;
    return end > Date.now() ? new Date(end) : null;
  });
  protected readonly guaranteed = computed(() => !this.order().license || !!this.deadline());
  protected readonly status = computed(() => {
    const order = this.order();
    const deadline = this.deadline();
    return [
      order.kind === 'sale' && !isActive(order) && 'You can’t open this any more.',
      this.returned(order),
      this.refundable() &&
        deadline &&
        `You can get a full refund until ${formatDate(deadline, 'dateTime')}.`,
    ].filter((line) => !!line);
  });

  private returned(order: MarketplaceOrder): string | null {
    const asked = order.refund_requested_at
      ? `You asked for a refund on ${formatDate(order.refund_requested_at)}. `
      : '';
    switch (order.refund_status) {
      case 'pending':
        return asked + 'Your refund is pending. We’ll let you know when it clears.';
      case 'disputed':
        return asked + 'There is a dispute on this payment. Check with your bank for updates.';
      case 'refunded':
        return 'You got the full amount back. Your bank can take 5 to 10 days to show it.';
      case 'chargeback':
        return 'Your bank took the full amount back for you, so no refund is due.';
      case 'reconciled':
        return 'The refund and your bank’s dispute together returned the full amount.';
      case 'requested':
        return (
          asked +
          (order.refund_guaranteed
            ? 'It is in time, so you get the full amount back once we have checked it.'
            : 'We are looking at it.')
        );
      case 'reopened':
        return (
          'We are looking at your refund again. ' +
          (order.refund_guaranteed
            ? 'You still get the full amount back, and don’t need to ask again.'
            : 'You don’t need to ask again.')
        );
      case 'resolved':
        return (
          asked + 'We answered it by email. If something is new, write to us with the order number.'
        );
    }
    const back = order.remedy_total ?? order.refunded;
    return back ? `You got ${formatMoney(back, order.currency)} back.` : asked.trim() || null;
  }
}
