import { Component, computed, inject, linkedSignal, signal } from '@angular/core';
import { rxResource } from '@angular/core/rxjs-interop';
import { RouterLink } from '@angular/router';
import { firstValueFrom } from 'rxjs';
import { APP_CONFIG } from '@/core/config/app-config';
import { AccountsApi } from '@/core/services/accounts-api';
import { UsageBreakdown } from '@/core/services/api.types';
import { type ChartColumn, type ChartSeries, ColumnChart } from '@jagveerllc/platform/charts';
import {
  attachmentName,
  LoadErrorComponent,
  saveBlob,
  ToastService,
} from '@jagveerllc/platform/ui';
import { type DateValue, formatDate, formatNumber } from '@jagveerllc/platform/i18n';
import { formatAvailable, formatChartUsd, formatPeriod, formatUsd, utcDays } from '@/core/format';
import { CurrentWorkspace } from './current-workspace';
import { IconComponent } from '@/shared/icon';
import { LoadingComponent } from '@/shared/loading';

/**
 * The usage pool this period; usage by day, product, member and meter for this period or an earlier one; and recent
 * usage this period.
 */
@Component({
  selector: 'app-usage-page',
  imports: [ColumnChart, IconComponent, LoadErrorComponent, LoadingComponent, RouterLink],
  template: `
    @if (summary.hasValue()) {
      @let s = summary.value();
      <p class="mb-4 text-sm text-fg-2">
        <span class="text-fg">{{ dates(s.periodStart, s.periodEnd) }}</span>. Included usage resets
        each period. Unused credit carries over.
        @if (s.scope === 'workspace') {
          <span data-testid="usage-alerts-note">
            Owners and Admins can set usage alerts under
            <a routerLink="/email" class="link">Email</a>.
          </span>
        }
      </p>
      @if (s.pool.membersOwn) {
        <p class="notice mb-4" data-testid="members-own">
          This team is on Free. Its credit is used first. After that, everyone here uses the
          included usage of their own Personal workspace, where it is listed too.
        </p>
      }
      <div class="grid gap-4 sm:grid-cols-3">
        <div class="card">
          <p class="stat-label">Available</p>
          <p class="stat-value" data-testid="pool-available">{{ available(s.pool) }}</p>
          <p class="mt-0.5 text-xs text-fg-3">in the usage pool</p>
        </div>
        <div class="card">
          <p class="stat-label">Included usage</p>
          <p class="stat-value">{{ usd(s.pool.includedUsedUsd) }}</p>
          <p class="mt-0.5 text-xs text-fg-3">
            used of {{ s.pool.unlimited ? 'any amount' : usd(s.pool.includedUsd) }}
          </p>
        </div>
        <div class="card">
          <p class="stat-label">Credit</p>
          <p class="stat-value">{{ usd(s.pool.creditUsd) }}</p>
          @if (s.pool.reservedUsd !== '0.000000') {
            <p class="mt-0.5 text-xs text-fg-3">
              {{ usd(s.pool.reservedUsd) }} reserved by actions in progress
            </p>
          } @else {
            <p class="mt-0.5 text-xs text-fg-3">carries over between periods</p>
          }
          @if (canGrantCredit()) {
            <button
              type="button"
              class="btn btn-sm btn-secondary mt-3"
              [disabled]="granting()"
              (click)="grantCredit()"
            >
              Add $5 test credit
            </button>
          }
        </div>
      </div>

      @if (s.scope === 'self') {
        <p class="notice mt-6">
          The lists below show your own usage. Owners and Admins see everyone's.
        </p>
      }

      <div class="mt-8 flex flex-wrap items-end justify-between gap-3">
        <div>
          <label for="usage-period" class="stat-label block">Period</label>
          <select
            id="usage-period"
            class="select mt-1 w-auto"
            data-testid="usage-period"
            [value]="period() ?? s.periods[0]"
            (change)="pick($any($event.target).value)"
          >
            @for (p of s.periods; track p; let first = $first) {
              <option [value]="p">
                {{ first ? 'This period' : 'Period from ' + periodStart(p) }}
              </option>
            }
          </select>
        </div>
        <div class="flex flex-wrap items-center gap-3">
          @if (breakdown(); as b) {
            <p class="text-sm text-fg-2" data-testid="period-total">
              <span class="font-semibold text-fg tabular-nums">{{ usd(b.totalUsd) }}</span>
              {{ b.scope === 'self' ? 'of your usage' : 'used' }},
              {{ dates(b.periodStart, b.periodEnd) }}
            </p>
          }
          <button
            type="button"
            class="btn btn-sm btn-secondary"
            data-testid="export-usage"
            [disabled]="exporting() || earlier.isLoading()"
            (click)="download()"
          >
            Download CSV
          </button>
        </div>
      </div>

      @if (breakdown(); as b) {
        <div
          class="transition-opacity"
          [class.opacity-60]="earlier.isLoading()"
          [attr.aria-busy]="earlier.isLoading()"
        >
          <section class="card mt-4" aria-labelledby="by-day">
            <h2 id="by-day" class="section-title mb-3">By day</h2>
            @if (b.daily.length === 0) {
              <p class="text-sm text-fg-3">No usage in this period.</p>
            } @else {
              <app-column-chart
                label="Usage per day, UTC"
                [series]="series()"
                [columns]="days()"
                [format]="chartUsd"
              />
            }
          </section>

          <div class="mt-4 grid gap-4 sm:grid-cols-2">
            <section class="card" aria-labelledby="by-product">
              <h2 id="by-product" class="section-title mb-2">By product</h2>
              @if (b.byProduct.length === 0) {
                <p class="text-sm text-fg-3">No usage in this period.</p>
              } @else {
                <dl class="divide-y divide-line text-sm">
                  @for (p of b.byProduct; track p.product) {
                    <div class="flex justify-between gap-4 py-2">
                      <dt class="flex min-w-0 items-center gap-2 text-fg-2">
                        <span
                          class="inline-block size-2.5 shrink-0 rounded-sm"
                          [style.background-color]="'var(--color-data-' + color(p.product) + ')'"
                          aria-hidden="true"
                        ></span>
                        {{ p.name }}
                      </dt>
                      <dd class="text-fg tabular-nums">{{ usd(p.usd) }}</dd>
                    </div>
                  }
                </dl>
              }
            </section>
            <section class="card" aria-labelledby="by-member">
              <h2 id="by-member" class="section-title mb-2">By member</h2>
              @if (b.byMember.length === 0) {
                <p class="text-sm text-fg-3">No usage in this period.</p>
              } @else {
                <dl class="divide-y divide-line text-sm">
                  @for (m of b.byMember; track m.accountId) {
                    <div class="flex justify-between gap-4 py-2">
                      <dt class="min-w-0 truncate text-fg-2">{{ m.name || m.email }}</dt>
                      <dd class="text-fg tabular-nums">{{ usd(m.usd) }}</dd>
                    </div>
                  }
                </dl>
              }
            </section>
          </div>

          <section class="mt-4" aria-labelledby="by-meter">
            <div class="section-header">
              <h2 id="by-meter" class="section-title">By meter</h2>
            </div>
            @if (b.byMeter.length === 0) {
              <p class="text-sm text-fg-3">No usage in this period.</p>
            } @else {
              <div class="panel overflow-x-auto">
                <table
                  class="data-table [&_td:first-child]:pl-5 [&_td:last-child]:pr-5 [&_th:first-child]:pl-5 [&_th:last-child]:pr-5"
                  data-testid="by-meter"
                >
                  <thead>
                    <tr>
                      <th scope="col">Meter</th>
                      <th scope="col">Product</th>
                      <th scope="col" class="text-right">Quantity</th>
                      <th scope="col" class="text-right">Charges</th>
                      <th scope="col" class="text-right">Cost</th>
                    </tr>
                  </thead>
                  <tbody>
                    @for (m of b.byMeter; track m.meter) {
                      <tr>
                        <td>
                          <p class="text-fg">{{ m.description || m.meter }}</p>
                          @if (m.description) {
                            <p class="mono text-xs text-fg-3">{{ m.meter }}</p>
                          }
                        </td>
                        <td class="whitespace-nowrap text-fg-2">{{ m.productName }}</td>
                        <td class="text-right whitespace-nowrap text-fg tabular-nums">
                          {{ quantity(m.quantity) }}
                          <span class="text-fg-3">{{ unit(m.unit, m.quantity) }}</span>
                        </td>
                        <td class="text-right whitespace-nowrap text-fg-2 tabular-nums">
                          {{ quantity(m.records) }}
                        </td>
                        <td class="text-right whitespace-nowrap text-fg tabular-nums">
                          {{ usd(m.usd) }}
                        </td>
                      </tr>
                    }
                  </tbody>
                </table>
              </div>
            }
          </section>
        </div>
      } @else {
        <app-load-error
          class="mt-4 block"
          message="We couldn’t load this period."
          [busy]="earlier.isLoading()"
          (retry)="earlier.reload()"
        />
      }

      <section class="mt-8" aria-labelledby="recent">
        <div class="section-header">
          <h2 id="recent" class="section-title">Recent usage this period</h2>
        </div>
        @if (s.recent.length === 0) {
          <div class="panel empty-state py-10">
            <div class="empty-icon">
              <svg appIcon="usage" />
            </div>
            <p class="empty-title">No usage yet this period</p>
            <p class="empty-text">
              AI generations and other metered work in the products show up here as they happen.
            </p>
          </div>
        } @else {
          <div class="panel overflow-x-auto">
            <table
              class="data-table [&_td:first-child]:pl-5 [&_td:last-child]:pr-5 [&_th:first-child]:pl-5 [&_th:last-child]:pr-5"
            >
              <thead>
                <tr>
                  <th scope="col">When</th>
                  <th scope="col">Product</th>
                  <th scope="col">Meter</th>
                  <th scope="col" class="text-right">Quantity</th>
                  <th scope="col">Member</th>
                  <th scope="col" class="text-right">Cost</th>
                </tr>
              </thead>
              <tbody>
                @for (r of s.recent; track r.id) {
                  <tr>
                    <td class="whitespace-nowrap text-fg-3">{{ dateTime(r.at) }}</td>
                    <td class="text-fg">{{ productName(r.product) }}</td>
                    <td class="text-fg-2">{{ meters().get(r.meter)?.description || r.meter }}</td>
                    <td class="text-right whitespace-nowrap text-fg tabular-nums">
                      {{ quantity(r.quantity) }}
                      <span class="text-fg-3">{{
                        unit(meters().get(r.meter)?.unit ?? '', r.quantity)
                      }}</span>
                    </td>
                    <td class="whitespace-nowrap text-fg-2">{{ r.memberName }}</td>
                    <td class="text-right whitespace-nowrap text-fg tabular-nums">
                      {{ usd(r.usd) }}
                    </td>
                  </tr>
                }
              </tbody>
            </table>
          </div>
        }
      </section>
    } @else if (summary.error()) {
      <app-load-error
        message="We couldn’t load usage."
        [busy]="summary.isLoading()"
        (retry)="summary.reload()"
      />
    } @else {
      <app-loading />
    }
  `,
})
export class UsagePage {
  private readonly api = inject(AccountsApi);
  private readonly toast = inject(ToastService);
  private readonly config = inject(APP_CONFIG).settings;
  readonly current = inject(CurrentWorkspace);

  readonly summary = rxResource({ stream: () => this.api.usage(this.current.id()!) });
  readonly granting = signal(false);
  readonly exporting = signal(false);
  /** The start of the earlier period picked, as `periods` lists it; undefined for this period. */
  readonly period = signal<string | undefined>(undefined);
  readonly earlier = rxResource({
    params: () => this.period(),
    stream: ({ params: start }) => this.api.usageBreakdown(this.current.id()!, start),
  });
  readonly canGrantCredit = computed(
    () => this.config.devCredit && this.current.workspace()?.role === 'owner'
  );

  /** What is shown: this period, or the earlier one picked. The last one stays while the next one loads. */
  readonly breakdown = linkedSignal<UsageBreakdown | null, UsageBreakdown | null>({
    source: () => {
      if (!this.period()) return this.summary.hasValue() ? this.summary.value() : null;
      return this.earlier.hasValue() ? this.earlier.value() : null;
    },
    computation: (loaded, shown) =>
      loaded ?? (this.earlier.error() ? null : (shown?.value ?? null)),
  });

  /** The breakdown's products, the costliest at the bottom of the chart's stacks. */
  readonly series = computed<ChartSeries[]>(() =>
    (this.breakdown()?.byProduct ?? []).map((p) => ({
      name: p.name,
      color: this.color(p.product),
    }))
  );

  /** Every day of the period, also those without usage. */
  readonly days = computed<ChartColumn[]>(() => {
    const shown = this.breakdown();
    if (!shown) return [];
    const used = new Map(shown.daily.map((d) => [d.day, d.byProduct]));
    return utcDays(shown.periodStart, shown.periodEnd).map((day) => ({
      name: formatDate(day, {
        timeZone: 'UTC',
        weekday: 'short',
        month: 'short',
        day: 'numeric',
        year: 'numeric',
      }),
      tick: formatDate(day, { timeZone: 'UTC', month: 'short', day: 'numeric' }),
      values: shown.byProduct.map(({ product }) =>
        Number(used.get(day)?.find((p) => p.product === product)?.usd ?? 0)
      ),
    }));
  });

  /** This period's meters: their names and units, for the recent usage. */
  readonly meters = computed(
    () => new Map(this.summary.value()?.byMeter.map((meter) => [meter.meter, meter]))
  );

  readonly usd = formatUsd;
  readonly available = formatAvailable;
  readonly chartUsd = formatChartUsd;
  readonly dates = formatPeriod;
  readonly dateTime = (value: DateValue) => formatDate(value, 'monthDayTime');

  pick(start: string): void {
    this.period.set(start === this.summary.value()?.periods[0] ? undefined : start);
  }

  /** One of the six data colours, by the product's place in the catalog, so it never changes with what else was used. */
  color(product: string): ChartSeries['color'] {
    const place = this.config.products.findIndex((p) => p.key === product);
    return ((Math.max(0, place) % 6) + 1) as ChartSeries['color'];
  }

  /** Development only (`features.devCredit`): adds $5 of credit without a payment. */
  async grantCredit(): Promise<void> {
    this.granting.set(true);
    try {
      const result = await firstValueFrom(this.api.grantDevCredit(this.current.id()!, 5));
      this.toast.success(`Credit is now ${formatUsd(result.creditUsd)}.`);
      this.summary.reload();
    } catch {
      // The error interceptor already showed the problem.
    } finally {
      this.granting.set(false);
    }
  }

  /** Downloads the picked period's usage records as CSV, named as the server names the file. */
  async download(): Promise<void> {
    this.exporting.set(true);
    try {
      const response = await firstValueFrom(
        this.api.exportUsage(this.current.id()!, this.period())
      );
      saveBlob(response.body!, attachmentName(response, 'usage.csv'));
    } catch {
      // The error interceptor already showed the problem.
    } finally {
      this.exporting.set(false);
    }
  }

  periodStart(value: string): string {
    return formatDate(value, { timeZone: 'UTC', year: 'numeric', month: 'short', day: 'numeric' });
  }

  quantity(value: number): string {
    return formatNumber(value, { maximumFractionDigits: 9 });
  }

  /** A meter's unit, plural unless the quantity is 1 ("tokens", "second"). */
  unit(unit: string, quantity: number): string {
    return !unit || quantity === 1 || /[^a-z]|s$/i.test(unit) ? unit : `${unit}s`;
  }

  productName(key: string): string {
    return this.config.products.find((p) => p.key === key)?.name ?? key;
  }
}
