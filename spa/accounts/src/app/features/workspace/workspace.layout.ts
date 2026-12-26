import { Component, computed, effect, inject, input } from '@angular/core';
import { ActivatedRoute, Router, RouterLink, RouterOutlet } from '@angular/router';
import { rxResource } from '@angular/core/rxjs-interop';
import { tap } from 'rxjs';
import { problemCode } from '@jagveerllc/platform/http';
import { PageTitle } from '@jagveerllc/platform/shell';
import { LoadErrorComponent } from '@jagveerllc/platform/ui';
import { runningSubscription } from '@/core/billing/plans';
import { WorkspaceStore } from '@/core/services/workspace.store';
import { AccountsApi } from '@/core/services/accounts-api';
import { ROLE_LABELS } from '@/core/services/api.types';
import { rememberLastWorkspace } from '@/core/navigation/entry';
import { APP_CONFIG } from '@/core/config/app-config';
import { formatDate } from '@jagveerllc/platform/i18n';
import { CurrentWorkspace } from './current-workspace';
import { IconComponent } from '@/shared/icon';
import { LoadingComponent } from '@/shared/loading';

/**
 * `/w/:workspace`: the header of the workspace's pages, with the page's name and the workspace's. The pages are listed in
 * the frame of the settings around it.
 */
@Component({
  selector: 'app-workspace-layout',
  imports: [RouterOutlet, RouterLink, IconComponent, LoadErrorComponent, LoadingComponent],
  providers: [CurrentWorkspace],
  template: `
    <div class="page">
      <div class="page-narrow">
        @if (notFound()) {
          <div class="panel empty-state" role="alert">
            <div class="empty-icon">
              <svg appIcon="warning" />
            </div>
            <h1 class="empty-title">Workspace not found</h1>
            <p class="empty-text">You aren't a member of this workspace, or it no longer exists.</p>
            <a routerLink="/" class="btn btn-secondary mt-6">Go to your account</a>
          </div>
        } @else if (opened.error()) {
          <app-load-error
            message="We couldn’t load this workspace."
            [busy]="opened.isLoading()"
            (retry)="opened.reload()"
          />
        } @else if (current.workspace(); as w) {
          <div class="page-header">
            <div class="min-w-0">
              <h1 class="page-title">{{ title() }}</h1>
              <p class="page-subtitle wrap-anywhere">
                <span class="font-medium text-fg" data-testid="workspace-name">{{ w.name }}</span>
                @if (w.kind === 'team') {
                  · {{ w.slug }}
                }
                ·
                {{ w.kind === 'personal' ? 'Personal workspace' : 'Team · ' + roleLabels[w.role] }}
              </p>
            </div>
          </div>
          @if (page()?.path !== 'billing' && pastDue(); as due) {
            <div class="notice notice-danger mb-6" role="alert" data-testid="past-due-banner">
              <svg appIcon="warning" />
              <p>
                A payment for this workspace failed.
                @if (due.graceEndsAt) {
                  The plan stays until {{ date(due.graceEndsAt) }}.
                }
                <a routerLink="billing" class="link">Open billing</a>
              </p>
            </div>
          }
          <router-outlet />
        } @else {
          <app-loading />
        }
      </div>
    </div>
  `,
})
export class WorkspaceLayout {
  private readonly api = inject(AccountsApi);
  private readonly store = inject(WorkspaceStore);
  private readonly route = inject(ActivatedRoute);
  private readonly shown = inject(Router).lastSuccessfulNavigation;
  readonly current = inject(CurrentWorkspace);

  /** Route parameter: the workspace's slug, or the ID of one that isn't the person's. */
  readonly workspace = input.required<string>();

  readonly roleLabels = ROLE_LABELS;
  private readonly billing = inject(APP_CONFIG).settings.billing;
  readonly date = formatDate;

  readonly opened = rxResource({
    params: () => this.workspace(),
    stream: ({ params: ref }) =>
      this.api.workspace(ref).pipe(tap((workspace) => this.current.set(workspace))),
  });
  readonly notFound = computed(() => problemCode(this.opened.error()) === 'workspace-not-found');
  private readonly plan = rxResource({
    params: () => (this.billing ? (this.current.id() ?? undefined) : undefined),
    stream: ({ params: id }) => this.api.billing(id),
  });
  /** The subscription while a payment for it has failed (a banner on every page). */
  readonly pastDue = computed(() => {
    const running = this.plan.hasValue()
      ? runningSubscription(this.plan.value().subscription)
      : null;
    return running?.pastDue ? running : null;
  });

  /** The route of the page that is open. */
  readonly page = computed(() => {
    this.shown();
    return this.route.snapshot.firstChild?.routeConfig;
  });
  readonly title = computed(() => this.page()?.title ?? '');

  constructor() {
    effect(() => {
      const id = this.current.id();
      if (id) rememberLastWorkspace(this.store.me()?.sub, id);
    });
    // "Billing · Acme · Jagveer account".
    const pageTitle = inject(PageTitle);
    effect(() => {
      const name = this.current.workspace()?.name;
      if (name) pageTitle.set(`${this.title()} · ${name}`);
    });
  }
}
