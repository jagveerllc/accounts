import { Component, inject, input, signal } from '@angular/core';
import { rxResource } from '@angular/core/rxjs-interop';
import { FormsModule } from '@angular/forms';
import { firstValueFrom } from 'rxjs';
import { AccountsApi } from '@/core/services/accounts-api';
import {
  CreatedInviteLink,
  InviteLink,
  InviteLinkRole,
  ROLE_DESCRIPTIONS,
  ROLE_LABELS,
  Workspace,
} from '@/core/services/api.types';
import { ConfirmDialogComponent, LoadErrorComponent, ToastService } from '@jagveerllc/platform/ui';
import { Confirmation } from '@/core/confirmation';
import { OneAtATime } from '@/core/one-at-a-time';
import { formatDate } from '@jagveerllc/platform/i18n';
import { workspaceLabel } from '@/core/format';

export const LINK_LIFETIMES = [1, 7, 14, 30] as const;
export const MAX_LINK_USES = 400;
const DAY_MS = 24 * 60 * 60 * 1000;

/** How long a link was made to last, for renewing it with the same settings (1 to 30 days). */
export function lifetimeDays(link: InviteLink): number {
  const from = Date.parse(link.renewedAt ?? link.createdAt);
  const days = Math.round((Date.parse(link.expiresAt) - from) / DAY_MS);
  return Math.min(30, Math.max(1, Number.isFinite(days) ? days : 7));
}

/**
 * A Team's invite links, on the Members page for Owners and Admins (docs/api.md, "Joining a Team"): create one for
 * Members or Viewers with an expiry and a number of uses, copy it once (only its hash is kept), renew or revoke it.
 */
@Component({
  selector: 'app-invite-links',
  imports: [FormsModule, ConfirmDialogComponent, LoadErrorComponent],
  template: `
    <section class="mt-10" aria-labelledby="invite-links-title">
      <div class="section-header">
        <h2 id="invite-links-title" class="section-title">
          Invite links
          <span class="ml-1 font-sans text-sm font-normal text-fg-3">{{
            links.hasValue() ? links.value().length : ''
          }}</span>
        </h2>
        @if (!creating()) {
          <button
            type="button"
            class="btn btn-sm btn-secondary"
            [disabled]="links.isLoading()"
            (click)="openCreate()"
            data-testid="new-invite-link"
          >
            Create link
          </button>
        }
      </div>
      <p class="mb-4 text-sm text-fg-2">
        Anyone with an invite link and a verified email can join {{ workspace().name }} with its
        role, until it expires or has been used as many times as it allows. Share it only where you
        would share the team.
      </p>

      @if (creating()) {
        <form class="card mb-4" (ngSubmit)="create()" data-testid="invite-link-form">
          <div class="grid gap-3 sm:grid-cols-3">
            <div>
              <label class="label" for="link-role">Role</label>
              <select id="link-role" name="role" class="select" [(ngModel)]="role">
                @for (r of roles; track r) {
                  <option [value]="r">{{ roleLabels[r] }}</option>
                }
              </select>
            </div>
            <div>
              <label class="label" for="link-expiry">Expires after</label>
              <select
                id="link-expiry"
                name="expiresInDays"
                class="select"
                [(ngModel)]="expiresInDays"
              >
                @for (days of lifetimes; track days) {
                  <option [ngValue]="days">{{ days === 1 ? '1 day' : days + ' days' }}</option>
                }
              </select>
            </div>
            <div>
              <label class="label" for="link-uses">Number of uses</label>
              <input
                id="link-uses"
                [attr.aria-invalid]="validUses() ? null : 'true'"
                [attr.aria-describedby]="validUses() ? 'link-hint' : 'link-hint link-uses-error'"
                name="maxUses"
                type="number"
                class="input"
                min="1"
                [max]="maxUsesLimit"
                [(ngModel)]="maxUses"
                required
              />
            </div>
          </div>
          @if (!validUses()) {
            <p id="link-uses-error" class="field-error" role="alert">
              Enter a whole number from 1 to {{ maxUsesLimit }}.
            </p>
          }
          <p id="link-hint" class="hint">
            {{ roleLabels[role] }}: {{ roleDescriptions[role] }} At most {{ maxUsesLimit }} uses.
          </p>
          @if (createError(); as message) {
            <p class="field-error" role="alert">{{ message }}</p>
          }
          <div class="mt-4 flex justify-end gap-2">
            <button type="button" class="btn btn-ghost" (click)="creating.set(false)">
              Cancel
            </button>
            <button type="submit" class="btn btn-primary" [disabled]="busy() || !validUses()">
              @if (busy()) {
                <span class="spinner spinner-sm"></span>
              }
              Create link
            </button>
          </div>
        </form>
      }

      @if (shown(); as created) {
        <div class="notice notice-success mb-4 flex-col items-start" data-testid="invite-link-url">
          <p class="text-fg">
            Copy this link now: it isn't shown again. Renew the link if you lose it.
          </p>
          <div class="flex w-full flex-wrap items-center gap-2">
            <code class="code min-w-0 flex-1 text-xs break-all text-fg-2">{{ created.url }}</code>
            <button type="button" class="btn btn-sm btn-secondary" (click)="copy(created.url)">
              Copy link
            </button>
          </div>
        </div>
      }

      @if (links.error()) {
        <app-load-error
          compact
          message="We couldn’t load the invite links."
          [busy]="links.isLoading()"
          (retry)="links.reload()"
        />
      } @else if (links.hasValue() && links.value().length === 0) {
        <p class="panel px-5 py-4 text-sm text-fg-3">No invite links.</p>
      } @else if (links.hasValue()) {
        <ul class="card-flush" data-testid="invite-links">
          @for (link of links.value(); track link.id) {
            <li
              class="list-row flex-wrap justify-between gap-y-2"
              [attr.data-link]="link.id"
              [attr.data-status]="link.status"
            >
              <div class="min-w-0">
                <p class="flex items-center gap-2 text-sm text-fg">
                  {{ roleLabels[link.role] }}
                  <span class="badge" [class.badge-accent]="link.status === 'active'">{{
                    statusLabel(link)
                  }}</span>
                </p>
                <p class="text-xs text-fg-3 tabular-nums">
                  {{ link.useCount }} of {{ link.maxUses }} uses ·
                  {{ link.status === 'expired' ? 'expired' : 'expires' }}
                  {{ date(link.expiresAt) }} ·
                  {{
                    link.renewedAt
                      ? 'renewed ' + date(link.renewedAt)
                      : 'created ' + date(link.createdAt)
                  }}
                  {{ link.createdBy ? 'by ' + link.createdBy : '' }}
                </p>
              </div>
              <div class="flex shrink-0 gap-1">
                <button
                  type="button"
                  class="btn btn-sm btn-ghost"
                  (click)="renewal.ask(link)"
                  [attr.aria-label]="
                    'Renew the ' + roleLabels[link.role] + ' link created ' + date(link.createdAt)
                  "
                >
                  Renew
                </button>
                <button
                  type="button"
                  class="btn btn-sm btn-ghost"
                  (click)="revocation.ask(link)"
                  [attr.aria-label]="
                    'Revoke the ' + roleLabels[link.role] + ' link created ' + date(link.createdAt)
                  "
                >
                  Revoke
                </button>
              </div>
            </li>
          }
        </ul>
      }
    </section>

    @if (renewal.target(); as link) {
      <app-confirm-dialog
        class="wrap-anywhere"
        [title]="'Renew this link to ' + label(workspace()) + '?'"
        [message]="renewMessage(link)"
        confirmLabel="Renew link"
        [destructive]="false"
        [busy]="renewal.busy()"
        [error]="renewal.error()"
        (confirmed)="renew()"
        (cancelled)="renewal.cancel()"
      />
    }
    @if (revocation.target(); as link) {
      <app-confirm-dialog
        class="wrap-anywhere"
        [title]="'Revoke this link to ' + label(workspace()) + '?'"
        message="Nobody can join with it any more. People who already joined stay members."
        confirmLabel="Revoke link"
        [busy]="revocation.busy()"
        [error]="revocation.error()"
        (confirmed)="revoke()"
        (cancelled)="revocation.cancel()"
      />
    }
  `,
})
export class InviteLinksSection {
  private readonly api = inject(AccountsApi);
  private readonly toast = inject(ToastService);

  readonly workspace = input.required<Workspace>();
  readonly label = workspaceLabel;

  readonly roleLabels = ROLE_LABELS;
  readonly roleDescriptions = ROLE_DESCRIPTIONS;
  readonly roles: readonly InviteLinkRole[] = ['member', 'viewer'];
  readonly lifetimes = LINK_LIFETIMES;
  readonly maxUsesLimit = MAX_LINK_USES;

  readonly links = rxResource({
    params: () => this.workspace().id,
    stream: ({ params: id }) => this.api.inviteLinks(id),
  });
  readonly creating = signal(false);
  private readonly creation = new OneAtATime();
  readonly busy = this.creation.busy;
  readonly createError = this.creation.message;
  /** The link just created or renewed, with its address (shown this once). */
  readonly shown = signal<CreatedInviteLink | null>(null);
  readonly renewal = new Confirmation<InviteLink>();
  readonly revocation = new Confirmation<InviteLink>();

  role: InviteLinkRole = 'member';
  expiresInDays = 7;
  maxUses = 50;

  validUses(): boolean {
    return Number.isInteger(this.maxUses) && this.maxUses >= 1 && this.maxUses <= MAX_LINK_USES;
  }

  openCreate(): void {
    this.role = 'member';
    this.expiresInDays = 7;
    this.maxUses = 50;
    this.createError.set('');
    this.creating.set(true);
  }

  async create(): Promise<void> {
    if (!this.validUses()) return;
    await this.creation.run(async () => {
      const { role, expiresInDays, maxUses } = this;
      this.shown.set(
        await firstValueFrom(
          this.api.createInviteLink(this.workspace().id, { role, expiresInDays, maxUses })
        )
      );
      this.creating.set(false);
      this.links.reload();
    });
  }

  async renew(): Promise<void> {
    await this.renewal.confirm(async (link) => {
      const settings = { expiresInDays: lifetimeDays(link), maxUses: link.maxUses };
      this.shown.set(
        await firstValueFrom(this.api.renewInviteLink(this.workspace().id, link.id, settings))
      );
      this.links.reload();
    });
  }

  async revoke(): Promise<void> {
    await this.revocation.confirm(async ({ id }) => {
      await firstValueFrom(this.api.revokeInviteLink(this.workspace().id, id));
      if (this.shown()?.link.id === id) this.shown.set(null);
      this.toast.success('Link revoked.');
      this.links.reload();
    });
  }

  async copy(url: string): Promise<void> {
    try {
      await navigator.clipboard.writeText(url);
      this.toast.success('Link copied.');
    } catch {
      this.toast.info('Select the link and copy it.');
    }
  }

  renewMessage(link: InviteLink): string {
    const days = lifetimeDays(link);
    return (
      `The link gets a new address and the current one stops working. The new one works for ${days} ` +
      `${days === 1 ? 'day' : 'days'} and ${link.maxUses} ${link.maxUses === 1 ? 'use' : 'uses'}.`
    );
  }

  statusLabel(link: InviteLink): string {
    switch (link.status) {
      case 'active':
        return 'Active';
      case 'usedUp':
        return 'Used up';
      case 'revoked':
        return 'Revoked';
      default:
        return 'Expired';
    }
  }

  date(value: string): string {
    return formatDate(value);
  }
}
