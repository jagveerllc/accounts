import { inject } from '@angular/core';
import { CanActivateFn, Router } from '@angular/router';
import { WorkspaceStore } from '@/core/services/workspace.store';

/** `/profiles/:id`, where the apps send everyone: a person's own profile and a Team's are among the pages about them. */
export const profileAddress: CanActivateFn = async ({ paramMap, queryParams }) => {
  const store = inject(WorkspaceStore);
  const router = inject(Router);
  await store.load().catch(() => undefined); // The shell says that it failed.
  const workspace = store.find(paramMap.get('id')!);
  if (!workspace) return true;
  return router.createUrlTree(
    workspace.kind === 'personal' ? ['/profile'] : ['/w', workspace.slug, 'settings', 'profile'],
    { queryParams }
  );
};

/** A Personal workspace has the person's profile. */
export const teamProfile: CanActivateFn = ({ parent }) => {
  const workspace = inject(WorkspaceStore).find(parent!.paramMap.get('workspace')!);
  return workspace?.kind === 'personal' ? inject(Router).parseUrl('/profile') : true;
};
