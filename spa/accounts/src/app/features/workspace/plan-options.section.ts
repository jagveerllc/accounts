import { Component, computed, effect, inject, input, linkedSignal, output } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { ActivatedRoute } from '@angular/router';
import {
  ALL_APPS,
  findPrice,
  intervalLabel,
  renewalPlan,
  requestOf,
  runningSubscription,
  usesOfferPicker,
  withAllApps,
  withInterval,
  withProduct,
  withProducts,
  withSeats,
  withoutProduct,
} from '@/core/billing/plans';
import { Billing, BillingInterval, Pricing } from '@/core/services/api.types';
import { OfferPicker } from '@/features/billing/offer-picker';
import { PlanChange } from './plan-change.dialog';

/**
 * The ways to change a running plan: seats, products and billing interval, or a new set of offers. Every one is only
 * proposed here; the plan change dialog shows the price before anything happens.
 */
@Component({
  selector: 'app-plan-options-section',
  imports: [FormsModule, OfferPicker],
  template: `
    <section class="card mt-6" aria-labelledby="change-title">
      <h2 id="change-title" class="section-title">Change the plan</h2>
      @if (blocked(); as reason) {
        <p class="mt-1 text-sm text-fg-2">{{ reason }}</p>
      } @else if (offers()) {
        <app-offer-picker
          [billing]="billing()"
          [pricing]="pricing()"
          [renewal]="renewal()"
          [suggested]="suggestedOffer"
          (proposal)="proposed.emit({ title: 'Review your plan', request: $event })"
        />
      } @else {
        <p class="mt-1 text-sm text-fg-2">
          Additions, All Apps and Yearly start now and are prorated. Removals, leaving All Apps and
          Monthly start at renewal. You see the price before anything changes.
        </p>
        @if (renewal().tier === 'team') {
          <form class="mt-5 flex flex-wrap items-end gap-3" (ngSubmit)="proposeSeats()">
            <div>
              <label class="label" for="seats-input">Seats</label>
              <input
                id="seats-input"
                name="seats"
                type="number"
                class="input w-28"
                aria-describedby="seats-hint"
                [min]="minSeats()"
                max="10000"
                [(ngModel)]="seats"
              />
            </div>
            <button type="submit" class="btn btn-secondary" [disabled]="!newSeats()">
              Update seats
            </button>
          </form>
          <p id="seats-hint" class="hint">
            More seats are charged now, prorated, and add their included usage for the rest of the
            period.
            {{
              billing().permissions.canManage
                ? 'Fewer seats take effect at renewal.'
                : 'Admins add up to 25 seats at a time and 100 in all; Owners do the rest.'
            }}
          </p>
        }
        @if (billing().permissions.canManage) {
          <div class="mt-5">
            <p id="products-label" class="label">Products and billing interval</p>
            <div class="flex flex-wrap gap-2" role="group" aria-labelledby="products-label">
              @for (option of options(); track option.title) {
                <button
                  type="button"
                  class="btn btn-sm btn-secondary"
                  (click)="proposed.emit(option)"
                >
                  {{ option.title }}
                </button>
              }
            </div>
          </div>
        }
      }
    </section>
  `,
})
export class PlanOptionsSection {
  private readonly query = inject(ActivatedRoute).snapshot.queryParamMap;

  readonly billing = input.required<Billing>();
  readonly pricing = input.required<Pricing>();
  readonly proposed = output<PlanChange>();

  readonly subscription = computed(() => runningSubscription(this.billing().subscription)!);
  /** What the subscription renews into: changes start from it. */
  readonly renewal = computed(() => renewalPlan(this.subscription())!);
  readonly offers = computed(() => usesOfferPicker(this.pricing()));
  /** The offer a person who already has a plan chose at checkout. */
  readonly suggestedOffer = this.query.get('offer');
  readonly blocked = computed(() => {
    const { status, cancelAtPeriodEnd } = this.subscription();
    if (status !== 'active' && status !== 'trialing') {
      return 'Pay the open invoice before changing the plan.';
    }
    return cancelAtPeriodEnd ? 'Resume the subscription to change it.' : null;
  });

  private readonly renewalSeats = computed(() => this.renewal().seats);
  readonly seats = linkedSignal<number | null>(() => this.renewalSeats());
  readonly minSeats = computed(() =>
    this.billing().permissions.canManage
      ? Math.max(1, this.billing().billableMembers)
      : this.renewalSeats() + 1
  );
  /** The seats asked for, when they are a change this person can make. */
  readonly newSeats = computed(() => {
    const seats = this.seats();
    return seats !== null &&
      Number.isInteger(seats) &&
      seats !== this.renewalSeats() &&
      seats >= this.minSeats() &&
      seats <= 10_000
      ? seats
      : null;
  });

  /** What an Owner can switch to with one click, from what is sold. */
  readonly options = computed<PlanChange[]>(() => {
    const plan = this.renewal();
    const base = requestOf(plan);
    const sold = this.pricing().products.filter((product) => this.sold(product.key));
    const options: PlanChange[] = [];
    if (plan.allApps) {
      for (const { key, name } of sold) {
        options.push({ title: `Switch to ${name} only`, request: withProducts(base, [key]) });
      }
    } else {
      for (const { key } of sold.filter((product) => !plan.products.includes(product.key))) {
        options.push(this.addition(key));
      }
      if (plan.products.length > 1) {
        for (const key of plan.products) {
          options.push({ title: `Remove ${this.name(key)}`, request: withoutProduct(base, key) });
        }
      }
      if (this.sold(ALL_APPS)) options.push(this.addition(ALL_APPS));
    }
    const other = withInterval(base, plan.interval === 'yearly' ? 'monthly' : 'yearly');
    if (other.products.every((product) => this.sold(product, other.interval))) {
      options.push({ title: `Switch to ${intervalLabel(other.interval)}`, request: other });
    }
    return options;
  });

  constructor() {
    // An app's "add this product" link opens the review once.
    let wanted = this.query.get('add');
    effect(() => {
      const { canManage } = this.billing().permissions;
      if (wanted && canManage && !this.blocked() && !this.offers() && this.sold(wanted)) {
        this.proposed.emit(this.addition(wanted));
      }
      wanted = null;
    });
  }

  proposeSeats(): void {
    const seats = this.newSeats();
    if (seats === null) return;
    this.proposed.emit({
      title: `Change to ${seats} ${seats === 1 ? 'seat' : 'seats'}`,
      request: withSeats(requestOf(this.renewal()), seats),
    });
  }

  private addition(product: string): PlanChange {
    const base = requestOf(this.renewal());
    return product === ALL_APPS
      ? { title: 'Switch to All Apps', request: withAllApps(base) }
      : { title: `Add ${this.name(product)}`, request: withProduct(base, product) };
  }

  private sold(product: string, interval: BillingInterval = this.renewal().interval): boolean {
    return !!findPrice(this.pricing(), product, this.billing().tier, interval)?.available;
  }

  private name(product: string): string {
    return this.pricing().products.find((p) => p.key === product)?.name ?? product;
  }
}
