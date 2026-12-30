import { Component, inject } from '@angular/core';
import { AppShell, UserMenuItem } from '@jagveerllc/platform/shell';
import { LoadErrorComponent } from '@jagveerllc/platform/ui';
import { InstanceDirectory } from '@/core/navigation/instance-directory';
import { WorkspaceStore } from '@/core/services/workspace.store';
import { BackToProductComponent } from '@/shared/back-to-product';
import { OUTLINES } from '@/shared/icon';
import { StandalonePageComponent } from '@/shared/standalone-page';
import { AppsMenu } from './apps-menu';

/** The signed-in pages, in the frame of every app. The settings' frame inside it lists them. */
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
      <!-- No Settings in the menu behind the picture: the navigation has General, and a workspace's own Settings. -->
      <app-shell
        class="[&_[data-testid=user-menu-settings]]:hidden"
        homeLink="/"
        [nav]="[]"
        [userMenu]="userMenu"
      >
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

  /** What is about the person. The navigation beside every page has the rest, and the switcher creates Teams. */
  readonly userMenu: UserMenuItem[] = [
    { link: '/profile', label: 'Your profile', icon: OUTLINES.profile },
    { link: '/account', label: 'Your account', icon: OUTLINES.person },
  ];
}
