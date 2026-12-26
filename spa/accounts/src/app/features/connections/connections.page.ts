import { APP_CONFIG } from '@/core/config/app-config';
import { Component, computed, inject } from '@angular/core';
import { rxResource } from '@angular/core/rxjs-interop';
import { RouterLink } from '@angular/router';
import { firstValueFrom } from 'rxjs';
import { AuthService } from '@/core/auth';
import { Confirmation } from '@/core/confirmation';
import { type DateValue, formatDate } from '@jagveerllc/platform/i18n';
import { workspaceLabel } from '@/core/format';
import { AccountsApi } from '@/core/services/accounts-api';
import { AppConnection } from '@/core/services/api.types';
import { ConfirmDialogComponent, LoadErrorComponent, ToastService } from '@jagveerllc/platform/ui';
import { WorkspaceStore } from '@/core/services/workspace.store';
import { LoadingComponent } from '@/shared/loading';
import { connectionDetails, STAY_CONNECTED } from './permissions';

@Component({
  selector: 'app-connections-page',
  imports: [ConfirmDialogComponent, LoadErrorComponent, LoadingComponent, RouterLink],
  template: `
    <div class="page">
      <div class="page-narrow">
        <div class="page-header">
          <div>
            <h1 class="page-title">Connected apps</h1>
            <p class="page-subtitle">Review the access you’ve granted across your workspaces.</p>
          </div>
          <a routerLink="/account" class="btn btn-secondary">Your account</a>
        </div>
        @if (loaded.error()) {
          <app-load-error message="We couldn’t load your connections." (retry)="loaded.reload()" />
        } @else if (loaded.hasValue()) {
          @if (!loaded.value().enabled) {
            <p class="notice notice-warning mb-4" role="status">
              New connections are unavailable. You can still disconnect existing apps.
            </p>
          }
          @if (!loaded.value().connections.length) {
            <div class="card text-center">
              <h2 class="section-title">No connected apps</h2>
              @if (loaded.value().enabled) {
                <p class="mt-2 text-sm text-fg-2">
                  Connections you approve for ChatGPT, Claude, Gemini or a desktop app will appear
                  here.
                </p>
              }
            </div>
          }
          <ul class="space-y-4">
            @for (app of loaded.value().connections; track app.id) {
              @let workspace = workspaceFor(app);
              <li class="card flex flex-wrap items-start justify-between gap-4 wrap-anywhere">
                <div class="min-w-0 flex-1 basis-80">
                  <h2 class="section-title">{{ app.clientName }} · {{ productName(app) }}</h2>
                  <p class="mt-1 text-sm font-medium text-fg-2">{{ workspace }}</p>
                  <ul class="mt-3 list-disc space-y-1 pl-4 text-sm text-fg-2">
                    @for (permission of permissions(app); track permission.label) {
                      <li [class.text-fg-3]="permission.paused">
                        {{ permission.label }}
                        @if (permission.paused) {
                          <span class="badge badge-warning ml-1">Paused</span>
                        }
                      </li>
                    }
                  </ul>
                  @if (app.pausedScopes?.length) {
                    <p class="mt-2 text-xs text-fg-3" data-testid="paused-note">
                      Paused permissions aren't allowed by your current role or plan. They work
                      again once they are.
                    </p>
                  }
                  <p class="mt-4 text-xs text-fg-3">
                    Connected {{ date(app.createdAt) }} · Expires {{ date(app.expiresAt) }}
                  </p>
                </div>
                <button
                  type="button"
                  class="btn btn-secondary"
                  (click)="disconnecting.ask(app)"
                  [attr.aria-label]="
                    'Disconnect ' +
                    app.clientName +
                    ' from ' +
                    productName(app) +
                    ' in ' +
                    workspace
                  "
                >
                  Disconnect
                </button>
              </li>
            }
          </ul>
        } @else {
          <app-loading />
        }
      </div>
    </div>
    @if (disconnecting.target(); as app) {
      <app-confirm-dialog
        class="wrap-anywhere"
        [title]="'Disconnect ' + app.clientName + '?'"
        [message]="
          'This stops access to ' +
          productName(app) +
          ' in ' +
          workspaceFor(app) +
          ' through this connection. Data already shared with ' +
          app.clientName +
          ' may remain there.'
        "
        confirmLabel="Disconnect"
        [busy]="disconnecting.busy()"
        [error]="disconnecting.error()"
        (cancelled)="disconnecting.cancel()"
        (confirmed)="disconnect()"
      />
    }
  `,
})
export class ConnectionsPage {
  private readonly api = inject(AccountsApi);
  private readonly auth = inject(AuthService);
  private readonly store = inject(WorkspaceStore);
  private readonly toast = inject(ToastService);
  private readonly subject = computed(() => this.auth.user()?.sub);
  private readonly products = inject(APP_CONFIG).settings.products;

  productName(app: AppConnection): string {
    return connectionDetails(app, this.products)?.name ?? app.product;
  }
  readonly date = (value: DateValue) => formatDate(value, 'monthDayTime');
  /** A direct link must still allow revocation while new connections are disabled. */
  readonly loaded = rxResource({
    params: () => this.subject(),
    stream: () => this.api.connections(),
  });
  readonly disconnecting = new Confirmation<AppConnection>();

  workspaceFor(app: AppConnection): string {
    // The shell already loaded this person's memberships. Keep old grants identifiable after leaving.
    const me = this.store.me();
    const workspace =
      me && me.sub === this.subject() && me.workspaces.find((w) => w.id === app.workspaceId);
    return workspace ? workspaceLabel(workspace) : `${app.workspaceName} (${app.workspaceId})`;
  }

  permissions(app: AppConnection): { label: string; paused: boolean }[] {
    const permissions = connectionDetails(app, this.products)?.permissions;
    // Keep revocation available even after removal from the directory.
    const options = permissions ? [permissions.read, ...permissions.optional] : [];
    return app.scopes.map((scope) => ({
      label:
        scope === STAY_CONNECTED.scope
          ? 'Access while you’re away'
          : (options.find((option) => option.scope === scope)?.label ?? scope),
      paused: app.pausedScopes?.includes(scope) ?? false,
    }));
  }

  async disconnect(): Promise<void> {
    await this.disconnecting.confirm(async (app) => {
      await firstValueFrom(this.api.disconnect(app.id));
      this.toast.success(app.clientName + ' disconnected from ' + this.productName(app) + '.');
      this.loaded.update((list) => ({
        ...list!,
        connections: list!.connections.filter((item) => item.id !== app.id),
      }));
    });
  }
}
