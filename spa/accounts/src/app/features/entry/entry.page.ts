import { APP_CONFIG } from '@/core/config/app-config';
import { LANDING_PAGES } from '@/features/workspace/pages';
import { Component, OnInit, inject, signal } from '@angular/core';
import { ActivatedRoute, Router, RouterLink } from '@angular/router';
import { WorkspaceStore } from '@/core/services/workspace.store';
import { ROLE_LABELS, Workspace } from '@/core/services/api.types';
import { readLastWorkspace, resolveEntry } from '@/core/navigation/entry';
import { initial as nameInitial } from '@jagveerllc/platform/ui';
import { LoadingComponent } from '@/shared/loading';

/** Pages an entry point can open inside a workspace. */
export type EntryTarget = (typeof LANDING_PAGES)[number];

/**
 * The account center's entry points for the apps (saas-design.md 12.6): `/`, `/billing`, `/usage` and `/members`, with `?product=&workspace=&return=`. Opens the page in the requested workspace, the last-used one,
 * or the only one; otherwise shows a picker.
 */
@Component({
  selector: 'app-entry-page',
  imports: [RouterLink, LoadingComponent],
  template: `
    @if (picking()) {
      <div class="page">
        <div class="page-narrow">
          <div class="page-header">
            <div>
              <h1 class="page-title">Choose a workspace</h1>
              <p class="page-subtitle">
                @if (notFound()) {
                  You aren't a member of that workspace, or it no longer exists. Choose one of
                  yours.
                } @else {
                  Which workspace do you want to open?
                }
              </p>
            </div>
            <div class="page-actions">
              <a routerLink="/teams/new" class="btn btn-secondary">Create team</a>
            </div>
          </div>
          <ul class="card-flush" data-testid="workspace-picker">
            @for (w of store.workspaces(); track w.id) {
              <li class="border-t border-line first:border-t-0">
                <a
                  [routerLink]="['/w', w.slug, page]"
                  class="flex items-center gap-3 px-5 py-3.5 transition-colors hover:bg-surface-2"
                >
                  <span
                    class="grid size-8 shrink-0 place-items-center rounded-lg text-xs font-semibold"
                    [class]="
                      w.kind === 'personal'
                        ? 'bg-accent-soft text-accent-fg'
                        : 'bg-surface-3 text-fg ring-1 ring-line'
                    "
                    >{{ initial(w) }}</span
                  >
                  <span class="min-w-0 flex-1">
                    <span class="block truncate font-medium text-fg">{{ w.name }}</span>
                    <span class="block text-xs wrap-anywhere text-fg-3"
                      >{{ w.kind === 'personal' ? 'Personal workspace' : 'Team · ' + roleLabel(w) }}
                      @if (store.needsSlug(w)) {
                        · {{ w.slug }}
                      }
                    </span>
                  </span>
                  <svg
                    class="size-4 shrink-0 text-fg-3"
                    viewBox="0 0 20 20"
                    fill="currentColor"
                    aria-hidden="true"
                  >
                    <path
                      fill-rule="evenodd"
                      d="M7.21 14.77a.75.75 0 01.02-1.06L11.168 10 7.23 6.29a.75.75 0 111.04-1.08l4.5 4.25a.75.75 0 010 1.08l-4.5 4.25a.75.75 0 01-1.06-.02z"
                      clip-rule="evenodd"
                    />
                  </svg>
                </a>
              </li>
            }
          </ul>
        </div>
      </div>
    } @else {
      <app-loading />
    }
  `,
})
export class EntryPage implements OnInit {
  readonly store = inject(WorkspaceStore);
  private readonly router = inject(Router);
  private readonly route = inject(ActivatedRoute);

  readonly picking = signal(false);
  readonly notFound = signal(false);
  readonly page: EntryTarget = this.destination();

  private destination(): EntryTarget {
    const route = this.route.snapshot;
    const page = (route.data['page'] as EntryTarget | undefined) ?? 'overview';
    const { landingPage } = inject(APP_CONFIG).customization.navigation;
    // External product links, checkout returns and explicit workspace URLs keep their existing target.
    if (page !== 'overview' || route.fragment || route.queryParamMap.keys.length) return page;
    return LANDING_PAGES.find((path) => path === landingPage) ?? page;
  }

  async ngOnInit(): Promise<void> {
    const me = await this.store.load();
    const result = resolveEntry(
      me.workspaces,
      this.route.snapshot.queryParamMap.get('workspace'),
      readLastWorkspace(me.sub)
    );
    if (result.kind === 'open') {
      await this.router.navigate(['/w', result.workspace.slug, this.page], { replaceUrl: true });
      return;
    }
    this.notFound.set(result.reason === 'not-found');
    this.picking.set(true);
  }

  initial(w: Workspace): string {
    return nameInitial(w.name);
  }

  roleLabel(w: Workspace): string {
    return ROLE_LABELS[w.role];
  }
}
