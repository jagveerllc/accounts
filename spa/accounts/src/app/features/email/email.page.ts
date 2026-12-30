import { Component, computed, inject, linkedSignal } from '@angular/core';
import { rxResource } from '@angular/core/rxjs-interop';
import { firstValueFrom } from 'rxjs';
import { errorMessage } from '@jagveerllc/platform/http';
import { LoadErrorComponent, ToastService, trackUnsavedChanges } from '@jagveerllc/platform/ui';
import { OneAtATime } from '@/core/one-at-a-time';
import { AccountsApi } from '@/core/services/accounts-api';
import { DigestFrequency, NotificationPreferences } from '@/core/services/api.types';
import { LoadingComponent } from '@/shared/loading';
import { InvitationEmailsSection } from './invitation-emails.section';

type AlertKind = 'includedUsage' | 'spendLimit';

/**
 * `/email`: what the person is emailed about, once for every app (saas-design.md 12.17): messages about them, summaries,
 * and the usage alerts they get as an Owner or Admin. The apps link here (`?product=`).
 */
@Component({
  selector: 'app-email-page',
  imports: [InvitationEmailsSection, LoadErrorComponent, LoadingComponent],
  template: `
    <div class="page">
      <div class="page-narrow">
        <div class="page-header">
          <div>
            <h1 class="page-title">Email</h1>
            <p class="page-subtitle">
              Choose what you're emailed about. Your choice covers every app.
            </p>
          </div>
        </div>

        @if (preferences.error(); as error) {
          <app-load-error
            message="We couldn’t load your email settings."
            [detail]="problem(error)"
            (retry)="preferences.reload()"
          />
        } @else if (chosen(); as mine) {
          <form (submit)="save($event)">
            <section class="card" aria-labelledby="apps-title">
              <h2 id="apps-title" class="section-title">From your apps</h2>
              <div class="mt-4 flex items-start gap-2.5">
                <input
                  id="activity"
                  type="checkbox"
                  class="checkbox mt-0.5"
                  [checked]="mine.activity"
                  (change)="change({ activity: $any($event.target).checked })"
                  aria-describedby="activity-hint"
                />
                <div>
                  <label for="activity" class="text-sm font-medium text-fg"
                    >Messages about you</label
                  >
                  <p id="activity-hint" class="text-sm text-fg-3">
                    When something needs you or concerns you, such as a reply, a mention or a
                    finished run.
                  </p>
                </div>
              </div>
              <div class="mt-5 max-w-xs">
                <label for="digest" class="label">Summaries</label>
                <select
                  id="digest"
                  class="select"
                  [value]="mine.digest"
                  (change)="change({ digest: $any($event.target).value })"
                  aria-describedby="digest-hint"
                >
                  @for (option of digests; track option.value) {
                    <option [value]="option.value" [selected]="option.value === mine.digest">
                      {{ option.label }}
                    </option>
                  }
                </select>
              </div>
              <p id="digest-hint" class="mt-1.5 text-sm text-fg-3">
                What's new since the last one, from each app that has something to tell you.
              </p>
            </section>

            <section class="card mt-6" aria-labelledby="alerts-title">
              <h2 id="alerts-title" class="section-title">Usage alerts</h2>
              <p class="mt-1 text-sm text-fg-2">For the workspaces you own or manage.</p>
              @for (alert of alerts; track alert.kind) {
                <fieldset class="mt-5">
                  <legend class="text-sm font-medium text-fg">{{ alert.label }}</legend>
                  <p class="text-sm text-fg-3">{{ alert.description }}</p>
                  <div class="mt-2 flex flex-wrap gap-x-6 gap-y-2">
                    @for (threshold of mine.usageAlerts.thresholds; track threshold) {
                      <div class="flex items-center gap-2.5">
                        <input
                          type="checkbox"
                          class="checkbox"
                          [id]="alert.kind + '-' + threshold"
                          [checked]="mine.usageAlerts[alert.kind].includes(threshold)"
                          (change)="toggle(alert.kind, threshold)"
                        />
                        <label [for]="alert.kind + '-' + threshold" class="text-sm text-fg"
                          >At {{ threshold }}%</label
                        >
                      </div>
                    }
                  </div>
                </fieldset>
              }
            </section>

            <p class="mt-6 text-sm text-fg-3">
              Emails about your account, your teams and decisions about what you published are
              always sent.
            </p>
            @if (saving.message(); as message) {
              <p class="field-error mt-3" role="alert">{{ message }}</p>
            }
            <div class="mt-5 flex justify-end">
              <button
                type="submit"
                class="btn btn-primary"
                [disabled]="!dirty() || saving.busy()"
                data-testid="save-email"
              >
                @if (saving.busy()) {
                  <span class="spinner spinner-sm" aria-hidden="true"></span>
                }
                Save
              </button>
            </div>
          </form>
          <app-invitation-emails />
        } @else {
          <app-loading />
        }
      </div>
    </div>
  `,
})
export class EmailPage {
  private readonly api = inject(AccountsApi);
  private readonly toast = inject(ToastService);

  readonly digests: { value: DigestFrequency; label: string }[] = [
    { value: 'off', label: 'Off' },
    { value: 'weekly', label: 'Every week' },
    { value: 'daily', label: 'Every day' },
  ];
  readonly alerts: { kind: AlertKind; label: string; description: string }[] = [
    {
      kind: 'includedUsage',
      label: 'Included usage',
      description: 'When a workspace has used this share of its included usage for the period.',
    },
    {
      kind: 'spendLimit',
      label: 'Spend limit',
      description: "When a workspace's on-demand usage reaches this share of its spend limit.",
    },
  ];

  readonly preferences = rxResource({ stream: () => this.api.notificationPreferences() });
  private readonly saved = computed(() =>
    this.preferences.hasValue() ? this.preferences.value() : null
  );
  /** What the form shows: what the server has until the person changes it. */
  readonly chosen = linkedSignal(() => this.saved());
  readonly dirty = computed(() => JSON.stringify(this.saved()) !== JSON.stringify(this.chosen()));
  readonly saving = new OneAtATime();
  readonly problem = errorMessage;

  constructor() {
    trackUnsavedChanges(() => this.dirty());
  }

  change(part: Partial<NotificationPreferences>): void {
    this.chosen.update((current) => current && { ...current, ...part });
  }

  /** Thresholds stay in ascending order, as the server keeps them. */
  toggle(kind: AlertKind, threshold: number): void {
    const { usageAlerts } = this.chosen()!;
    const chosen = usageAlerts.thresholds.filter(
      (t) => usageAlerts[kind].includes(t) !== (t === threshold)
    );
    this.change({ usageAlerts: { ...usageAlerts, [kind]: chosen } });
  }

  async save(event: Event): Promise<void> {
    event.preventDefault();
    if (!this.dirty()) return;
    await this.saving.run(async () => {
      this.preferences.set(
        await firstValueFrom(this.api.updateNotificationPreferences(this.chosen()!))
      );
      this.toast.success('Saved.');
    });
  }
}
