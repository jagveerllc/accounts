import { Component, computed, inject, input, linkedSignal, output } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { ToastService } from '@jagveerllc/platform/ui';
import { firstValueFrom } from 'rxjs';
import { formatUsd } from '@/core/format';
import { OneAtATime } from '@/core/one-at-a-time';
import { AccountsApi } from '@/core/services/accounts-api';
import { Billing } from '@/core/services/api.types';
import { CurrentWorkspace } from './current-workspace';

/** Usage beyond what is included and prepaid, up to a limit the workspace sets. */
@Component({
  selector: 'app-on-demand-section',
  imports: [FormsModule],
  template: `
    <section class="card mt-6" aria-labelledby="on-demand-title" data-testid="on-demand">
      <h2 id="on-demand-title" class="section-title">On-demand usage</h2>
      <p class="mt-1 text-sm text-fg-2">
        Usage beyond included usage and credit, billed with the next invoice, up to the spend limit.
        Without it, usage stops when the pool is empty. Billed this period:
        <span class="text-fg">{{ usd(billing().onDemand.billedUsd) }}</span>.
      </p>
      @if (billing().permissions.canSetSpendLimit) {
        <form class="mt-5" (ngSubmit)="save()">
          <div class="flex items-center gap-2.5">
            <input
              id="on-demand"
              type="checkbox"
              class="checkbox"
              name="onDemand"
              [(ngModel)]="enabled"
              [disabled]="requests.busy()"
              data-testid="on-demand-toggle"
            />
            <label for="on-demand" class="text-sm text-fg">Allow on-demand usage</label>
          </div>
          <div class="mt-4 flex flex-wrap items-end justify-between gap-3">
            <div>
              <label class="label" for="spend-limit">Spend limit per {{ period() }} (USD)</label>
              <input
                id="spend-limit"
                name="spendLimit"
                type="number"
                [min]="enabled() ? 1 : 0"
                max="100000"
                step="1"
                class="input w-40"
                aria-describedby="spend-limit-hint"
                [(ngModel)]="limit"
                [disabled]="requests.busy() || !enabled()"
              />
            </div>
            <button type="submit" class="btn btn-primary" [disabled]="requests.busy() || !valid()">
              Save
            </button>
          </div>
          <p id="spend-limit-hint" class="hint">
            {{ valid() ? '' : 'Enter a limit from $1 to $100,000.' }}
          </p>
          @if (requests.message(); as message) {
            <p class="field-error" role="alert">{{ message }}</p>
          }
        </form>
      } @else {
        <p class="mt-3 text-sm text-fg">
          {{
            billing().onDemand.enabled
              ? 'On, up to ' + usd(billing().onDemand.spendLimitUsd) + ' per ' + period() + '.'
              : 'Off.'
          }}
        </p>
      }
    </section>
  `,
})
export class OnDemandSection {
  private readonly api = inject(AccountsApi);
  private readonly toast = inject(ToastService);
  private readonly current = inject(CurrentWorkspace);

  readonly billing = input.required<Billing>();
  readonly changed = output<Billing>();

  // What was saved, as plain values: billing that loads again without a change here keeps the person's edits.
  private readonly savedEnabled = computed(() => this.billing().onDemand.enabled);
  private readonly savedLimit = computed(() => Number(this.billing().onDemand.spendLimitUsd));
  readonly enabled = linkedSignal(() => this.savedEnabled());
  readonly limit = linkedSignal<number | null>(() => this.savedLimit());
  /** On-demand usage without a limit above $0 would allow nothing. */
  readonly valid = computed(() => {
    const limit = this.limit() ?? 0;
    return !this.enabled() || (limit >= 1 && limit <= 100_000);
  });
  /** The spend limit counts per billing period. */
  readonly period = computed(() =>
    this.billing().subscription?.plan?.interval === 'yearly' ? 'year' : 'month'
  );
  readonly requests = new OneAtATime();
  readonly usd = formatUsd;

  async save(): Promise<void> {
    if (!this.valid()) return;
    const enabled = this.enabled();
    const limit = enabled ? this.limit()! : this.savedLimit();
    await this.requests.run(async () => {
      const billing = await firstValueFrom(
        this.api.setOnDemand(this.current.id()!, enabled, limit)
      );
      this.limit.set(limit);
      this.changed.emit(billing);
      this.toast.success(enabled ? 'On-demand usage is on.' : 'On-demand usage is off.');
    });
  }
}
