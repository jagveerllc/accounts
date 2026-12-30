import { Component, inject, OnDestroy, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { Router } from '@angular/router';
import { firstValueFrom } from 'rxjs';
import { errorMessage, problemCode } from '@jagveerllc/platform/http';
import { type DateValue, formatDate, formatMoney } from '@jagveerllc/platform/i18n';
import { AuthService } from '@/core/auth';
import { OneAtATime } from '@/core/one-at-a-time';
import {
  HeldPayment,
  HoldReason,
  MarketplaceApi,
  MarketplaceReview,
  ReviewEntry,
} from '@/core/services/marketplace-api';

type Action = 'resolve' | 'retry' | 'check' | 'match' | 'recover' | 'release' | 'refund';

/** The button that opens an action, and the one that confirms it. */
const LABELS: Record<Action, [open: string, confirm: string]> = {
  resolve: ['Close request', 'Confirm closure'],
  retry: ['Retry event', 'Confirm retry'],
  check: ['Look it up in Stripe', 'Look it up'],
  match: ['Match by ID', 'Verify and match'],
  recover: ['Recover checkout', 'Verify and match'],
  release: ['Release', 'Release payment'],
  refund: ['Refund buyer', 'Refund buyer'],
};

const REASONS: Record<HoldReason, string> = {
  pending: 'A refund or dispute is still open at Stripe. You can decide when it has ended.',
  recovery:
    'The creator’s share was taken back and is due again. Sending it again uses your own Stripe balance.',
  rounding: 'What is left to settle is less than the smallest amount Stripe can move.',
  overlap: 'The buyer paid twice for the same access. Refund one payment and release the other.',
  country:
    'The billing address is outside the country you sell in. Refund the payment, or release it.',
  refused: 'Stripe refused the transfer or never received it. The audit log has the details.',
  'refund-and-dispute':
    'The payment was both refunded and disputed. Check in Stripe how much went back to the buyer.',
  'partial-dispute': 'The buyer won back part of a taxed payment. Check the tax in Stripe first.',
  'partial-refund': 'Part of a taxed payment was refunded. Check the tax in Stripe first.',
};

/** Refusals that say themselves what to do next. */
const EXPLAINED = new Set([
  'payment-not-held',
  'payment-pending',
  'payment-changed',
  'payment-refunded',
  'refund-refused',
  'transfer-unconfirmed',
  'transfer-pending',
  'operator-required',
  'validation',
]);

/** `/marketplace/review`: what the operators decide or repair by hand, where Administration doesn't do it. */
@Component({
  selector: 'app-marketplace-review-page',
  imports: [FormsModule],
  template: `
    <div class="page page-narrow">
      <header class="page-header">
        <div>
          <h1 class="page-title">Payments and refunds</h1>
          <p class="page-subtitle">What waits for a decision in the Marketplace.</p>
        </div>
        <button type="button" class="btn btn-secondary" [disabled]="busy()" (click)="load()">
          {{ review() ? 'Refresh queue' : 'Load review queue' }}
        </button>
      </header>
      <p role="status" class="hint">{{ busy() ? 'Checking records…' : message() }}</p>
      @if (needsLogin()) {
        <button type="button" class="btn btn-primary mt-3" (click)="signIn()">Sign in again</button>
      }
      @if (review(); as data) {
        <p class="mt-3 text-sm">
          Compare each entry with its order and the Stripe record before you decide.
        </p>
        <ul class="divide-y divide-line">
          @for (row of data.queue; track $index) {
            <li class="py-4 wrap-anywhere text-sm">
              <strong>{{ title(row) }} · {{ row.reference }}</strong>
              <p class="hint">
                Since {{ date(row.since) }}
                @if (row.kind === 'event') {
                  · {{ row.attempts }} attempts
                }
                @if (row.order_id) {
                  · Order {{ row.order_id }}
                }
              </p>
              @if (row.payment; as payment) {
                <p class="mt-2">{{ reason(payment) }}</p>
                <p class="mt-2">
                  Paid {{ money(payment.gross, payment) }}
                  @if (payment.refunded) {
                    · Refunded {{ money(payment.refunded, payment) }}
                  }
                  @if (payment.disputed) {
                    · Disputed {{ money(payment.disputed, payment) }}
                  }
                  · Creator share {{ money(payment.creatorShare, payment) }} · Transferred
                  {{ money(payment.transferred, payment) }}
                  @if (payment.writtenOff) {
                    · Written off {{ money(payment.writtenOff, payment) }}
                  }
                </p>
              }
              @if (selected() === row) {
                <p class="mt-3">{{ consequence(row) }}</p>
                @if (needsId()) {
                  <div class="field mt-3">
                    <label class="label" for="provider-id">
                      {{
                        row.kind === 'movement'
                          ? 'Existing Stripe transfer or reversal ID'
                          : 'Existing Stripe Checkout Session ID'
                      }}
                    </label>
                    <input
                      id="provider-id"
                      autocomplete="off"
                      class="input"
                      [(ngModel)]="providerId"
                      maxlength="255"
                      [disabled]="busy()"
                    />
                  </div>
                }
                @if (row.kind === 'payment' || row.kind === 'refund-request') {
                  <div class="field mt-3">
                    <label class="label" for="decision-reason">Reason for the audit log</label>
                    <input
                      id="decision-reason"
                      autocomplete="off"
                      class="input"
                      [(ngModel)]="note"
                      maxlength="500"
                      [disabled]="busy()"
                    />
                  </div>
                }
                <div class="page-actions mt-3">
                  <button
                    class="btn btn-secondary"
                    type="button"
                    [disabled]="busy()"
                    (click)="choose(null)"
                  >
                    Cancel
                  </button>
                  <button
                    class="btn btn-primary"
                    type="button"
                    [disabled]="busy() || !valid()"
                    (click)="submit(row)"
                  >
                    {{ confirmLabel() }}
                  </button>
                </div>
              } @else if (actions(row).length) {
                <div class="page-actions mt-2">
                  @for (action of actions(row); track action) {
                    <button
                      class="btn btn-secondary btn-sm"
                      type="button"
                      [disabled]="busy()"
                      (click)="choose(row, action)"
                    >
                      {{ openLabel(action) }}
                    </button>
                  }
                </div>
              }
            </li>
          } @empty {
            <li class="py-3 text-sm">No items awaiting review.</li>
          }
        </ul>
        <details class="mt-3">
          <summary class="cursor-pointer text-sm font-medium">Recent orders and charges</summary>
          <ul class="divide-y divide-line">
            @for (order of data.orders; track $index) {
              <li class="py-2 wrap-anywhere text-sm">
                {{ order.label }} · {{ order.id }} · {{ order.charge || 'No charge' }}
                @if (order.review) {
                  · Under review
                }
                @if (order.closed) {
                  · Closed
                }
              </li>
            } @empty {
              <li class="hint">No orders.</li>
            }
          </ul>
        </details>
        <details class="mt-3">
          <summary class="cursor-pointer text-sm font-medium">
            Audit log and refund requests
          </summary>
          <ul class="divide-y divide-line">
            @for (row of data.requests; track $index) {
              <li class="py-2 wrap-anywhere text-sm">
                {{ row.action }} · {{ row.reference }}
                @if (row.note) {
                  <p>{{ row.note }}</p>
                }
                <p class="hint">{{ date(row.created_at) }} · {{ row.actor }}</p>
              </li>
            } @empty {
              <li class="hint">No audit entries.</li>
            }
          </ul>
        </details>
      }
    </div>
  `,
})
export class MarketplaceReviewPage implements OnDestroy {
  private readonly api = inject(MarketplaceApi);
  private readonly requests = new OneAtATime((error) => this.failure(error));
  private readonly auth = inject(AuthService);
  private readonly router = inject(Router);
  readonly busy = this.requests.busy;
  readonly message = this.requests.message;
  readonly needsLogin = signal(false);
  readonly selected = signal<ReviewEntry | null>(null);
  readonly action = signal<Action | null>(null);
  readonly review = signal<MarketplaceReview | null>(null);
  providerId = '';
  note = '';
  private destroyed = false;
  private expiry?: ReturnType<typeof setTimeout>;

  readonly date = (value: DateValue) => formatDate(value, 'dateTime');

  money(amount: number, payment: HeldPayment): string {
    return formatMoney(amount, payment.currency);
  }

  title(row: ReviewEntry): string {
    switch (row.kind) {
      case 'event':
        return 'Stripe event';
      case 'movement':
        return 'Unconfirmed transfer';
      case 'checkout':
        return 'Unconfirmed checkout';
      case 'seller':
        return 'Creator enrollment needs reconciliation';
      case 'refund-request':
        return row.reference === row.order_id
          ? 'Refund requested for order · check the charge with the buyer'
          : 'Refund requested · review in Stripe';
      case 'payment':
        return row.payment?.label ?? 'Payment';
    }
  }

  reason(payment: HeldPayment): string {
    return REASONS[payment.reason];
  }

  actions(row: ReviewEntry): Action[] {
    switch (row.kind) {
      case 'event':
        return ['retry'];
      case 'movement':
        return ['check', 'match'];
      case 'checkout':
        return row.order_id ? ['recover'] : [];
      case 'seller':
        return [];
      case 'refund-request':
        return ['resolve'];
      case 'payment':
        if (!row.payment || row.payment.reason === 'pending') return [];
        return row.payment.gross > row.payment.refunded ? ['release', 'refund'] : ['release'];
    }
  }

  openLabel(action: Action): string {
    return LABELS[action][0];
  }

  confirmLabel(): string {
    const action = this.action();
    return action ? LABELS[action][1] : '';
  }

  /** What confirming the chosen action does. */
  consequence(row: ReviewEntry): string {
    switch (this.action()) {
      case 'resolve':
        return 'Record your decision after reviewing the request in Stripe. No money moves and payment holds stay in place.';
      case 'check':
        return 'Found: the transfer is confirmed. Not found: it never happened, and the payment waits here for your decision.';
      case 'match':
      case 'recover':
        return 'Accounts checks the record in Stripe before linking it. No money moves.';
      case 'refund':
        return (
          `The buyer gets ${this.money(row.payment!.gross - row.payment!.refunded, row.payment!)} back and loses access. ` +
          'Anything the creator already received is taken back. A membership keeps renewing until you cancel it in Stripe.'
        );
      case 'release':
        return this.settlement(row.payment!);
      default:
        return 'Accounts processes the event again.';
    }
  }

  private settlement(payment: HeldPayment): string {
    const due = payment.creatorShare - payment.transferred - (payment.writtenOff ?? 0);
    if (payment.reason === 'rounding')
      return 'The payment is settled as it is, and the difference is yours.';
    if (due > 0) {
      return (
        `The creator gets ${this.money(due, payment)} once the refund window has passed` +
        (payment.reason === 'recovery' ? ', from your own Stripe balance.' : '.')
      );
    }
    return due < 0
      ? `${this.money(-due, payment)} is taken back from the creator.`
      : 'Nothing is left to transfer.';
  }

  choose(row: ReviewEntry | null, action: Action | null = null): void {
    this.selected.set(row);
    this.action.set(action);
    this.providerId = this.note = '';
  }

  needsId(): boolean {
    return this.action() === 'match' || this.action() === 'recover';
  }

  valid(): boolean {
    if (this.needsId()) return /^[a-zA-Z0-9_]{1,255}$/.test(this.providerId.trim());
    return (
      (this.selected()?.kind !== 'payment' && this.action() !== 'resolve') || !!this.note.trim()
    );
  }

  private hide(): void {
    clearTimeout(this.expiry);
    this.review.set(null);
    this.choose(null);
  }

  private failure(error: unknown): string {
    this.hide();
    const code = problemCode(error);
    if (code === 'sign-in-needed') {
      this.needsLogin.set(true);
      return 'Sign in again to continue.';
    }
    return code && EXPLAINED.has(code)
      ? errorMessage(error)
      : 'Refresh the queue and check the audit log before retrying.';
  }

  private async run(work: () => Promise<void>): Promise<void> {
    if (this.busy() || this.destroyed) return;
    this.needsLogin.set(false);
    await this.requests.run(work);
  }

  private async read(): Promise<void> {
    this.hide();
    const result = await firstValueFrom(this.api.review());
    if (this.destroyed) return;
    this.review.set(result);
    this.expiry = setTimeout(() => {
      this.hide();
      this.message.set('Refresh to view private records again.');
    }, 10 * 60_000);
  }

  load(): Promise<void> {
    return this.run(() => this.read());
  }

  signIn(): void {
    void this.auth.login(this.router.url, { reauthenticate: true });
  }

  submit(row: ReviewEntry): Promise<void> {
    const action = this.action();
    if (!action || this.selected() !== row || !this.review()?.queue.includes(row) || !this.valid())
      return Promise.resolve();
    return this.run(async () => {
      const receipt = await this.send(row, action);
      if (this.destroyed) return;
      await this.read();
      this.message.set(receipt);
    });
  }

  /** Sends the decision and says what came of it. */
  private async send(row: ReviewEntry, action: Action): Promise<string> {
    const id = this.providerId.trim();
    switch (action) {
      case 'resolve':
        await firstValueFrom(this.api.resolveRefund(row.reference, this.note.trim()));
        return 'Refund request closed.';
      case 'retry':
        await firstValueFrom(this.api.retryEvent(row.reference));
        return 'Retry requested.';
      case 'check': {
        const { found } = await firstValueFrom(this.api.checkMovement(row.reference));
        return found
          ? 'Transfer found and confirmed.'
          : 'The transfer isn’t in Stripe. Decide the payment below.';
      }
      case 'match':
        await firstValueFrom(this.api.confirmMovement(row.reference, id));
        return 'Stripe record verified.';
      case 'recover':
        await firstValueFrom(this.api.recoverCheckout(row.order_id!, id));
        return 'Stripe record verified.';
      case 'release':
      case 'refund':
        await firstValueFrom(
          this.api.decide(row.reference, action, row.payment!.revision, this.note.trim())
        );
        return action === 'release' ? 'Payment released.' : 'Refund sent to Stripe.';
    }
  }

  ngOnDestroy(): void {
    this.destroyed = true;
    this.hide();
  }
}
