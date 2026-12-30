import { Component, computed, input, linkedSignal, output } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { PlanChange } from '@/core/billing/plan-choices';
import { renewalPlan, requestOf, runningSubscription, withSeats } from '@/core/billing/plans';
import { Billing } from '@/core/services/api.types';

/** How many people a Team's plan is for. Proposed here; the plan change dialog shows the price before anything happens. */
@Component({
  selector: 'app-seats-section',
  imports: [FormsModule],
  template: `
    <section class="card mt-6" aria-labelledby="seats-title">
      <h2 id="seats-title" class="section-title">Seats</h2>
      <form class="mt-4 flex flex-wrap items-end gap-3" (ngSubmit)="propose()">
        <div>
          <label class="label" for="seats-input">Seats in the plan</label>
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
        More seats start now and add their included usage. You pay for the rest of the period.
        {{
          billing().permissions.canManage
            ? 'Fewer seats take effect at the renewal.'
            : 'Admins add up to 25 seats at a time and 100 in all; Owners do the rest.'
        }}
      </p>
    </section>
  `,
})
export class SeatsSection {
  readonly billing = input.required<Billing>();
  readonly proposed = output<PlanChange>();

  /** What the subscription renews into: changes start from it. */
  private readonly renewal = computed(() =>
    renewalPlan(runningSubscription(this.billing().subscription))!
  );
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

  propose(): void {
    const seats = this.newSeats();
    if (seats === null) return;
    this.proposed.emit({
      title: `Change to ${seats} ${seats === 1 ? 'seat' : 'seats'}`,
      request: withSeats(requestOf(this.renewal()), seats),
    });
  }
}
