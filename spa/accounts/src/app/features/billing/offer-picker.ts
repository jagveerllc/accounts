import { Component, computed, input, linkedSignal, output } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { Billing, OfferRequest, Plan, PlanPrice, Pricing } from '@/core/services/api.types';
import {
  coverage,
  formatPrice,
  intervalLabel,
  offerName,
  priceUnit,
  selectionProblem,
} from '@/core/billing/plans';

/** Edit the whole renewal set together. Only a server preview can reach the confirmation dialog. */
@Component({
  selector: 'app-offer-picker',
  imports: [FormsModule],
  template: `
    @if (billing().permissions.canManage) {
      <fieldset class="mt-4">
        <legend class="label">Plans for the next subscription period</legend>
        <p class="hint">
          Start with the current selection or choose a replacement. Review the price and effective
          date before confirming.
        </p>
        @for (price of options(); track price.lookupKey) {
          <label class="mt-3 flex items-start gap-3 rounded-lg border border-line p-3">
            <input
              type="checkbox"
              class="mt-1"
              [checked]="keys().includes(price.lookupKey)"
              [attr.data-offer]="price.lookupKey"
              (change)="toggle(price.lookupKey)"
            />
            <span class="min-w-0 text-sm">
              <span class="block font-medium wrap-anywhere text-fg"
                >{{ name(price) }} · {{ interval(price.interval) }}</span
              >
              @if (coverage(pricing(), price); as includes) {
                <span class="block wrap-anywhere text-fg-2">{{ includes }}</span>
              }
              <span class="block text-fg-2"
                >{{ money(price.unitAmount, price.currency) }} {{ unit(price) }}</span
              >
              @if (price.lookupKey === suggested()) {
                <span class="block font-medium text-accent-fg">Selected at checkout</span>
              }
            </span>
          </label>
        }
        @for (key of unavailable(); track key) {
          <p class="notice notice-warning mt-3 flex-wrap">
            {{ itemName(key) }} is no longer sold. You can keep your subscription unchanged.
            <button type="button" class="link" (click)="toggle(key)">
              Remove from proposed plan
            </button>
          </p>
        }
      </fieldset>
    }
    @if (usesSeats()) {
      <div class="field mt-4">
        <label class="label" for="offer-seats">Seats across these plans</label>
        <input
          id="offer-seats"
          class="input w-32"
          type="number"
          [min]="minSeats()"
          max="10000"
          [ngModel]="seats()"
          (ngModelChange)="seats.set($event)"
        />
        <p class="hint">{{ billing().billableMembers }} in use.</p>
      </div>
    }
    @if (problem(); as message) {
      <p role="status" class="hint mt-3">{{ message }}</p>
    }
    <button
      type="button"
      class="btn btn-secondary mt-4"
      data-testid="review-offers"
      [disabled]="!!problem() || !changed()"
      (click)="review()"
    >
      Review changes
    </button>
  `,
})
export class OfferPicker {
  readonly pricing = input.required<Pricing>();
  readonly billing = input.required<Billing>();
  readonly renewal = input.required<Plan>();
  readonly suggested = input<string | null>(null);
  readonly proposal = output<OfferRequest>();
  readonly name = offerName;
  readonly coverage = coverage;
  readonly interval = intervalLabel;
  readonly money = formatPrice;
  readonly unit = priceUnit;

  readonly options = computed(() =>
    this.pricing().plans.filter(
      (price) => price.workspaceKind === this.billing().kind && price.available && !price.retired
    )
  );
  readonly keys = linkedSignal(() => this.renewal().items.map((item) => item.lookupKey));
  readonly seats = linkedSignal(() => this.renewal().seats);
  readonly unavailable = computed(() =>
    this.keys().filter((key) => !this.options().some((p) => p.lookupKey === key))
  );
  readonly selected = computed(() =>
    this.options().filter((p) => this.keys().includes(p.lookupKey))
  );
  readonly usesSeats = computed(() => this.selected().some((p) => p.perSeat));
  readonly minSeats = computed(() =>
    Math.max(
      1,
      this.billing().billableMembers,
      this.billing().permissions.canManage ? 1 : this.renewal().seats + 1
    )
  );
  readonly changed = computed(() => {
    const previous = this.renewal().items;
    return (
      this.keys().length !== previous.length ||
      previous.some((item) => !this.keys().includes(item.lookupKey)) ||
      (this.usesSeats() && this.seats() !== this.renewal().seats)
    );
  });
  readonly problem = computed(() => {
    const problem = selectionProblem(this.pricing(), this.billing().kind, this.keys());
    if (problem) return problem;
    if (!this.billing().permissions.canManage && !this.usesSeats())
      return 'Ask an Owner to change this plan.';
    if (
      this.usesSeats() &&
      (!Number.isInteger(this.seats()) || this.seats() < this.minSeats() || this.seats() > 10000)
    ) {
      return 'Enter a whole number of seats from ' + this.minSeats() + ' to 10,000.';
    }
    return null;
  });

  itemName(key: string): string {
    return this.renewal().items.find((item) => item.lookupKey === key)?.productName ?? key;
  }

  toggle(key: string): void {
    if (!this.billing().permissions.canManage) return;
    this.keys.update((keys) =>
      keys.includes(key) ? keys.filter((k) => k !== key) : [...keys, key]
    );
  }

  review(): void {
    if (!this.changed() || this.problem()) return;
    this.proposal.emit({
      lookupKeys: [...this.keys()].sort(),
      catalogRevision: this.pricing().catalogRevision,
      interval: this.selected()[0].interval,
      ...(this.usesSeats() ? { seats: this.seats() } : {}),
    });
  }
}
