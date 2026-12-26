import { inject, provideEnvironmentInitializer } from '@angular/core';
import { RouteReuseStrategy } from '@angular/router';
import { startApp } from '@jagveerllc/platform/start';
import { routes } from './app/app.routes';
import type { Settings } from './app/core/config/app-config';
import { FreshPageForEachPath } from './app/core/navigation/route-reuse';
import { WayBack } from './app/core/navigation/way-back';
import { FrameWorkspaces } from './app/features/shell/frame-workspaces';

void startApp<Settings>(() => ({
  routes,
  // The entry page opens the page that the instance starts on (features/entry).
  pages: { workspace: false, destinations: [], features: {} },
  workspaces: FrameWorkspaces,
  api: { accountDeletedUrl: '/account-deleted' },
  providers: [
    { provide: RouteReuseStrategy, useExisting: FreshPageForEachPath },
    // Reads the address before the first page does.
    provideEnvironmentInitializer(() => void inject(WayBack)),
  ],
}));
