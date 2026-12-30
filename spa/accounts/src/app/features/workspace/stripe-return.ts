import { ResourceRef, effect, inject, signal } from '@angular/core';
import { ActivatedRoute } from '@angular/router';
import { CONFIRMATION_WAITS_MS } from '@/core/billing/confirmation-waits';
import { Billing } from '@/core/services/api.types';

/**
 * What Stripe's page led to, from the address it came back on (`?checkout=success`, `?credit=cancelled`). After a payment
 * the billing is read again until it has what was paid for. Create it in an injection context.
 */
export class StripeReturn {
  readonly paid: boolean;
  readonly cancelled: boolean;

  /**
   * @param confirmed Whether the billing has what was paid for, compared with what the page first read.
   * @param arrived Called when it came later than the page did, because what follows from it is out of date.
   */
  constructor(
    kind: 'checkout' | 'credit',
    billing: ResourceRef<Billing | undefined>,
    confirmed: (now: Billing, before: Billing) => boolean,
    arrived: () => void = () => undefined
  ) {
    const result = inject(ActivatedRoute).snapshot.queryParamMap.get(kind);
    this.paid = result === 'success';
    this.cancelled = result === 'cancelled';
    if (!this.paid) return;
    const waits = signal(CONFIRMATION_WAITS_MS);
    let before: Billing | null = null;
    const watch = effect((onCleanup) => {
      if (!billing.hasValue() || billing.isLoading()) return;
      const now = billing.value();
      before ??= now;
      const [wait, ...later] = waits();
      if (confirmed(now, before)) {
        watch.destroy();
        if (waits() !== CONFIRMATION_WAITS_MS) arrived();
        return;
      }
      if (!wait) return;
      const timer = setTimeout(() => {
        waits.set(later);
        billing.reload();
      }, wait);
      onCleanup(() => clearTimeout(timer));
    });
  }
}
