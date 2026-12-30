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
      <div class="mt-1 basis-full space-y-2 border-t border-line pt-3 text-sm">
        <p>
          @switch (issue.status) {
            @case ('open') {
              You asked us for help. We are looking at it.
            }
            @case ('escalated') {
              You asked us for help. We are looking into it further.
            }
            @case ('resolved') {
              We answered your request. If you disagree, you can ask once for a second look.
            }
            @case ('appealed') {
              We are taking a second look.
            }
            @case ('final') {
              This answer is final.
            }
          }
          @if (issue.due_at) {
            You hear from us by {{ date(issue.due_at, 'dateTime') }}.
          }
        </p>
        @if (issue.response) {
          <blockquote class="border-l-2 border-line pl-3">{{ issue.response }}</blockquote>
        }
        @if (!action) {
          <p>
            @if (item.kind === 'sale') {
              If you lost access after this request, tell us when it stopped working.
            }
            Send new information to
            @if (support) {
              <a class="link" [href]="support" rel="noreferrer">Support</a>
            } @else {
              the people who run this service
            }
            with order number <code class="break-all">{{ item.id }}</code>.
          </p>
        }
      </div>
    }
    @if (action) {
      @let title =
        action === 'appeal'
          ? 'Ask for a second look'
          : action === 'details'
            ? 'Add something'
            : 'Get help';
      @if (editing()) {
        <fieldset class="mt-3 grid min-w-0 basis-full gap-3 text-sm" [disabled]="busy()">
          <legend class="mb-2 font-medium">{{ title }}</legend>
          @if (action === 'details') {
            <p class="hint">You can do this once. It doesn’t change when you hear from us.</p>
          } @else if (action === 'new' && item.kind !== 'tip') {
            <label>
              What do you need help with?
              <select
                #topic
                class="select mt-1"
                (change)="delivery.set(topic.value === 'delivery')"
              >
                <option value="purchase">The payment</option>
                <option value="delivery">I can’t open what I bought</option>
              </select>
            </label>
          }
          <label>
            {{ action === 'appeal' ? 'Why should we look at it again?' : 'What happened?' }}
            <textarea
              #note
              class="textarea mt-1 w-full"
              rows="3"
              required
              minlength="10"
              maxlength="500"
              (input)="write(note.value)"
              [attr.aria-describedby]="'support-hint-' + item.id"
            ></textarea>
          </label>
          <p class="hint" [id]="'support-hint-' + item.id">
            Up to 500 characters. Leave out passwords and card numbers.
            @if (action === 'new') {
              To get your money back, choose <strong>Request a refund</strong> instead.
            }
          </p>
          <div class="page-actions">
            <button class="btn btn-primary" type="button" [disabled]="!valid()" (click)="submit()">
              {{ action === 'new' ? 'Send request' : 'Send' }}
            </button>
            <button class="btn btn-secondary" type="button" (click)="editing.set(false)">
              Cancel
            </button>
          </div>
        </fieldset>
      } @else {
        <button class="btn btn-secondary" type="button" [disabled]="busy()" (click)="start()">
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
    return text.length >= 10 && text.length <= 500;
  });

  start(): void {
    this.delivery.set(false);
    this.message.set('');
    this.editing.set(true);
  }

  /** The server keeps a message as one line without control characters. */
  write(text: string): void {
    this.message.set(text.replace(/\p{Cc}+/gu, ' ').trim());
  }

  submit(): void {
    const order = this.order();
    const action = this.formAction();
    if (!action || !this.editing() || this.busy() || !this.valid()) return;
    this.send.emit({
      reason: action === 'new' ? (this.delivery() ? 'delivery' : 'purchase') : action,
      message: this.message(),
      revision: order.support?.revision ?? 0,
    });
  }
}
