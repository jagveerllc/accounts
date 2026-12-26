import { Component, inject, signal } from '@angular/core';
import { RouterLink } from '@angular/router';
import { firstValueFrom } from 'rxjs';
import { type DateValue, formatDate } from '@jagveerllc/platform/i18n';
import { LoadMore, pagedList } from '@jagveerllc/platform/lists';
import { LoadErrorComponent } from '@jagveerllc/platform/ui';
import { APP_CONFIG } from '@/core/config/app-config';
import { CaseSummary, ModerationApi, itemLabel } from '@/core/services/moderation-api';
import { LoadingComponent } from '@/shared/loading';

/** `/moderation`: what people reported in every app, for the installation's operators (saas-design.md 12.18). */
@Component({
  selector: 'app-cases-page',
  imports: [LoadErrorComponent, LoadMore, LoadingComponent, RouterLink],
  template: `
    <div class="page page-narrow">
      <header class="page-header">
        <div>
          <h1 class="page-title">Reports</h1>
          <p class="page-subtitle">
            What people reported in the apps, urgent ones first. Three people hide an item until you
            decide.
          </p>
        </div>
        <div class="segmented" role="group" aria-label="Which reports">
          @for (option of options; track option.label) {
            <button
              type="button"
              class="segment"
              [class.segment-active]="closed() === option.closed"
              [attr.aria-pressed]="closed() === option.closed"
              (click)="show(option.closed)"
            >
              {{ option.label }}
            </button>
          }
        </div>
      </header>
      @if (cases.error(); as error) {
        <app-load-error
          message="We couldn’t load the reports."
          [detail]="error"
          (retry)="cases.load()"
        />
      } @else if (cases.loading()) {
        <app-loading />
      } @else {
        <ul #list class="card-flush" data-testid="cases">
          @for (c of cases.items(); track c.id) {
            <li class="list-row flex-wrap gap-x-4 gap-y-1">
              <div class="min-w-0 flex-1">
                <a [routerLink]="['/moderation', c.id]" class="link wrap-anywhere">{{
                  c.summary || label(c)
                }}</a>
                <p class="hint wrap-anywhere">
                  {{ label(c) }} by {{ c.author.name }} · {{ c.reports }}
                  {{ c.reports === 1 ? 'report' : 'reports' }} ·
                  <time [attr.datetime]="c.closedAt ?? c.openedAt">{{
                    date(c.closedAt ?? c.openedAt)
                  }}</time>
                </p>
              </div>
              @if (c.urgent) {
                <span class="badge badge-danger">Urgent</span>
              }
              @if (c.state === 'appealed') {
                <span class="badge badge-warning">Appealed</span>
              }
              @if (c.hidden) {
                <span class="badge">Hidden</span>
              }
            </li>
          } @empty {
            <li class="list-row hint">
              {{ closed() ? 'No reports have been decided yet.' : 'Nothing is waiting.' }}
            </li>
          }
        </ul>
        <app-load-more [list]="cases" [within]="list" />
      }
    </div>
  `,
})
export class CasesPage {
  private readonly api = inject(ModerationApi);
  private readonly products = inject(APP_CONFIG).settings.products;
  readonly options = [
    { label: 'Waiting', closed: false },
    { label: 'Decided', closed: true },
  ];
  readonly closed = signal(false);
  readonly cases = pagedList<CaseSummary>({
    fetch: (cursor) => firstValueFrom(this.api.cases(this.closed(), cursor)),
    noun: ['report', 'reports'],
  });
  readonly date = (value: DateValue) => formatDate(value, 'monthDayTime');

  constructor() {
    void this.cases.load();
  }

  label(item: CaseSummary): string {
    return itemLabel(item, this.products);
  }

  show(closed: boolean): void {
    this.closed.set(closed);
    void this.cases.load();
  }
}
