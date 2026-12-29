import { Component, computed, inject } from '@angular/core';
import { AppShell, UserMenuItem } from '@jagveerllc/platform/shell';
import { LoadErrorComponent } from '@jagveerllc/platform/ui';
import { APP_CONFIG } from '@/core/config/app-config';
import { InstanceDirectory } from '@/core/navigation/instance-directory';
import { WorkspaceStore } from '@/core/services/workspace.store';
import { BackToProductComponent } from '@/shared/back-to-product';
import { IconName, OUTLINES } from '@/shared/icon';
import { StandalonePageComponent } from '@/shared/standalone-page';
import { AppsMenu } from './apps-menu';

/** The signed-in pages, in the frame of every app. The pages of the person and the workspace are listed in the settings' frame. */
@Component({
  selector: 'app-account-shell',
  providers: [InstanceDirectory],
  imports: [
    AppShell,
    AppsMenu,
    BackToProductComponent,
    LoadErrorComponent,
    StandalonePageComponent,
  ],
  template: `
    @if (store.me()) {
      <app-shell homeLink="/" [nav]="[]" [userMenu]="userMenu()">
        <app-apps-menu appbarTools />
        <div pageNotice class="mx-auto w-full max-w-6xl px-2 sm:px-4 lg:px-6 [&:has(a)]:pt-3">
          <app-back-to-product />
        </div>
      </app-shell>
    } @else {
      <app-standalone-page>
        <app-load-error
          message="We couldn’t load your account."
          [detail]="store.failure()"
          [busy]="store.loading()"
          (retry)="store.refresh()"
        />
      </app-standalone-page>
    }
  `,
})
export class ShellLayout {
  readonly store = inject(WorkspaceStore);
  private readonly config = inject(APP_CONFIG);

  readonly userMenu = computed<UserMenuItem[]>(() => {
    const me = this.store.me();
    const items: { link: string; label: string; icon: IconName; hidden?: boolean }[] = [
      { link: `/profiles/${this.store.personal()?.id}`, label: 'Your profile', icon: 'profile' },
      { link: '/account', label: 'Your account', icon: 'person' },
      {
        link: '/operator',
        label: 'Instance access',
        icon: 'operator',
        hidden:
          !!this.config.settings.supportOrigin ||
          !!this.config.settings.accessDelegated ||
          !me?.operator ||
          !!me.accessDelegated,
      },
      {
        link: '/moderation',
        label: 'Reports',
        icon: 'report',
        hidden: !!this.config.settings.supportOrigin || !me?.operator,
      },
      {
        link: '/marketplace',
        label: 'Marketplace',
        icon: 'marketplace',
        hidden: !this.config.settings.marketplace,
      },
      { link: '/pricing', label: 'Plans', icon: 'plans' },
      { link: '/teams/new', label: 'Create team', icon: 'team' },
    ];
    return items
      .filter((item) => !item.hidden)
      .map(({ link, label, icon }) => ({ link, label, icon: OUTLINES[icon] }));
  });
}
