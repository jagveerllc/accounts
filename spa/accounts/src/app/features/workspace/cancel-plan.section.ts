import { Component, computed, inject, input, output } from '@angular/core';
import { ConfirmDialogComponent, ToastService } from '@jagveerllc/platform/ui';
import { RouterLink } from '@angular/router';
import { firstValueFrom } from 'rxjs';
import { OneAtATime } from '@/core/one-at-a-time';
import { Confirmation } from '@/core/confirmation';
import { formatDate } from '@jagveerllc/platform/i18n';
import { AccountsApi } from '@/core/services/accounts-api';
import { Billing } from '@/core/services/api.types';
import { CurrentWorkspace } from './current-workspace';

/** Ends the subscription at its period end, after asking, and lets it go on until then. */
@Component({
  selector: 'app-cancel-plan-section',
  imports: [ConfirmDialogComponent, RouterLink],
  template: `
    @if (billing().subscription?.cancelAtPeriodEnd) {
      <section class="card mt-6" aria-labelledby="cancel-title" data-testid="cancelling">
        <h2 id="cancel-title" class="section-title">The subscription is cancelled</h2>
        <p class="mt-1 text-sm text-fg-2">
          It ends on {{ periodEnd() }}; then this workspace is on Free. Until then it can go on as
          before.
        </p>
        <button
          type="button"
          class="btn btn-secondary mt-4"
          [disabled]="resuming.busy()"
          (click)="resume()"
          data-testid="resume"
        >
          Resume
        </button>
        @if (resuming.message(); as message) {
          <p class="field-error" role="alert">{{ message }}</p>
        }
      </section>
    } @else {
      <section class="card mt-6 border-danger-fg/25" aria-labelledby="cancel-title">
        <h2 id="cancel-title" class="section-title">Cancel the subscription</h2>
        <p class="mt-1 text-sm text-fg-2">
          The plan stays until {{ periodEnd() }}; then this workspace is on Free. You can resume
          until then. To drop one app or some seats,
          <a routerLink="../plans" class="link">change the plan</a> instead.
        </p>
        <button
          type="button"
          class="btn btn-danger-subtle mt-4"
          (click)="cancelling.ask(true)"
          data-testid="cancel-subscription"
        >
          Cancel at the period end
        </button>
      </section>
    }
    @if (cancelling.target()) {
      <app-confirm-dialog
        class="wrap-anywhere"
        [title]="'Cancel the subscription for ' + current.label() + '?'"
        [message]="
          'The plan stays until ' +
          periodEnd() +
          ', then switches to Free. You can resume until then.'
        "
        confirmLabel="Cancel at the period end"
        cancelLabel="Keep the plan"
        [busy]="cancelling.busy()"
        [error]="cancelling.error()"
        (confirmed)="cancel()"
        (cancelled)="cancelling.cancel()"
      />
    }
  `,
})
export class CancelPlanSection {
  private readonly api = inject(AccountsApi);
  private readonly toast = inject(ToastService);
  readonly current = inject(CurrentWorkspace);

  readonly billing = input.required<Billing>();
  readonly changed = output<Billing>();
  readonly periodEnd = computed(() => formatDate(this.billing().subscription?.currentPeriodEnd));
  readonly cancelling = new Confirmation();
  readonly resuming = new OneAtATime();

  async cancel(): Promise<void> {
    await this.cancelling.confirm(async () => {
      const billing = await firstValueFrom(this.api.cancelSubscription(this.current.id()!));
      this.toast.success('The subscription ends at the period end.');
      this.changed.emit(billing);
    });
  }

  async resume(): Promise<void> {
    await this.resuming.run(async () => {
      const billing = await firstValueFrom(this.api.resumeSubscription(this.current.id()!));
      this.toast.success('The subscription continues.');
      this.changed.emit(billing);
    });
  }
}
