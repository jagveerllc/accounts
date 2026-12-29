import {
  Component,
  DOCUMENT,
  DestroyRef,
  computed,
  effect,
  inject,
  linkedSignal,
  signal,
} from '@angular/core';
import { toSignal } from '@angular/core/rxjs-interop';
import { ActivatedRoute, RouterLink } from '@angular/router';
import { firstValueFrom, map } from 'rxjs';
import { AuthService } from '@/core/auth';
import { APP_CONFIG } from '@/core/config/app-config';
import { AccountsApi } from '@/core/services/accounts-api';
import { ConnectionRequest, ROLE_LABELS } from '@/core/services/api.types';
import { connectionDetails, STAY_CONNECTED } from './permissions';

const INVALID = 'This request is invalid or expired. Start a new connection from your app.';
const DESKTOP = 'Desktop client';

/** Only the query string may change between the approved callback and the server's response. */
export function isCallback(request: ConnectionRequest, target: string): boolean {
  try {
    const url = new URL(target);
    if (
      url.username ||
      url.password ||
      target.includes('#') ||
      url.hostname !== request.redirectHost ||
      target.split('?', 1)[0] !== request.redirectUri
    )
      return false;
    if (request.clientName === DESKTOP) {
      // URL parsing checks the port range. Require a literal host and an explicit port, even for port 80.
      return /^http:\/\/(localhost|127\.0\.0\.1):[1-9]\d{0,4}\/callback$/.test(request.redirectUri);
    }
    return url.protocol === 'https:' && url.origin + url.pathname === request.redirectUri;
  } catch {
    return false;
  }
}

@Component({
  selector: 'app-consent-page',
  imports: [RouterLink],
  template: `
    <div
      class="flex min-h-screen items-center justify-center bg-[radial-gradient(ellipse_60%_45%_at_50%_0%,var(--color-accent-soft),transparent)] px-3 py-5 sm:py-10"
    >
      <main class="card w-full max-w-lg text-sm text-fg-2 wrap-anywhere sm:p-7">
        <div class="flex items-center gap-2.5">
          <img [src]="instanceLogo" alt="" class="size-8" />
          <span
            >Signed in as
            <span class="font-medium text-fg">{{ auth.email() || auth.displayName() }}</span></span
          >
        </div>
        @if (error(); as message) {
          <h1 class="page-title mt-5">Connection unavailable</h1>
          <p class="mt-2" role="alert">{{ message }}</p>
          <a routerLink="/account" class="btn btn-secondary mt-6">Your account</a>
        } @else if (request(); as app) {
          <h1 class="page-title mt-4">
            Connect {{ desktop() ? 'a desktop app' : app.clientName }} to {{ details()?.name }}?
          </h1>
          @if (desktop()) {
            <p class="notice notice-warning mt-3" role="alert">
              Only continue if you started this connection on this device. We can’t verify which app
              is listening at {{ app.redirectUri }}.
            </p>
          }
          <p class="mt-2">
            {{ desktop() ? 'The app' : app.clientName }} will receive data under its own policies.
            Your workspace role and plan limits still apply.
          </p>
          @if (workspaces().length) {
            <div class="field mt-5">
              <label class="label" for="workspace">Workspace</label>
              <select
                id="workspace"
                class="select h-11 truncate"
                #picker
                [disabled]="busy()"
                [attr.aria-describedby]="workspace() ? 'workspace-role' : null"
                (change)="workspaceId.set(picker.value)"
              >
                <option value="" disabled [selected]="!workspace()">Choose a workspace</option>
                @for (item of workspaces(); track item.id) {
                  <option [value]="item.id" [selected]="item.id === workspace()?.id">
                    {{ item.kind === 'personal' ? 'Personal' : item.name }} · {{ item.slug }}
                  </option>
                }
              </select>
              @if (workspace(); as selected) {
                <p id="workspace-role" class="hint">
                  {{ selected.kind === 'personal' ? 'Personal' : 'Team' }} ·
                  {{ roles[selected.role] }} · {{ selected.slug }}
                </p>
              }
            </div>
            @if (workspace(); as selected) {
              <div class="mt-4 rounded-lg bg-surface-2 px-3 py-2.5">
                <h2 class="font-medium text-fg">
                  {{ details()!.permissions.read.label }}
                  <span class="ml-1 text-xs font-normal text-fg-2">Required</span>
                </h2>
                <p class="mt-1">{{ details()!.permissions.read.detail }}</p>
              </div>
              @if (options().length) {
                <fieldset class="mt-4 min-w-0 divide-y divide-line" [disabled]="busy()">
                  <legend class="label mb-0">Optional permissions</legend>
                  @for (option of options(); track option.scope) {
                    <label class="flex min-h-11 cursor-pointer gap-3 py-2.5">
                      <input
                        #box
                        type="checkbox"
                        class="checkbox mt-0.5"
                        [value]="option.scope"
                        [checked]="extras().includes(option.scope)"
                        (change)="toggle(option.scope, box.checked)"
                      />
                      <span>
                        <span class="block font-medium text-fg">{{ option.label }}</span>
                        @if (option.warning === 'publish') {
                          {{ desktop() ? 'The app' : app.clientName }} can publish as
                          {{ selected.kind === 'team' ? selected.name : 'you' }} without asking
                          again.
                          {{
                            selected.kind === 'team'
                              ? 'Posts can reach this Team or the whole network.'
                              : 'Posts can reach the whole network.'
                          }}
                        } @else if (option.warning === 'share-views') {
                          {{
                            selected.kind === 'team'
                              ? 'The app can share saved views with ' + selected.name + '.'
                              : 'Saved views stay private.'
                          }}
                        }
                        @if (option.detail) {
                          {{ option.detail }}
                        }
                      </span>
                    </label>
                  }
                </fieldset>
              }
            }
          } @else {
            <p role="status" class="notice notice-warning mt-4">
              No workspace is available for this connection. Check your {{ details()?.name }} access
              and try again.
            </p>
          }
          <div class="mt-3 border-t border-line pt-3 text-xs leading-relaxed">
            @if (workspace()) {
              <strong aria-live="polite" class="font-medium text-fg"
                >Access lasts {{ duration() }}.</strong
              >
              Disconnect anytime in
              <a class="link" routerLink="/account/connections">Connected apps</a>.
            }
            @if (!desktop()) {
              <p>You’ll return to {{ app.redirectHost }}.</p>
            }
          </div>
          <div class="mt-4 grid grid-cols-2 gap-3">
            <button
              type="button"
              class="btn btn-lg btn-secondary"
              [disabled]="busy()"
              (click)="decide(false)"
            >
              Cancel
            </button>
            <button
              type="button"
              class="btn btn-lg btn-primary"
              [disabled]="!workspace() || busy()"
              (click)="decide(true)"
            >
              @if (busy()) {
                <span class="spinner spinner-sm" aria-hidden="true"></span>
              }
              Connect
            </button>
          </div>
        } @else {
          <p class="my-8 text-center" role="status">Loading connection…</p>
        }
      </main>
    </div>
  `,
})
export class ConsentPage {
  readonly instanceLogo = inject(APP_CONFIG).customization.branding.logo ?? 'favicon.svg';
  readonly auth = inject(AuthService);
  private readonly api = inject(AccountsApi);
  private readonly enabled = inject(APP_CONFIG).settings.connectors;
  private readonly document = inject(DOCUMENT);
  private readonly destroyRef = inject(DestroyRef);
  /** The request's secret comes after the hash, which the browser sends to no server. */
  private readonly ticket = toSignal(
    inject(ActivatedRoute).fragment.pipe(
      map((fragment) => {
        const ids = new URLSearchParams(fragment ?? '').getAll('request');
        return ids.length === 1 && /^[A-Za-z0-9_-]{1,256}$/.test(ids[0]) ? ids[0] : null;
      })
    )
  );
  private readonly subject = computed(() => this.auth.user()?.sub);
  private readonly context = computed(() => ({ ticket: this.ticket(), sub: this.subject() }));

  readonly roles = ROLE_LABELS;
  private readonly products = inject(APP_CONFIG).settings.products;
  readonly details = computed(() => {
    const app = this.request();
    return app ? connectionDetails(app, this.products) : null;
  });
  readonly error = signal('');
  readonly busy = signal(false);
  readonly request = linkedSignal({
    source: this.context,
    computation: (): ConnectionRequest | null => null,
  });
  readonly desktop = computed(() => this.request()?.clientName === DESKTOP);
  readonly workspaces = computed(() => {
    const app = this.request();
    return (
      app?.workspaces.filter((w) =>
        w.allowedScopes.includes(this.details()!.permissions.read.scope)
      ) ?? []
    );
  });
  readonly workspaceId = linkedSignal(() =>
    this.workspaces().length === 1 ? this.workspaces()[0].id : ''
  );
  readonly workspace = computed(() => this.workspaces().find((w) => w.id === this.workspaceId()));
  /** Without a choice Claude and ChatGPT stay connected, and may only read. Nobody has checked a desktop app. */
  readonly extras = linkedSignal({
    source: this.workspace,
    computation: (): string[] => (this.desktop() ? [] : [STAY_CONNECTED.scope]),
  });
  readonly options = computed(() => {
    const app = this.request();
    const workspace = this.workspace();
    if (!app || !workspace) return [];
    return [...this.details()!.permissions.optional, STAY_CONNECTED].filter(
      ({ scope }) => app.scopes.includes(scope) && workspace.allowedScopes.includes(scope)
    );
  });
  readonly duration = computed(() =>
    this.options().includes(STAY_CONNECTED) && this.extras().includes(STAY_CONNECTED.scope)
      ? 'up to 30 days'
      : '10 minutes'
  );

  constructor() {
    // Neither a route change nor an account change can carry over an earlier decision.
    effect((onCleanup) => {
      const { ticket, sub } = this.context();
      this.busy.set(false);
      if (!this.enabled || !ticket || !sub) {
        this.error.set(this.enabled ? INVALID : 'Connected apps are unavailable on this server.');
        return;
      }
      this.error.set('');
      const preview = this.api.connectionRequest(ticket).subscribe({
        next: (app) => {
          const details = connectionDetails(app, this.products);
          if (
            !details ||
            !app.scopes.includes(details.permissions.read.scope) ||
            !isCallback(app, app.redirectUri)
          ) {
            this.error.set(INVALID);
            return;
          }
          this.request.set(app);
        },
        error: (err) =>
          this.error.set(
            err.status === 404 ? INVALID : 'Couldn’t load this request. Refresh to try again.'
          ),
      });
      onCleanup(() => preview.unsubscribe());
    });
  }

  toggle(scope: string, checked: boolean): void {
    this.extras.update((scopes) =>
      checked ? [...scopes, scope] : scopes.filter((s) => s !== scope)
    );
  }

  async decide(approve: boolean): Promise<void> {
    const context = this.context();
    const app = this.request();
    const workspace = this.workspace();
    if (this.busy() || this.error() || !context.ticket || !app || (approve && !workspace)) return;

    this.busy.set(true);
    const scopes = [
      this.details()!.permissions.read.scope,
      ...this.options()
        .filter((option) => this.extras().includes(option.scope))
        .map((option) => option.scope),
    ];
    try {
      const { redirectUrl } = await firstValueFrom(
        this.api.decideConnection(
          context.ticket,
          approve && workspace ? { approve, workspaceId: workspace.id, scopes } : { approve: false }
        )
      );
      if (this.destroyRef.destroyed || this.context() !== context) return;
      if (!isCallback(app, redirectUrl)) {
        this.error.set(
          'Couldn’t verify where to return you. Review Connected apps in your account.'
        );
        return;
      }
      this.document.location.replace(redirectUrl);
    } catch {
      if (!this.destroyRef.destroyed && this.context() === context) {
        this.error.set(
          'Couldn’t finish this request. Check Connected apps in your account before trying again.'
        );
      }
    }
  }
}
