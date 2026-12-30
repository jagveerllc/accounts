import { Component, computed, inject } from '@angular/core';
import { rxResource } from '@angular/core/rxjs-interop';
import { formatDate, formatMoney } from '@jagveerllc/platform/i18n';
import { LoadErrorComponent } from '@jagveerllc/platform/ui';
import { MarketplaceApi, SellerMonth } from '@/core/services/marketplace-api';
import { LoadingComponent } from '@/shared/loading';

/** A creator's sales by month, and by where the platform collected sales tax for them. */
@Component({
  selector: 'app-seller-statement',
  imports: [LoadingComponent, LoadErrorComponent],
  template: `
    <section class="section" aria-labelledby="statement">
      <h2 id="statement" class="section-title">Your sales by month</h2>
      <p class="hint mt-2 mb-3">
        We collect sales tax from buyers where it is due and pay it to the state. It isn’t part of
        your share. Months are in UTC, and amounts include refunds up to now.
      </p>
      @if (months(); as rows) {
        @if (rows.length === 0) {
          <p class="text-sm text-fg-3">No sales yet.</p>
        } @else {
          <div class="panel overflow-x-auto" tabindex="0" role="group" aria-labelledby="statement">
            <table
              class="data-table [&_td:first-child]:pl-5 [&_td:last-child]:pr-5 [&_th:first-child]:pl-5 [&_th:last-child]:pr-5"
            >
              <thead>
                <tr>
                  <th scope="col">Month</th>
                  <th scope="col">Type</th>
                  <th scope="col">Sales tax for</th>
                  <th scope="col" class="text-right">Payments</th>
                  <th scope="col" class="text-right">Before tax</th>
                  <th scope="col" class="text-right">Tax collected</th>
                  <th scope="col" class="text-right">Returned to buyers</th>
                  <th scope="col" class="text-right">Your share</th>
                </tr>
              </thead>
              <tbody>
                @for (row of rows; track $index) {
                  <tr>
                    <td class="whitespace-nowrap">{{ month(row.month) }}</td>
                    <td class="whitespace-nowrap">{{ row.kind === 'tip' ? 'Tips' : 'Sales' }}</td>
                    <td class="whitespace-nowrap">{{ row.region ?? 'None due' }}</td>
                    <td class="text-right tabular-nums">{{ row.payments }}</td>
                    @for (amount of [row.net, row.tax, row.returned, row.share]; track $index) {
                      <td class="text-right whitespace-nowrap tabular-nums">
                        {{ money(amount, row.currency) }}
                      </td>
                    }
                  </tr>
                }
              </tbody>
            </table>
          </div>
        }
      } @else if (statement.error()) {
        <app-load-error
          message="We couldn’t load your sales."
          [busy]="statement.isLoading()"
          (retry)="statement.reload()"
        />
      } @else {
        <app-loading />
      }
    </section>
  `,
})
export class SellerStatement {
  private readonly api = inject(MarketplaceApi);
  protected readonly statement = rxResource({ stream: () => this.api.statement() });
  protected readonly months = computed<SellerMonth[] | undefined>(() =>
    this.statement.hasValue() ? this.statement.value() : undefined
  );
  protected readonly money = formatMoney;
  protected readonly month = (value: string) =>
    formatDate(value + '-01T00:00:00Z', { month: 'long', year: 'numeric', timeZone: 'UTC' });
}
