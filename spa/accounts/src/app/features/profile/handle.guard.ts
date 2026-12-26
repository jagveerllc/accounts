import { inject } from '@angular/core';
import { CanActivateFn, Router } from '@angular/router';
import { WorkspaceStore } from '@/core/services/workspace.store';

/**
 * Asks for the handle first (`/welcome`), then goes on to the page. Routes with `data: { withoutHandle: true }` open without
 * one: nobody has to pick a handle to delete the account, turn emails off or appeal. The frame around a page asks nothing.
 */
export const handleGuard: CanActivateFn = async (route, state) => {
  if (route.firstChild) return true;
  const store = inject(WorkspaceStore);
  const router = inject(Router);
  try {
    if ((await store.load()).handle !== null || route.data['withoutHandle']) return true;
  } catch {
    return true; // The shell says that the account couldn't be loaded.
  }
  return router.createUrlTree(['/welcome'], {
    queryParams: state.url === '/' ? {} : { next: state.url },
  });
};
