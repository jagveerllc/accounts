import { Component, computed, inject, input, output } from '@angular/core';
import { rxResource } from '@angular/core/rxjs-interop';
import { errorMessage } from '@jagveerllc/platform/http';
import { Dialog, LoadErrorComponent, ToastService } from '@jagveerllc/platform/ui';
import { firstValueFrom } from 'rxjs';
import { formatPrice } from '@/core/billing/plans';
import { formatDate } from '@jagveerllc/platform/i18n';
import { OneAtATime } from '@/core/one-at-a-time';
import { AccountsApi } from '@/core/services/accounts-api';
import { Billing, OfferRequest, PlanRequest } from '@/core/services/api.types';
import { CurrentWorkspace } from './current-workspace';

/** A plan change to review, and what the dialog calls it. */
export interface PlanChange {
  title: string;
  request: PlanRequest | OfferRequest;
}

/**
 * Reviews one plan change: the server's quote for it, and the button that accepts exactly that quote. A refused
 * change is quoted again, because a quote stands for one price at one moment.
 */
@Component({
  selector: 'app-plan-change-dialog',
  imports: [Dialog, LoadErrorComponent],
  template: `
    <app-dialog
      [heading]="change().title"
      [detail]="current.label() + ' · review the change'"
      [busy]="requests.busy()"
      testId="proposal"
      (closed)="closed.emit()"
    >
      <div class="dialog-body text-sm text-fg-2">
        @if (requests.message(); as message) {
          <p class="field-error mt-0 mb-3" role="alert">{{ message }}</p>
        }
        @if (quote.isLoading()) {
          <p class="flex items-center gap-2" role="status">
            <span class="spinner spinner-sm text-accent-fg" aria-hidden="true"></span> Working out
            the price…
          </p>
        } @else if (offer(); as preview) {
          @if (preview.when === 'now') {
            <p class="text-fg">{{ preview.target?.label }}</p>
            <p class="mt-1">
              Estimated due now
              <span class="font-medium text-fg tabular-nums" data-testid="due-now">{{
                money(preview.amountDueNow, preview.currency)
              }}</span>
            </p>
            @if (preview.proration !== null) {
              <p class="mt-1">
                Includes a prorated adjustment of
                <span data-testid="prorated">{{
                  money(preview.proration, preview.currency)
                }}</span>.
              </p>
            }
          } @else if (preview.when === 'renewal') {
            <p class="text-fg">{{ preview.target?.label }}</p>
            <p class="mt-1">
              From {{ date(preview.effectiveAt) }}.
              @if (preview.nextInvoice) {
                Estimated next invoice {{ money(preview.nextInvoice, preview.currency) }}.
              }
              Nothing changes until then.
            </p>
          } @else {
            <p>That's the current plan.</p>
          }
        } @else {
          <app-load-error compact [message]="quoteProblem()" (retry)="quote.reload()" />
        }
        @if (listPrice(); as list) {
          <p class="hint">
            List price after the change: {{ list }} per
            {{ change().request.interval === 'yearly' ? 'year' : 'month' }}.
          </p>
        }
      </div>
      <div class="dialog-footer">
        <button
          type="button"
          class="btn btn-ghost"
          (click)="closed.emit()"
          [disabled]="requests.busy()"
          autofocus
        >
          Cancel
        </button>
        @if (offer(); as preview) {
          @if (preview.when !== 'none') {
            <button
              type="button"
              class="btn btn-primary"
              [disabled]="requests.busy()"
              (click)="confirm()"
              data-testid="confirm-change"
            >
              @if (requests.busy()) {
                <span class="spinner spinner-sm"></span>
              }
              Confirm
            </button>
          }
        }
      </div>
    </app-dialog>
  `,
})
export class PlanChangeDialog {
  private readonly api = inject(AccountsApi);
  private readonly toast = inject(ToastService);
  readonly current = inject(CurrentWorkspace);

  readonly change = input.required<PlanChange>();
  /** The plan's list price after the change, when the page can tell. */
  readonly listPrice = input<string | null>(null);
  /** The change was made (or scheduled): the workspace's billing now. */
  readonly changed = output<Billing>();
  /** The change was refused: what the page shows may be out of date. */
  readonly refused = output<void>();
  readonly closed = output<void>();

  readonly quote = rxResource({
    params: () => this.change().request,
    stream: ({ params: request }) => this.api.previewPlanChange(this.current.id()!, request),
  });
  /** The quote the person can accept: never one without a revision, or without its total when it is charged now. */
  readonly offer = computed(() => {
    if (this.quote.isLoading() || !this.quote.hasValue()) return null;
    const preview = this.quote.value();
    return preview.previewRevision && (preview.when !== 'now' || preview.amountDueNow !== null)
      ? preview
      : null;
  });
  readonly quoteProblem = computed(() => {
    const error = this.quote.error();
    return error ? errorMessage(error) : 'The price could not be confirmed.';
  });
  readonly requests = new OneAtATime();
  readonly date = formatDate;
  readonly money = formatPrice;

  async confirm(): Promise<void> {
    const offer = this.offer();
    if (!offer || offer.when === 'none' || this.requests.busy()) return;
    const done = await this.requests.run(async () => {
      const billing = await firstValueFrom(
        this.api.changePlan(this.current.id()!, this.change().request, offer.previewRevision)
      );
      this.toast.success(
        offer.when === 'renewal' ? 'The change is scheduled for renewal.' : 'The plan was changed.'
      );
      this.changed.emit(billing);
    });
    if (!done) {
      this.quote.reload();
      this.refused.emit();
    }
  }
}
