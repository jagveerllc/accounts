import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { ActivatedRouteSnapshot, Router, RouterStateSnapshot } from '@angular/router';
import { AuthService } from '@jagveerllc/platform/auth';
import { rememberInvitation } from './invitation-return';
import { authGuard } from './auth.guard';

function setUp(signedIn: boolean) {
  const order: string[] = [];
  const isAuthenticated = signal(false);
  const auth = {
    isAuthenticated,
    init: vi.fn(async () => {
      order.push('init');
      isAuthenticated.set(signedIn);
    }),
    // Like an OIDC redirect: never settles.
    login: vi.fn(() => {
      order.push('login');
      return new Promise<void>(() => undefined);
    }),
  };
  TestBed.configureTestingModule({
    providers: [{ provide: AuthService, useValue: auth }],
  });
  const router = TestBed.inject(Router);
  const navigated = vi.spyOn(router, 'navigateByUrl').mockResolvedValue(true);
  const run = (url: string) =>
    TestBed.runInInjectionContext(() =>
      authGuard({} as ActivatedRouteSnapshot, { url } as RouterStateSnapshot)
    );
  return { auth, order, navigated, run };
}

describe('authGuard', () => {
  it('ignores expired, non-invitation and off-site logout paths', async () => {
    const { auth, run } = setUp(false);
    rememberInvitation('/join/tok');
    const clock = vi.spyOn(Date, 'now').mockReturnValue(Date.now() + 6 * 60 * 1000);
    try {
      await run('/');
    } finally {
      clock.mockRestore();
    }
    for (const path of ['/billing', '//evil.example.org', '/auth/callback']) {
      rememberInvitation(path);
      await run('/');
    }
    expect(auth.login.mock.calls).toEqual([['/'], ['/'], ['/'], ['/']]);
  });

  it('lets a signed-in account through once the session is restored', async () => {
    const { auth, order, run } = setUp(true);

    await expect(run('/w/acme/billing')).resolves.toBe(true);
    expect(order).toEqual(['init']);
    expect(auth.login).not.toHaveBeenCalled();
  });

  it('starts sign-in back to the requested URL, without waiting for the redirect, and blocks the route', async () => {
    const { auth, order, run } = setUp(false);

    await expect(run('/billing?product=chaox&return=https%3A%2F%2Fapp.chaox.io%2F')).resolves.toBe(
      false
    );
    expect(order).toEqual(['init', 'login']);
    expect(auth.login).toHaveBeenCalledWith(
      '/billing?product=chaox&return=https%3A%2F%2Fapp.chaox.io%2F'
    );
  });

  it('opens the sign-in page, to try again, when sign-in can’t start', async () => {
    const { auth, navigated, run } = setUp(false);
    auth.login.mockResolvedValue(undefined);

    await expect(run('/connect/consent?app=chaox#request=secret')).resolves.toBe(false);
    // What follows the hash stays there: the server must not see it.
    await vi.waitFor(() =>
      expect(String(navigated.mock.calls[0]?.[0])).toBe(
        '/signin?returnUrl=%2Fconnect%2Fconsent%3Fapp%3Dchaox#request=secret'
      )
    );
  });
});
