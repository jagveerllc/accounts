import { Component, input } from '@angular/core';
import { formatPrice } from '@/core/billing/plans';
import { formatDate } from '@jagveerllc/platform/i18n';
import { Invoice } from '@/core/services/api.types';

const STATUSES: Record<string, { label: string; badge: string }> = {
  paid: { label: 'Paid', badge: 'badge badge-success' },
  open: { label: 'Due', badge: 'badge badge-warning' },
  uncollectible: { label: 'Uncollectible', badge: 'badge' },
  void: { label: 'Void', badge: 'badge' },
};

/** The workspace's latest invoices, with Stripe's page and PDF for each. */
@Component({
  selector: 'app-invoices-section',
  template: `
    <section class="mt-6" aria-labelledby="invoices-title">
      <div class="section-header">
        <h2 id="invoices-title" class="section-title">Invoices</h2>
      </div>
      <div class="panel overflow-x-auto">
        <table
          class="data-table [&_td:first-child]:pl-5 [&_td:last-child]:pr-5 [&_th:first-child]:pl-5 [&_th:last-child]:pr-5"
        >
          <thead>
            <tr>
              <th>Date</th>
              <th>Number</th>
              <th>Status</th>
              <th class="text-right">Amount</th>
              <th class="relative"><span class="sr-only">Links</span></th>
            </tr>
          </thead>
          <tbody>
            @for (i of invoices(); track i.id) {
              <tr [attr.data-invoice]="i.id">
                <td class="whitespace-nowrap text-fg-2">{{ date(i.created) }}</td>
                <td class="mono text-xs whitespace-nowrap text-fg-2">{{ i.number ?? '' }}</td>
                <td class="whitespace-nowrap">
                  <span [class]="statuses[i.status]?.badge ?? 'badge'">{{
                    statuses[i.status]?.label ?? i.status
                  }}</span>
                </td>
                <td class="text-right whitespace-nowrap text-fg tabular-nums">
                  {{ money(i.total, i.currency) }}
                </td>
                <td class="text-right whitespace-nowrap">
                  @if (i.hostedUrl) {
                    <a class="link" [href]="i.hostedUrl" target="_blank" rel="noopener noreferrer"
                      >{{ i.status === 'open' ? 'Pay' : 'View'
                      }}<span class="sr-only"> invoice {{ i.number ?? date(i.created) }}</span></a
                    >
                  }
                  @if (i.pdfUrl) {
                    <a class="link ml-3" [href]="i.pdfUrl" target="_blank" rel="noopener noreferrer"
                      >PDF<span class="sr-only">
                        of invoice {{ i.number ?? date(i.created) }}</span
                      ></a
                    >
                  }
                </td>
              </tr>
            }
          </tbody>
        </table>
      </div>
    </section>
  `,
})
export class InvoicesSection {
  readonly invoices = input.required<Invoice[]>();
  readonly statuses: Partial<typeof STATUSES> = STATUSES;
  readonly date = formatDate;
  readonly money = formatPrice;
}
