import { Component, computed, effect, inject, signal } from '@angular/core';
import { rxResource } from '@angular/core/rxjs-interop';
import { FormsModule } from '@angular/forms';
import { ActivatedRoute, Router, RouterLink } from '@angular/router';
import { firstValueFrom } from 'rxjs';
import { errorMessage, problemCode } from '@jagveerllc/platform/http';
import { AuthService } from '@/core/auth';
import { APP_CONFIG } from '@/core/config/app-config';
import { AccountsApi } from '@/core/services/accounts-api';
import { AccountDeletionWorkspace, ROLE_LABELS } from '@/core/services/api.types';
import { WorkspaceStore } from '@/core/services/workspace.store';
import { formatUsd, workspaceLabel } from '@/core/format';
import { OneAtATime } from '@/core/one-at-a-time';
import { Dialog, LoadErrorComponent } from '@jagveerllc/platform/ui';
import { DataExportSection } from './data-export.section';
import { IconComponent } from '@/shared/icon';
import { LoadingComponent } from '@/shared/loading';

/** Where the identity provider sends the person back after signing in again to delete the account. */
export const DELETE_RETURN_URL = '/account?delete=1';

/**
 * `/account`: the signed-in person's account: profile, sign-in links, Download your data
 * (saas-design.md 12.17), and deleting it (12.16). The preview says which
 * workspaces go with the account, which Teams it leaves and what has to change first; deleting needs a sign-in from
 * the last 15 minutes and the account's email typed in.
 */
@Component({
  selector: 'app-account-page',
  imports: [
    FormsModule,
    RouterLink,
    Dialog,
    DataExportSection,
    IconComponent,
    LoadErrorComponent,
    LoadingComponent,
  ],
  template: `
    <div class="page">
      <div class="page-narrow">
        <div class="page-header">
          <div>
            <h1 class="page-title">Your account</h1>
            <p class="page-subtitle">Manage sign-in and your data across your apps.</p>
          </div>
        </div>

        @if (store.me(); as me) {
          <section class="card" aria-labelledby="profile-title">
            <h2 id="profile-title" class="section-title">Profile</h2>
            <dl
              class="mt-4 grid grid-cols-[auto_minmax(0,1fr)] gap-x-4 gap-y-2 text-sm wrap-anywhere sm:grid-cols-[7rem_minmax(0,1fr)]"
            >
              <dt class="text-fg-3">Name</dt>
              <dd class="text-fg">{{ me.name }}</dd>
              <dt class="text-fg-3">Email</dt>
              <dd class="text-fg">{{ me.email }}</dd>
              @if (me.handle) {
                <dt class="text-fg-3">Handle</dt>
                <dd class="mono text-fg">&#64;{{ me.handle }}</dd>
              }
            </dl>
            <p class="hint mt-4">Your name and email are for you and your teams.</p>
            @if (me.handle) {
              <a
                [routerLink]="['/profiles', store.personal()!.id]"
                class="btn btn-secondary btn-sm mt-4"
                >Edit your public profile</a
              >
            } @else {
              <a routerLink="/welcome" class="btn btn-secondary btn-sm mt-4">Choose your handle</a>
            }
          </section>
          @if (me.invitationConsent; as state) {
            <section class="card mt-6" aria-labelledby="invite-title">
              <h2 class="section-title" id="invite-title">Invitation emails</h2>
              <p class="mt-1 text-sm text-fg-2" role="status">
                @if (state === 'requested') {
                  Your request is under review for up to 24 hours. Invitation emails stay blocked
                  until approval.
                } @else {
                  Invitation emails to {{ me.email }} are blocked. You can ask to receive future
                  team and app invitations again. Reviewers have 24 hours to approve your request.
                }
              </p>
              <button
                type="button"
                class="btn btn-secondary btn-sm mt-4"
                [disabled]="savingConsent()"
                (click)="requestInvitations(state === 'blocked')"
                data-testid="invite-consent"
              >
                {{ state === 'requested' ? 'Withdraw request' : 'Request invitation emails' }}
              </button>
              @if (consentError(); as message) {
                <p class="mt-3 text-sm text-danger-fg" role="alert">{{ message }}</p>
              }
            </section>
          }
        }

        <section class="card mt-6" aria-labelledby="security-title" data-testid="security-section">
          <h2 id="security-title" class="section-title">Sign-in and security</h2>
          <ul class="mt-3 divide-y divide-line text-sm">
            <li>
              <a
                class="-mx-2 flex items-center justify-between gap-3 rounded-md px-2 py-3 hover:bg-surface-2"
                routerLink="/account/connections"
              >
                <span>
                  <span class="block font-medium text-accent-fg">Connected apps</span>
                  <span class="mt-1 block text-fg-3">{{
                    connectorsEnabled
                      ? 'Review or disconnect assistants and desktop apps across your workspaces.'
                      : 'New connections are paused. Review or disconnect existing apps.'
                  }}</span>
                </span>
                <svg appIcon="next" class="size-4 shrink-0 text-fg-3" />
              </a>
            </li>
            @if (store.me()?.appAccess) {
              <li>
                <a
                  class="-mx-2 flex items-center justify-between gap-3 rounded-md px-2 py-3 hover:bg-surface-2"
                  routerLink="/account/access"
                >
                  <span>
                    <span class="block font-medium text-accent-fg">App access</span>
                    <span class="mt-1 block text-fg-3"
                      >Check your role in an app, or ask to join it.</span
                    >
                  </span>
                  <svg appIcon="next" class="size-4 shrink-0 text-fg-3" />
                </a>
              </li>
            }
          </ul>
          <h3 class="eyebrow mt-5">Sign-in settings</h3>
          <ul class="mt-1 divide-y divide-line text-sm">
            @for (link of securityLinks; track link.path) {
              <li>
                <a
                  class="-mx-2 flex items-center justify-between gap-3 rounded-md px-2 py-3 hover:bg-surface-2"
                  [href]="link.url"
                  [attr.data-security]="link.path"
                >
                  <span>
                    <span class="block font-medium text-accent-fg">{{ link.label }}</span>
                    <span class="mt-1 block text-fg-3">{{ link.description }}</span>
                  </span>
                  <svg appIcon="next" class="size-4 shrink-0 text-fg-3" />
                </a>
              </li>
            }
          </ul>
        </section>

        <section class="card mt-6" aria-labelledby="content-title">
          @if (supportOrigin) {
            <h2 id="content-title" class="section-title">Support and appeals</h2>
            <p class="mt-1 text-sm text-fg-2">
              <a [href]="supportOrigin" rel="noreferrer" class="link">Open Support</a>
              to report a bug, review a decision about your content or appeal it.
            </p>
          } @else {
            <h2 id="content-title" class="section-title">Your published content</h2>
            <p class="mt-1 text-sm text-fg-2">
              If a moderator hides something you published,
              <a routerLink="/decisions" class="link">Decisions about your content</a>
              says why, and you can appeal.
            </p>
          }
        </section>

        <app-data-export />

        <section
          class="card mt-6 border-danger-fg/25"
          aria-labelledby="delete-title"
          data-testid="delete-account-section"
        >
          <h2 id="delete-title" class="section-title">Delete your account</h2>
          <p class="mt-1 text-sm text-fg-2">
            Deleting your account can't be undone. You're signed out everywhere, and every product
            erases what it keeps about you: your Personal workspace's content, your saves and
            settings, your tokens.
          </p>

          @if (deletion.error(); as error) {
            <app-load-error
              compact
              class="mt-4 block"
              message="We couldn’t check what deleting your account would do."
              [detail]="problem(error)"
              (retry)="deletion.reload()"
            />
          } @else if (preview(); as p) {
            @if (p.blockers.length > 0) {
              <div
                class="notice notice-warning mt-4 flex-col gap-1"
                role="status"
                data-testid="deletion-blockers"
              >
                <p class="font-medium">Before you can delete your account:</p>
                <ul class="list-disc space-y-1 pl-5">
                  @for (b of p.blockers; track b.workspaceId + b.code) {
                    <li class="wrap-anywhere" [attr.data-blocker]="b.code">
                      {{ b.message }}
                      @if (b.code === 'marketplace-membership') {
                        @if (marketplaceEnabled) {
                          <a routerLink="/marketplace" class="link">Marketplace</a>
                        }
                      } @else {
                        <a
                          [routerLink]="[
                            '/w',
                            b.workspaceSlug,
                            b.code === 'subscription-active' ? 'billing' : 'settings',
                          ]"
                          class="link"
                        >
                          {{ b.code === 'subscription-active' ? 'Billing' : 'Settings' }} ({{
                            b.workspaceSlug
                          }})
                        </a>
                      }
                    </li>
                  }
                </ul>
              </div>
            }

            <h3 class="mt-5 text-sm font-medium text-fg">Deleted with your account</h3>
            <ul
              class="mt-2 space-y-1 text-sm wrap-anywhere text-fg-2"
              data-testid="deleted-workspaces"
            >
              @for (w of p.deleted; track w.id) {
                <li>
                  {{ label(w) }}
                  @if (w.creditUsd) {
                    <span class="text-warning-fg">· {{ usd(w.creditUsd) }} of credit is lost</span>
                  }
                </li>
              }
            </ul>

            @if (p.left.length > 0) {
              <h3 class="mt-4 text-sm font-medium text-fg">Teams you leave</h3>
              <p class="text-sm text-fg-3">
                They keep their content; your name is no longer shown in them.
              </p>
              <ul
                class="mt-2 space-y-1 text-sm wrap-anywhere text-fg-2"
                data-testid="left-workspaces"
              >
                @for (w of p.left; track w.id) {
                  <li>
                    {{ label(w) }} <span class="text-fg-3">· {{ roleLabels[w.role] }}</span>
                  </li>
                }
              </ul>
            }

            <div class="mt-6 flex justify-end">
              <button
                type="button"
                class="btn btn-danger"
                [disabled]="!p.canDelete || busy()"
                (click)="openDialog()"
                data-testid="delete-account"
              >
                Delete account
              </button>
            </div>
          } @else {
            <app-loading />
          }
        </section>
      </div>
    </div>

    @if (dialogOpen() && preview(); as p) {
      <app-dialog
        [heading]="needsSignIn() ? 'Sign in again first' : 'Delete your account?'"
        [detail]="needsSignIn() ? signInFirst : summary()"
        panelClass="max-w-md"
        [busy]="busy()"
        (closed)="closeDialog()"
      >
        @if (needsSignIn()) {
          <div class="dialog-footer">
            <button type="button" class="btn btn-ghost" (click)="closeDialog()">Cancel</button>
            <button
              type="button"
              class="btn btn-primary"
              (click)="signInAgain()"
              data-testid="sign-in-again"
            >
              Sign in again
            </button>
          </div>
        } @else {
          <form class="contents" (ngSubmit)="delete()">
            <div class="dialog-body">
              <div>
                <label class="label" for="delete-confirm"
                  >Type <span class="font-semibold text-fg">{{ p.confirmation }}</span> to
                  confirm</label
                >
                <input
                  id="delete-confirm"
                  [attr.aria-invalid]="deleteError() ? 'true' : null"
                  [attr.aria-describedby]="deleteError() ? 'delete-error' : null"
                  name="confirmation"
                  class="input"
                  [(ngModel)]="typed"
                  autocomplete="off"
                />
              </div>
              @if (deleteError(); as message) {
                <p id="delete-error" class="field-error mt-3" role="alert">{{ message }}</p>
              }
            </div>
            <div class="dialog-footer">
              <button
                type="button"
                class="btn btn-ghost"
                [disabled]="busy()"
                (click)="closeDialog()"
              >
                Cancel
              </button>
              <button
                type="submit"
                class="btn btn-danger"
                [disabled]="!confirms() || busy()"
                data-testid="confirm-delete-account"
              >
                @if (busy()) {
                  <span class="spinner spinner-sm"></span>
                }
                Delete account
              </button>
            </div>
          </form>
        }
      </app-dialog>
    }
  `,
})
export class AccountPage {
  private readonly api = inject(AccountsApi);
  private readonly auth = inject(AuthService);
  private readonly route = inject(ActivatedRoute);
  private readonly router = inject(Router);
  readonly store = inject(WorkspaceStore);

  readonly roleLabels = ROLE_LABELS;
  private readonly config = inject(APP_CONFIG);
  readonly supportOrigin = this.config.settings.supportOrigin;
  readonly connectorsEnabled = this.config.settings.connectors;
  readonly marketplaceEnabled = this.config.settings.marketplace;
  readonly securityLinks = securityLinks(
    this.config.signIn.authority,
    this.config.settings.linkedAccounts
  );
  readonly deletion = rxResource({ stream: () => this.api.accountDeletion() });
  readonly preview = computed(() => (this.deletion.hasValue() ? this.deletion.value() : null));
  readonly dialogOpen = signal(false);
  private readonly requests = new OneAtATime((error) => this.refused(error));
  readonly busy = this.requests.busy;
  readonly deleteError = this.requests.message;
  /** The server said the sign-in is too old (in the preview, or on delete). */
  readonly needsSignIn = signal(false);
  readonly signInFirst =
    "To delete your account you need to have signed in within the last 15 minutes. You'll come back here.";
  readonly typed = signal('');
  readonly problem = errorMessage;
  readonly savingConsent = signal(false);
  readonly consentError = signal('');

  async requestInvitations(request: boolean): Promise<void> {
    if (this.savingConsent()) return;
    this.savingConsent.set(true);
    this.consentError.set('');
    try {
      await firstValueFrom(this.api.invitationConsent(request));
      await this.store.refresh();
    } catch (error) {
      if (problemCode(error) === 'sign-in-needed') {
        await this.auth.login('/account', { reauthenticate: true });
      } else {
        this.consentError.set(errorMessage(error));
      }
    } finally {
      this.savingConsent.set(false);
    }
  }

  readonly confirms = computed(() => {
    const expected = this.preview()?.confirmation ?? '';
    return expected !== '' && this.typed().trim().toLowerCase() === expected.toLowerCase();
  });

  readonly summary = computed(() => {
    const p = this.preview();
    if (!p) {
      return '';
    }
    const deleted = p.deleted.map((w) => this.label(w));
    const parts = [`${joinNames(deleted)} ${deleted.length === 1 ? 'is' : 'are'} deleted`];
    if (p.left.length > 0) {
      parts.push(`you leave ${joinNames(p.left.map((w) => this.label(w)))}`);
    }
    return `${parts.join(', and ')}. Every product erases your data. This can't be undone.`;
  });

  constructor() {
    // Back from signing in again: open the confirmation straight away, and drop ?delete=1 from the URL.
    let returned = this.route.snapshot.queryParamMap.get('delete') === '1';
    effect(() => {
      const preview = this.preview();
      if (!returned || !preview) return;
      returned = false;
      void this.router.navigate([], {
        queryParams: { delete: null },
        queryParamsHandling: 'merge',
        replaceUrl: true,
      });
      if (preview.canDelete) this.openDialog();
    });
  }

  label(w: AccountDeletionWorkspace): string {
    return w.kind === 'personal' ? 'Your Personal workspace' : workspaceLabel(w);
  }

  usd(value: string): string {
    return formatUsd(value);
  }

  openDialog(): void {
    this.typed.set('');
    this.deleteError.set('');
    this.needsSignIn.set(this.preview()?.recentSignInRequired ?? false);
    this.dialogOpen.set(true);
  }

  /** Escape, the backdrop and Cancel: ignored while the account is being deleted. */
  closeDialog(): void {
    if (!this.busy()) {
      this.typed.set('');
      this.dialogOpen.set(false);
    }
  }

  signInAgain(): Promise<void> {
    return this.auth.login(DELETE_RETURN_URL, { reauthenticate: true });
  }

  async delete(): Promise<void> {
    if (
      !this.dialogOpen() ||
      !this.preview()?.canDelete ||
      this.needsSignIn() ||
      !this.confirms()
    ) {
      return;
    }
    await this.requests.run(async () => {
      await firstValueFrom(this.api.deleteAccount(this.typed().trim()));
      // The account is gone: forget the session here (the identity provider's goes with the user).
      await this.auth.logout({ endSession: false, redirectTo: '/account-deleted' });
    });
  }

  private refused(error: unknown): string {
    switch (problemCode(error)) {
      case 'recent-sign-in-required':
        this.needsSignIn.set(true);
        return '';
      case 'account-deletion-blocked':
        this.dialogOpen.set(false);
        this.deletion.reload();
        return '';
      default:
        return errorMessage(error);
    }
  }
}

function joinNames(names: string[]): string {
  if (names.length <= 1) {
    return names[0] ?? '';
  }
  return `${names.slice(0, -1).join(', ')} and ${names[names.length - 1]}`;
}

/** A page of the identity provider's account console (Keycloak), for the "Sign-in and security" section. */
export interface SecurityLink {
  path: string;
  label: string;
  description: string;
  url: string;
}

/**
 * Links to Keycloak's account console under the realm's URL (`<authority>/account/...`): signing in (password and
 * two-factor authentication; the realm has no WebAuthn flow, so no passkeys), device activity and linked accounts.
 * `referrer` lets the console use the registered /account home URL without allowing a user-supplied redirect.
 */
export function securityLinks(authority: string, linkedAccountsEnabled = false): SecurityLink[] {
  const base = `${authority.replace(/\/+$/, '')}/account/`;
  const query = new URLSearchParams({ referrer: 'account-center' });
  const link = (path: string, label: string, description: string): SecurityLink => ({
    path,
    label,
    description,
    url: `${base}${path}?${query.toString()}`,
  });
  const links = [
    link(
      'account-security/signing-in',
      'Password and two-factor authentication',
      'Change your password or add an authenticator app.'
    ),
    link(
      'account-security/device-activity',
      'Signed-in devices',
      'See where you’re signed in and sign out other devices.'
    ),
  ];
  if (linkedAccountsEnabled) {
    links.push(
      link(
        'account-security/linked-accounts',
        'Linked accounts',
        'Connect or disconnect other ways to sign in, such as Google.'
      )
    );
  }
  return links;
}
