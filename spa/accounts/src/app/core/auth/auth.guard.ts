import { EnvironmentInjector, inject, runInInjectionContext } from '@angular/core';
import { CanActivateFn, Router } from '@angular/router';
import { consumeInvitation } from './invitation-return';
import { AuthService, signInRedirect } from '@jagveerllc/platform/auth';

/**
 * Requires a signed-in account; otherwise starts sign-in and comes back to the requested URL. When sign-in can't start,
 * the sign-in page is there to try again.
 */
export const authGuard: CanActivateFn = async (_route, state) => {
  const auth = inject(AuthService);
  const router = inject(Router);
  const injector = inject(EnvironmentInjector);
  await auth.init();
  const invitation = state.url === '/' ? consumeInvitation() : null;
  if (auth.isAuthenticated()) {
    return true;
  }
  const returnUrl = invitation ?? state.url;
  // Not awaited: it settles only when the browser didn't leave, or came back with its Back button.
  void auth
    .login(returnUrl)
    .then(() => runInInjectionContext(injector, () => signInRedirect(returnUrl)))
    .then((page) => page && router.navigateByUrl(page));
  return false;
};
