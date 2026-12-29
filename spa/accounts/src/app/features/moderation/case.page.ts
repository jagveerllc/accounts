import { Component, inject, input, signal } from '@angular/core';
import { rxResource } from '@angular/core/rxjs-interop';
import { FormsModule } from '@angular/forms';
import { Router, RouterLink } from '@angular/router';
import { AuthService } from '@/core/auth';
import { Observable, firstValueFrom, switchMap } from 'rxjs';
import { errorMessage, problemCode } from '@jagveerllc/platform/http';
import { type DateValue, formatDate } from '@jagveerllc/platform/i18n';
import { LoadErrorComponent } from '@jagveerllc/platform/ui';
import { APP_CONFIG } from '@/core/config/app-config';
import { keyLabel } from '@/core/format';
import { OneAtATime } from '@/core/one-at-a-time';
import {
  CaseSummary,
  ModerationApi,
  ModerationCase,
  itemLabel,
} from '@/core/services/moderation-api';
import { LoadingComponent } from '@/shared/loading';
import { ClearProfileSection } from './clear-profile.section';

/**
 * `/moderation/:id`: one reported item with everything a moderator needs. The only decision is hidden or visible, with a
 * reason; suspending the author is the same decision on their profile. Texts and pictures come from people, so they are
 * shown as text and images only.
 */
@Component({
  selector: 'app-case-page',
  imports: [ClearProfileSection, FormsModule, LoadErrorComponent, LoadingComponent, RouterLink],
  template: `
    <div class="page page-narrow">
      <p class="mb-4 text-sm"><a routerLink="/moderation" class="link">All reports</a></p>
      <p role="status" class="mb-3 text-sm">{{ message() || (busy() ? 'Working…' : '') }}</p>
      @if (signInNeeded()) {
        <button type="button" class="btn-primary" (click)="signIn()">Sign in again</button>
      }
      @if (case.error(); as error) {
        <app-load-error
          message="We couldn’t load this report."
          [detail]="problem(error)"
          (retry)="case.reload()"
        />
      } @else if (case.value(); as c) {
        <header class="page-header">
          <div>
            <h1 class="page-title wrap-anywhere">{{ label(c) }} by {{ c.author.name }}</h1>
            <p class="page-subtitle">
              {{
                c.state === 'closed'
                  ? 'Decided ' + date(c.closedAt)
                  : 'Waiting since ' + date(c.openedAt)
              }}
            </p>
          </div>
          <div class="flex gap-2">
            @if (c.urgent) {
              <span class="badge badge-danger">Urgent</span>
            }
            @if (c.state === 'appealed') {
              <span class="badge badge-warning">Appealed</span>
            }
            <span class="badge">{{ c.hidden ? 'Hidden' : 'Visible' }}</span>
          </div>
        </header>

        <section class="card" aria-labelledby="item-title">
          <h2 class="section-title" id="item-title">What was reported</h2>
          @if (c.url) {
            @if (c.title) {
              <p class="mt-3 font-medium wrap-anywhere text-fg">{{ c.title }}</p>
            }
            @if (c.text) {
              <p class="mt-3 text-sm wrap-anywhere whitespace-pre-wrap text-fg">{{ c.text }}</p>
            }
            @if (c.images.length) {
              <ul class="mt-4 flex flex-wrap gap-3">
                @for (image of c.images; track $index) {
                  <li>
                    <img
                      class="max-h-72 max-w-full rounded-lg border border-line"
                      [src]="'data:' + image.type + ';base64,' + image.data"
                      [alt]="'Reported picture ' + ($index + 1) + ' of ' + c.images.length"
                    />
                  </li>
                }
              </ul>
            }
            @if (c.context) {
              <h3 class="eyebrow mt-5">Around it</h3>
              <p
                class="mt-1 text-sm wrap-anywhere whitespace-pre-wrap text-fg-2"
                [textContent]="c.context"
              ></p>
            }
            <p class="mt-4 text-sm">
              <a [href]="c.url" class="link" target="_blank" rel="noopener noreferrer"
                >Open it in the app</a
              >
            </p>
          } @else {
            <p class="hint">The copy was deleted. It is kept for 90 days after a decision.</p>
          }
        </section>

        @if (c.reports.length) {
          <section class="card mt-6" aria-labelledby="reports-title">
            <h2 class="section-title" id="reports-title">Reports</h2>
            <ul class="mt-2 divide-y divide-line text-sm">
              @for (r of c.reports; track r.id) {
                <li class="py-3 wrap-anywhere">
                  <span class="text-fg">{{ words(r.category) }}</span>{{
                    r.reason ? ': ' + r.reason : ''
                  }}
                  <p class="hint">
                    {{ r.reporterName }} · {{ date(r.createdAt) }}
                    @if (!r.waiting) {
                      · Before the last decision
                    }
                  </p>
                </li>
              }
            </ul>
          </section>
        }

        @if (c.decisions.length) {
          <section class="card mt-6" aria-labelledby="decisions-title">
            <h2 class="section-title" id="decisions-title">Decisions so far</h2>
            <ul class="mt-2 divide-y divide-line text-sm">
              @for (d of c.decisions; track d.id) {
                <li class="py-3 wrap-anywhere">
                  <span class="text-fg">{{ d.hidden ? 'Hidden' : 'Visible' }}</span>{{
                    d.reason ? ': ' + d.reason : ''
                  }}
                  <p class="hint">
                    {{ d.moderator ?? 'After several reports' }} · {{ date(d.decidedAt) }}
                  </p>
                  @if (d.appeal; as appeal) {
                    <div class="notice mt-2 flex-col gap-1">
                      <p class="whitespace-pre-wrap">{{ appeal.text }}</p>
                      <p class="hint">Appeal by {{ appeal.name }} · {{ date(appeal.createdAt) }}</p>
                    </div>
                  }
                </li>
              }
            </ul>
          </section>
        }

        <section class="card mt-6" aria-labelledby="decide-title">
          <h2 class="section-title" id="decide-title">Decide</h2>
          @if (c.identityDelegated && c.kind === 'profile') {
            <p class="hint mt-3">Profile decisions are reviewed in Administration.</p>
          } @else if (c.canDecide) {
            @if (c.own) {
              <p class="hint mt-3">
                This is yours or your team's. You decide because there is no other moderator.
              </p>
            }
            <fieldset class="mt-3" [disabled]="busy()">
              <div class="field">
                <label class="label" for="reason">Reason</label>
                <textarea
                  id="reason"
                  class="textarea"
                  rows="3"
                  maxlength="1000"
                  [(ngModel)]="reason"
                  aria-describedby="reason-hint"
                ></textarea>
                <p class="hint" id="reason-hint">
                  {{ c.author.name }} reads it when something is hidden or shown again. They never
                  see who reported it.
                </p>
              </div>
              <div class="page-actions mt-4">
                @if (c.kind !== 'profile') {
                  @if (c.state !== 'closed' || c.hidden) {
                    <button type="button" class="btn btn-secondary" (click)="decide(false)">
                      {{ c.hidden ? 'Show it again' : 'Leave it visible' }}
                    </button>
                  }
                  @if (c.state !== 'closed' || !c.hidden) {
                    <button type="button" class="btn btn-primary" (click)="decide(true)">
                      {{ c.hidden ? 'Keep it hidden' : 'Hide it' }}
                    </button>
                  }
                } @else if (c.state !== 'closed' && !c.hidden) {
                  <button type="button" class="btn btn-secondary" (click)="decide(false)">
                    Leave it visible
                  </button>
                } @else if (c.state !== 'closed') {
                  <button type="button" class="btn btn-secondary" (click)="decide(true)">
                    Keep the suspension
                  </button>
                }
                @if (!c.own && !c.identityDelegated) {
                  <button
                    type="button"
                    class="btn btn-danger-subtle"
                    (click)="suspend(!c.authorHidden)"
                  >
                    {{ c.authorHidden ? 'End the suspension of ' : 'Suspend ' }}{{ c.author.name }}
                  </button>
                }
              </div>
              @if (!c.own && !c.identityDelegated) {
                <p class="hint mt-3">
                  {{
                    c.authorHidden
                      ? 'Suspended: everything they published is hidden in every app.'
                      : 'Suspending hides everything they published in every app, and they can’t publish more.'
                  }}
                  Their private work, and what they shared with named people, stays open.
                  @if (!c.accessDelegated) {
                    To stop an app for them completely, use
                    <a
                      class="link"
                      routerLink="/operator"
                      [queryParams]="{ workspace: c.author.workspaceId }"
                      >Instance access</a
                    >.
                  }
                </p>
              }
            </fieldset>
          } @else {
            <p class="hint">This is yours or your team's. Another moderator decides.</p>
          }
        </section>

        @if (!c.own && !c.identityDelegated) {
          <app-clear-profile [profileId]="c.kind === 'agent' ? c.itemId : c.author.workspaceId" />
        }

        @if (c.otherCases.length) {
          <section class="card mt-6" aria-labelledby="others-title">
            <h2 class="section-title" id="others-title">Other reports about {{ c.author.name }}</h2>
            <ul class="mt-2 divide-y divide-line text-sm">
              @for (other of c.otherCases; track other.id) {
                <li class="flex flex-wrap items-center gap-2 py-3">
                  <a
                    [routerLink]="['/moderation', other.id]"
                    class="link min-w-0 flex-1 wrap-anywhere"
                    >{{ other.summary || label(other) }}</a
                  >
                  <span class="badge">{{ other.hidden ? 'Hidden' : 'Visible' }}</span>
                </li>
              }
            </ul>
          </section>
        }
      } @else {
        <app-loading />
      }
    </div>
  `,
})
export class CasePage {
  private readonly api = inject(ModerationApi);
  private readonly auth = inject(AuthService);
  private readonly router = inject(Router);
  readonly signInNeeded = signal(false);

  signIn(): void {
    void this.auth.login(this.router.url, { reauthenticate: true });
  }

  private readonly products = inject(APP_CONFIG).settings.products;
  private readonly requests = new OneAtATime((error) => {
    // Someone reported a newer copy. The moderator sees it before they decide.
    if (problemCode(error) === 'sign-in-needed') this.signInNeeded.set(true);
    if (problemCode(error) === 'case-changed') this.case.reload();
    return errorMessage(error);
  });
  /** From the route. */
  readonly id = input.required<string>();
  readonly case = rxResource({
    params: () => this.id(),
    stream: ({ params: id }) => this.api.case(id),
  });
  readonly busy = this.requests.busy;
  readonly message = this.requests.message;
  readonly problem = errorMessage;
  readonly date = (value: DateValue) => formatDate(value, 'monthDayTime');
  readonly words = keyLabel;
  reason = '';

  label(item: CaseSummary | ModerationCase): string {
    return itemLabel(item, this.products);
  }

  decide(hidden: boolean): Promise<void> {
    return this.send((c, reason) => this.api.decide(c.id, c.version, hidden, reason));
  }

  suspend(hidden: boolean): Promise<void> {
    return this.send((c, reason) =>
      this.api
        .decideProfile(c.author.workspaceId, hidden, reason)
        .pipe(switchMap(() => this.api.case(c.id)))
    );
  }

  private async send(
    decision: (item: ModerationCase, reason: string) => Observable<ModerationCase>
  ): Promise<void> {
    const reason = this.reason.trim();
    if (!reason) {
      this.message.set('Write a reason first.');
      return;
    }
    const saved = await this.requests.run(async () =>
      this.case.set(await firstValueFrom(decision(this.case.value()!, reason)))
    );
    if (saved) {
      this.reason = '';
      this.message.set('Saved. The apps follow within a minute.');
    }
  }
}
