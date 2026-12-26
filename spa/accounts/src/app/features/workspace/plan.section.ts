import { Component, computed, inject, input, output } from '@angular/core';
import { ToastService } from '@jagveerllc/platform/ui';
import { Observable, firstValueFrom } from 'rxjs';
import { countsSeats, formatPrice, runningSubscription } from '@/core/billing/plans';
import { formatDate } from '@jagveerllc/platform/i18n';
import { formatUsd } from '@/core/format';
import { OneAtATime } from '@/core/one-at-a-time';
import { AccountsApi } from '@/core/services/accounts-api';
import {
  Billing,
  Plan,
  Pricing,
  SubscriptionStatus,
  UpcomingInvoice,
} from '@/core/services/api.types';
import { CurrentWorkspace } from './current-workspace';

const STATUSES: Partial<Record<SubscriptionStatus, { label: string; badge: string }>> = {
  active: { label: 'Active', badge: 'badge-success' },
  trialing: { label: 'Trial', badge: 'badge-info' },
  past_due: { label: 'Past due', badge: 'badge-danger' },
  unpaid: { label: 'Unpaid', badge: 'badge-danger' },
  incomplete: { label: 'Incomplete', badge: 'badge-warning' },
  paused: { label: 'Paused', badge: 'badge-warning' },
};

/**
 * The plan the workspace is on, when it renews or ends, and the change that waits for the renewal. A subscription that
 * has ended (also past a cancellation's period end, before Stripe's deletion event) shows as Free, with what ended and
 * when: Stripe can't resume it.
 */
@Component({
  selector: 'app-plan-section',
  template: `
    <section class="card" aria-labelledby="plan-title">
      <div class="flex items-center justify-between gap-3">
        <h2 id="plan-title" class="section-title">Plan</h2>
        @if (plan() && status(); as s) {
          <span class="badge" [class]="s.badge" data-testid="status">{{ s.label }}</span>
        } @else if (ended()) {
          <span class="badge badge-warning" data-testid="status">Ended</span>
        }
      </div>
      @if (plan(); as p) {
        <p class="mt-3 font-display text-xl font-semibold text-fg" data-testid="plan-label">
          {{ p.label }}
        </p>
        <dl class="mt-4 grid grid-cols-[8rem_1fr] gap-y-2 text-sm sm:grid-cols-[10rem_1fr]">
          @if (hasSeats(p)) {
            <dt class="text-fg-3">Seats</dt>
            <dd class="text-fg" data-testid="seats">
              {{ billing().billableMembers }} of {{ p.seats }} used
            </dd>
          }
          <dt class="text-fg-3">Included usage</dt>
          <dd class="text-fg" data-testid="included">
            {{ usd(billing().includedUsageUsd) }} per period
          </dd>
          <dt class="text-fg-3">{{ ending() ? 'Ends on' : 'Renews on' }}</dt>
          <dd class="text-fg">{{ periodEnd() }}</dd>
          @if (upcoming(); as invoice) {
            @if (invoice.exists) {
              <dt class="text-fg-3">Next invoice</dt>
              <dd class="text-fg tabular-nums" data-testid="next-invoice">
                {{ money(invoice.amountDue, invoice.currency) }}
              </dd>
            }
          }
        </dl>
        @if (running()?.pending; as pending) {
          <div
            class="notice notice-info mt-5 flex-wrap items-center justify-between"
            data-testid="pending-change"
          >
            <p>
              On {{ date(running()?.pendingEffectiveAt) }} the plan changes to
              <span class="font-medium text-fg">{{ pending.label }}</span>{{
                hasSeats(pending) ? ', ' + pending.seats + ' seats' : ''
              }}.
            </p>
            @if (billing().permissions.canManage) {
              <button
                type="button"
                class="btn btn-sm btn-secondary"
                [disabled]="requests.busy()"
                (click)="keep()"
              >
                Keep the current plan
              </button>
            }
          </div>
        }
        @if (running()?.retained; as retained) {
          <p class="hint">
            {{ retained.label
            }}{{ hasSeats(retained) ? ' (' + retained.seats + ' seats)' : '' }} stays available
            until {{ date(running()?.retainedUntil) }}.
          </p>
        }
        @if (ending()) {
          <div
            class="notice notice-warning mt-5 flex-wrap items-center justify-between"
            data-testid="cancelling"
          >
            <p>The subscription ends on {{ periodEnd() }}; then this workspace is on Free.</p>
            @if (billing().permissions.canManage) {
              <button
                type="button"
                class="btn btn-sm btn-secondary"
                [disabled]="requests.busy()"
                (click)="resume()"
                data-testid="resume"
              >
                Resume
              </button>
            }
          </div>
        }
        @if (requests.message(); as message) {
          <p class="field-error" role="alert">{{ message }}</p>
        }
      } @else {
        <p class="mt-3 font-display text-xl font-semibold text-fg" data-testid="plan-label">Free</p>
        @if (ended(); as e) {
          <p class="mt-1 text-sm text-fg-2" data-testid="ended">
            The subscription{{ e.plan ? ' to ' + e.plan.label : '' }} ended on
            {{ date(e.endedAt) }}; this workspace is on Free.
          </p>
        }
        <p class="mt-1 text-sm text-fg-2" data-testid="included">
          {{
            includesUsage()
              ? usd(billing().includedUsageUsd) + ' of usage is included each period.'
              : 'No included usage.'
          }}
          {{
            !billing().permissions.canManage
              ? 'Ask an Owner to choose a plan.'
              : includesUsage()
                ? 'Choose a plan below for more.'
                : 'Choose a plan below.'
          }}
        </p>
      }
    </section>
  `,
})
export class PlanSection {
  private readonly api = inject(AccountsApi);
  private readonly toast = inject(ToastService);
  private readonly current = inject(CurrentWorkspace);

  readonly billing = input.required<Billing>();
  readonly pricing = input<Pricing | null>(null);
  readonly upcoming = input<UpcomingInvoice | null>(null);
  readonly changed = output<Billing>();

  readonly running = computed(() => runningSubscription(this.billing().subscription));
  readonly plan = computed(() => this.running()?.plan ?? null);
  readonly status = computed(() => STATUSES[this.running()?.status ?? 'none'] ?? null);
  readonly ended = computed(() => {
    const subscription = this.billing().subscription;
    return subscription?.ended ? subscription : null;
  });
  readonly ending = computed(() => !!this.running()?.cancelAtPeriodEnd);
  readonly periodEnd = computed(() => formatDate(this.running()?.currentPeriodEnd));
  readonly includesUsage = computed(() => Number(this.billing().includedUsageUsd) > 0);
  readonly requests = new OneAtATime();
  readonly date = formatDate;
  readonly usd = formatUsd;
  readonly money = formatPrice;

  hasSeats(plan: Plan): boolean {
    return this.billing().kind === 'team' && countsSeats(this.pricing(), plan);
  }

  /** Drops the change that waits for the renewal. */
  keep(): Promise<void> {
    return this.change(
      this.api.discardPendingChange(this.current.id()!),
      'The plan stays as it is.'
    );
  }

  resume(): Promise<void> {
    return this.change(
      this.api.resumeSubscription(this.current.id()!),
      'The subscription continues.'
    );
  }

  private async change(request: Observable<Billing>, done: string): Promise<void> {
    await this.requests.run(async () => {
      this.changed.emit(await firstValueFrom(request));
      this.toast.success(done);
    });
  }
}
