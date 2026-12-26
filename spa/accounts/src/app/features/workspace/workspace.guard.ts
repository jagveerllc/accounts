import { inject } from '@angular/core';
import { CanActivateFn, Router } from '@angular/router';
import { WorkspaceStore } from '@/core/services/workspace.store';

/** An email or a return from the payment page names a workspace by its ID: goes to the same page at its handle. */
export const workspaceAddress: CanActivateFn = async (route, state) => {
  const store = inject(WorkspaceStore);
  const id = route.paramMap.get('workspace')!;
  const router = inject(Router);
  await store.load().catch(() => undefined); // The shell says that it failed.
  const workspace = store.find(id);
  return !workspace || workspace.slug === id
    ? true
    : router.parseUrl(state.url.replace(`/w/${id}`, `/w/${workspace.slug}`));
};
