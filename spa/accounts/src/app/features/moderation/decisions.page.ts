import { Component, inject, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { RouterLink } from '@angular/router';
import { firstValueFrom } from 'rxjs';
import { type DateValue, formatDate } from '@jagveerllc/platform/i18n';
import { LoadMore, pagedList } from '@jagveerllc/platform/lists';
import { LoadErrorComponent } from '@jagveerllc/platform/ui';
import { APP_CONFIG } from '@/core/config/app-config';
import { OneAtATime } from '@/core/one-at-a-time';
import { ContentDecision, ModerationApi, itemLabel } from '@/core/services/moderation-api';
import { LoadingComponent } from '@/shared/loading';

/** `/decisions`: why something the person or their Team published was hidden, and asking for another look. */
@Component({
  selector: 'app-decisions-page',
  imports: [FormsModule, LoadErrorComponent, LoadMore, LoadingComponent, RouterLink],
  template: `
    <div class="page page-narrow">
      <p class="mb-4 text-sm"><a routerLink="/account" class="link">Your account</a></p>
      <header class="page-header">
        <div>
          <h1 class="page-title">Decisions about your content</h1>
          <p class="page-subtitle">
            What was hidden or shown again in the apps, for you and the teams you manage.
          </p>
        </div>
      </header>
      <p role="status" class="mb-3 text-sm">{{ message() || (busy() ? 'Working…' : '') }}</p>
      @if (decisions.error(); as error) {
        <app-load-error
          message="We couldn’t load the decisions."
          [detail]="error"
          (retry)="decisions.load()"
        />
      } @else if (decisions.loading()) {
        <app-loading />
      } @else {
        <ul #list class="grid gap-4" data-testid="decisions">
          @for (d of decisions.items(); track d.id) {
            <li class="card">
              <div class="flex flex-wrap items-start justify-between gap-2">
                <h2 class="section-title min-w-0 wrap-anywhere">{{ label(d) }}</h2>
                <span class="badge" [class.badge-warning]="d.hidden">{{
                  d.hidden ? 'Hidden' : 'Visible again'
                }}</span>
              </div>
              <p class="hint">
                @if (d.team) {
                  {{ d.team }} ·
                }
                <time [attr.datetime]="d.decidedAt">{{ date(d.decidedAt) }}</time>
              </p>
              @if (d.summary) {
                <p class="mt-3 text-sm wrap-anywhere text-fg-2">{{ d.summary }}</p>
              }
              <p class="mt-3 text-sm wrap-anywhere whitespace-pre-wrap text-fg">{{ why(d) }}</p>
              @if (d.url) {
                <p class="mt-3 text-sm"><a [href]="d.url" class="link">Open it</a></p>
              }
              @if (d.appealText) {
                <div class="notice mt-4 flex-col gap-1 text-sm wrap-anywhere">
                  <p class="whitespace-pre-wrap">{{ d.appealText }}</p>
                  <p class="hint">Your appeal · {{ date(d.appealedAt) }}</p>
                </div>
              } @else if (d.appealUntil) {
                @if (appealing() === d.id) {
                  <form class="mt-4" (ngSubmit)="appeal(d)">
                    <fieldset [disabled]="busy()">
                      <div class="field">
                        <label class="label" for="appeal">Why should a moderator look again?</label>
                        <textarea
                          id="appeal"
                          name="appeal"
                          class="textarea"
                          rows="4"
                          maxlength="2000"
                          [(ngModel)]="text"
                        ></textarea>
                        <p class="hint">You can appeal once. The answer is final.</p>
                      </div>
                      <div class="page-actions mt-3">
                        <button
                          type="button"
                          class="btn btn-secondary btn-sm"
                          (click)="appealing.set(null)"
                        >
                          Cancel
                        </button>
                        <button type="submit" class="btn btn-primary btn-sm">Send appeal</button>
                      </div>
                    </fieldset>
                  </form>
                } @else {
                  <div class="mt-4 flex flex-wrap items-center gap-3">
                    <button type="button" class="btn btn-secondary btn-sm" (click)="start(d)">
                      Appeal<span class="sr-only"> the decision about your {{ label(d) }}</span>
                    </button>
                    <span class="hint">Until {{ day(d.appealUntil) }}</span>
                  </div>
                }
              }
            </li>
          } @empty {
            <li class="panel empty-state py-10">
              <p class="empty-title">No decisions</p>
              <p class="empty-text">
                If something you published is hidden, you see why here and can ask for another look.
              </p>
            </li>
          }
        </ul>
        <app-load-more [list]="decisions" [within]="list" label="Load older" />
      }
    </div>
  `,
})
export class DecisionsPage {
  private readonly api = inject(ModerationApi);
  private readonly products = inject(APP_CONFIG).settings.products;
  private readonly requests = new OneAtATime();
  readonly busy = this.requests.busy;
  readonly message = this.requests.message;
  readonly decisions = pagedList<ContentDecision>({
    fetch: (cursor) => firstValueFrom(this.api.decisions(cursor)),
    noun: ['decision', 'decisions'],
    key: (decision) => `${decision.id}`,
  });
  readonly appealing = signal<number | null>(null);
  readonly date = (value: DateValue) => formatDate(value, 'monthDayTime');
  readonly day = formatDate;
  text = '';

  constructor() {
    void this.decisions.load();
  }

  label(decision: ContentDecision): string {
    return itemLabel(decision, this.products);
  }

  why(decision: ContentDecision): string {
    return decision.automatic
      ? 'Several people reported it, so it is hidden until a moderator has looked at it.'
      : (decision.reason ?? '');
  }

  start(decision: ContentDecision): void {
    this.text = '';
    this.message.set('');
    this.appealing.set(decision.id);
  }

  async appeal(decision: ContentDecision): Promise<void> {
    const text = this.text.trim();
    if (!text) {
      this.message.set('Write why a moderator should look again.');
      return;
    }
    const sent = await this.requests.run(() => firstValueFrom(this.api.appeal(decision.id, text)));
    if (!sent) return;
    this.appealing.set(null);
    this.decisions.replace(`${decision.id}`, {
      ...decision,
      appealText: text,
      appealedAt: new Date().toISOString(),
      appealUntil: null,
    });
    this.message.set('Sent. You get an email with the answer.');
  }
}
