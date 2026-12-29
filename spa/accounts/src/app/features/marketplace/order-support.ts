import { Component, computed, inject, input, linkedSignal, output, signal } from '@angular/core';
import { formatDate } from '@jagveerllc/platform/i18n';
import { APP_CONFIG } from '@/core/config/app-config';
import type { MarketplaceOrder, OrderSupportRequest } from '@/core/services/marketplace-api';

export function canViewSupport(order: MarketplaceOrder): boolean {
  return !!(
    order.buyer &&
    order.receipt &&
    order.paid_at &&
    order.artifact_type &&
    order.gross != null &&
    (order.kind === 'sale' || order.kind === 'tip')
  );
}

export function supportAction(order: MarketplaceOrder): 'new' | 'details' | 'appeal' | null {
  if (!canViewSupport(order)) return null;
  const issue = order.support;
  if (!issue) return 'new';
  if (issue.status === 'resolved') return 'appeal';
  if (issue.can_add_details && (issue.status === 'open' || issue.status === 'escalated'))
    return 'details';
  return null;
}

@Component({
  selector: 'app-order-support',
  template: `
    @let item = order();
    @let issue = item.support;
    @let action = formAction();
    @if (issue) {
      <section class="mt-3 space-y-2 border-t border-line pt-3 text-sm" aria-label="Order support">
        <h4 class="font-medium">
          {{ issue.reason === 'delivery' ? 'Access issue' : 'Order support' }}
        </h4>
        <p>
          @switch (issue.status) {
            @case ('open') {
              Your request is under review.
            }
            @case ('escalated') {
              Your request has been escalated for further review.
            }
            @case ('resolved') {
              Your request is resolved. You can appeal this decision once.
            }
            @case ('appealed') {
              Your appeal is under review.
            }
            @case ('final') {
              The support decision is final. For a new problem, contact
              @if (support) {
                <a class="link" [href]="support" rel="noreferrer">operator support</a>
              } @else {
                operator support
              }
              with your order ID.
            }
          }
        </p>
        @if (issue.due_at) {
          <p class="hint">Response due {{ date(issue.due_at, 'dateTime') }}</p>
        }
        @if (issue.response) {
          <p class="font-medium">Latest response</p>
          <p>{{ issue.response }}</p>
        }
      </section>
    }
    @if (action) {
      @let title =
        action === 'appeal'
          ? 'Appeal decision'
          : action === 'details'
            ? 'Add details'
            : 'Get order help';
      @if (editing()) {
        <fieldset class="mt-3 grid min-w-0 gap-3 text-sm" [disabled]="busy()">
          <legend class="mb-2 font-medium">{{ title }}</legend>
          @if (action === 'details') {
            <p class="hint">
              You can add details once. The original response deadline stays the same.
            </p>
          } @else if (action === 'new' && item.kind !== 'tip') {
            <label>
              What do you need help with?
              <select
                #topic
                class="select mt-1"
                (change)="delivery.set(topic.value === 'delivery')"
              >
                <option value="purchase">Purchase or payment</option>
                <option value="delivery">Missing access or delivery</option>
              </select>
            </label>
          }
          <label>
            {{
              action === 'appeal' ? 'Why should we review this decision again?' : 'What happened?'
            }}
            <input
              #note
              type="text"
              class="input mt-1 w-full"
              autocomplete="off"
              required
              minlength="10"
              maxlength="500"
              (input)="message.set(note.value)"
              [attr.aria-describedby]="'support-hint-' + item.id"
            />
          </label>
          <p class="hint" [id]="'support-hint-' + item.id">
            Use 10–500 characters of plain text. Leave out passwords and payment details. Request
            refunds separately.
          </p>
          <div class="page-actions">
            <button class="btn btn-primary" type="button" [disabled]="!valid()" (click)="submit()">
              {{
                action === 'appeal'
                  ? 'Submit appeal'
                  : action === 'details'
                    ? 'Send details'
                    : 'Send request'
              }}
            </button>
            <button class="btn btn-secondary" type="button" (click)="editing.set(false)">
              Cancel
            </button>
          </div>
        </fieldset>
      } @else {
        <button class="btn btn-secondary mt-3" type="button" [disabled]="busy()" (click)="start()">
          {{ title }}
        </button>
      }
    }
  `,
})
export class OrderSupport {
  readonly order = input.required<MarketplaceOrder>();
  readonly busy = input.required<boolean>();
  readonly send = output<OrderSupportRequest>();
  readonly date = formatDate;
  readonly support = inject(APP_CONFIG).settings.supportOrigin;
  readonly formAction = computed(() => supportAction(this.order()));
  // Rows can be reused when the buyer pages through the library. Never carry a draft to another receipt.
  readonly editing = linkedSignal({ source: this.order, computation: () => false });
  readonly delivery = signal(false);
  readonly message = signal('');
  readonly valid = computed(() => {
    const text = this.message();
    return text.trim().length >= 10 && text.length <= 500 && !/\p{Cc}/u.test(text);
  });

  start(): void {
    this.delivery.set(false);
    this.message.set('');
    this.editing.set(true);
  }

  submit(): void {
    const order = this.order();
    const action = this.formAction();
    if (!action || !this.editing() || this.busy() || !this.valid()) return;
    this.send.emit({
      reason: action === 'new' ? (this.delivery() ? 'delivery' : 'purchase') : action,
      message: this.message().trim(),
      revision: order.support?.revision ?? 0,
    });
  }
}
