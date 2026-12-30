import { Component, computed, input } from '@angular/core';
import type { CreatorProgram, MarketplaceStore } from '@/core/services/marketplace-api';

/** The way to being paid. Apps with creators' sales show the same steps beside the price of a title. */
const STEPS = ['Apply as a seller', 'Wait for the review', 'Set up your payouts'];

/** How far somebody is who wants to sell. Gone once nothing is missing, or when selling was stopped. */
@Component({
  selector: 'app-seller-steps',
  template: `
    @if (steps(); as steps) {
      <ol
        class="mb-6 flex flex-wrap gap-x-6 gap-y-2 text-sm"
        aria-label="Before anyone can pay you"
        data-testid="seller-steps"
      >
        @for (step of steps; track step.name; let number = $index) {
          <li class="flex items-center gap-2" [attr.aria-current]="step.now ? 'step' : null">
            <span
              class="grid size-6 flex-none place-items-center rounded-full border text-xs font-semibold"
              [class]="
                step.done
                  ? 'border-success-fg text-success-fg'
                  : step.now
                    ? 'border-accent-fg text-accent-fg'
                    : 'border-line text-fg-3'
              "
              aria-hidden="true"
              >{{ step.done ? '✓' : number + 1 }}</span
            >
            <span [class]="step.now ? 'font-medium text-fg' : 'text-fg-2'">{{ step.name }}</span>
            @if (step.done) {
              <span class="sr-only">, done</span>
            }
          </li>
        }
      </ol>
    }
  `,
})
export class SellerSteps {
  readonly program = input.required<CreatorProgram>();
  readonly payouts = input<MarketplaceStore['payoutStatus']>();
  protected readonly steps = computed(() => {
    const { application, terms } = this.program();
    const payouts = this.payouts();
    if (application?.status === 'suspended' || payouts === 'suspended') return null;
    // Stripe doesn't answer: the last step may be done already.
    if (payouts === 'unavailable') return null;
    const current =
      !application || application.status === 'declined' || application.terms !== terms;
    const now = current ? 0 : application.status === 'pending' ? 1 : payouts === 'ready' ? 3 : 2;
    return now === STEPS.length
      ? null
      : STEPS.map((name, index) => ({ name, done: index < now, now: index === now }));
  });
}
