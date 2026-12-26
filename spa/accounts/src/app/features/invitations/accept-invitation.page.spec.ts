import { HttpErrorResponse } from '@angular/common/http';
import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { Router, provideRouter } from '@angular/router';
import { Observable, of, throwError } from 'rxjs';
import { AuthService } from '@/core/auth';
import { provideTestAppConfig } from '@/core/config/app-config.testing';
import { provideTestWayBack } from '@/core/navigation/way-back.testing';
import { formatDate } from '@jagveerllc/platform/i18n';
import { AccountsApi } from '@/core/services/accounts-api';
import { InvitationPreview, Workspace } from '@/core/services/api.types';
import { WorkspaceStore } from '@/core/services/workspace.store';
import { testWorkspace } from '@/core/services/workspace.testing';
import { AcceptInvitationPage } from './accept-invitation.page';

const EXPIRES = '2026-12-17T00:00:00Z';
const preview = (overrides: Partial<InvitationPreview> = {}): InvitationPreview => ({
  workspaceName: 'Acme',
  workspaceKind: 'team',
  role: 'member',
  invitedBy: 'Grace Hopper',
  emailHint: 'a***@example.com',
  status: 'pending',
  expiresAt: EXPIRES,
  ...overrides,
});
const acme = testWorkspace({ id: 'ws_acme', slug: 'acme', name: 'Acme', role: 'member' });
const problem = (status: number, code: string, detail: string) =>
  new HttpErrorResponse({ status, error: { code, detail } });

interface Options {
  token?: string;
  wayBack?: Parameters<typeof provideTestWayBack>;
  signedIn?: boolean;
  previewInvitation?: () => Observable<InvitationPreview>;
  acceptInvitation?: () => Observable<Workspace>;
}

async function render(options: Options = {}) {
  const api = {
    previewInvitation: vi.fn(options.previewInvitation ?? (() => of(preview()))),
    acceptInvitation: vi.fn(options.acceptInvitation ?? (() => of(acme))),
  };
  const auth = {
    init: vi.fn(() => Promise.resolve()),
    isAuthenticated: signal(options.signedIn ?? false),
    email: signal(options.signedIn ? 'ada@example.com' : null),
    login: vi.fn(() => Promise.resolve()),
    logout: vi.fn(() => Promise.resolve()),
  };
  const store = { refresh: vi.fn(() => Promise.resolve()) };
  TestBed.configureTestingModule({
    imports: [AcceptInvitationPage],
    providers: [
      provideRouter([]),
      provideTestAppConfig(),
      provideTestWayBack(...(options.wayBack ?? [])),
      { provide: AccountsApi, useValue: api },
      { provide: AuthService, useValue: auth },
      { provide: WorkspaceStore, useValue: store },
    ],
  });
  vi.spyOn(TestBed.inject(Router), 'url', 'get').mockReturnValue('/invitations/accept?token=t1');
  const fixture = TestBed.createComponent(AcceptInvitationPage);
  if (options.token !== undefined) {
    fixture.componentRef.setInput('token', options.token);
  }
  /** Lets the page's promise chains finish, then renders. */
  const settle = async () => {
    fixture.detectChanges();
    await new Promise((resolve) => setTimeout(resolve));
    await fixture.whenStable();
    fixture.detectChanges();
  };
  await settle();
  const el = fixture.nativeElement as HTMLElement;
  const text = () => el.textContent!.replace(/\s+/g, ' ');
  const click = async (button: HTMLElement | null) => {
    button!.click();
    await settle();
  };
  const buttonNamed = (name: string) =>
    [...el.querySelectorAll<HTMLButtonElement>('button')].find((b) =>
      b.textContent!.includes(name)
    ) ?? null;
  return { fixture, el, api, auth, store, settle, text, click, buttonNamed };
}

describe('AcceptInvitationPage', () => {
  it('without a token, says the link is not valid and loads nothing', async () => {
    const { el, api, text } = await render();

    expect(api.previewInvitation).not.toHaveBeenCalled();
    expect(el.querySelector('h1')?.textContent).toContain("This link doesn't work");
    expect(text()).toContain('Part of it is missing.');
    expect(el.querySelector('a[href="/"]')?.textContent).toContain('Go to your account');
  });

  it('signed out: shows the team, who invited which address, the role and expiry, and signs in back to this page', async () => {
    const { el, api, auth, text, click, buttonNamed } = await render({ token: 't1' });

    expect(api.previewInvitation).toHaveBeenCalledWith('t1');
    expect(el.querySelector('h1')?.textContent).toContain('Join Acme');
    expect(text()).toContain('Grace Hopper invited a***@example.com to join this team as Member.');
    expect(text()).toContain(`The link works until ${formatDate(EXPIRES)}.`);
    expect(text()).toContain('Sign in with the invited email address to join.');
    expect(el.querySelector('[data-testid=join-team]')).toBeNull();

    await click(buttonNamed('Sign in to join'));
    expect(auth.login).toHaveBeenCalledWith('/invitations/accept?token=t1');
  });

  it("says Someone when the inviter's name is unknown", async () => {
    const { text } = await render({
      token: 't1',
      previewInvitation: () => of(preview({ invitedBy: '' })),
    });

    expect(text()).toContain('Someone invited a***@example.com');
  });

  it('signed in: accepts, reloads the workspaces and opens the workspace, with "Back to" the app', async () => {
    const { el, api, store, text, click } = await render({
      token: 't1',
      wayBack: ['chaox', 'https://app.chaox.io/'],
      signedIn: true,
    });
    expect(text()).toContain('Signed in as ada@example.com.');

    await click(el.querySelector('[data-testid=join-team]'));

    expect(api.acceptInvitation).toHaveBeenCalledWith('t1');
    expect(store.refresh).toHaveBeenCalled();
    const accepted = el.querySelector<HTMLElement>('[data-testid=joined-team]')!;
    expect(accepted.querySelector('h1')?.textContent).toContain('You joined Acme');
    expect(accepted.textContent).toContain('Your role is Member.');
    expect(accepted.querySelector('[data-testid=return-to-product]')?.getAttribute('href')).toBe(
      'https://app.chaox.io/'
    );
    expect(accepted.querySelector('a[href="/w/acme/overview"]')?.textContent).toContain(
      'Open workspace'
    );
  });

  for (const code of ['email-mismatch', 'email-not-verified']) {
    it(`for ${code}, shows the problem and offers another account`, async () => {
      const detail = 'Sign in with the invited email address.';
      const shown = code === 'email-mismatch' ? detail : "isn't verified yet";
      const { el, auth, click, buttonNamed } = await render({
        token: 't1',
        signedIn: true,
        acceptInvitation: () => throwError(() => problem(403, code, detail)),
      });
      expect(buttonNamed('Use another account')).toBeNull();

      await click(el.querySelector('[data-testid=join-team]'));

      expect(el.querySelector('[role=alert]')?.textContent).toContain(shown);
      expect(el.querySelector('[data-testid=joined-team]')).toBeNull();
      await click(buttonNamed('Use another account'));
      expect(auth.logout).toHaveBeenCalledWith({ redirectTo: '/invitations/accept?token=t1' });
    });
  }

  it('for any other problem, shows it without offering another account', async () => {
    const { el, click, buttonNamed } = await render({
      token: 't1',
      signedIn: true,
      acceptInvitation: () =>
        throwError(() => problem(409, 'members-limit', 'The team has no free seat.')),
    });

    await click(el.querySelector('[data-testid=join-team]'));

    expect(el.querySelector('[role=alert]')?.textContent).toContain('The team has no free seat.');
    expect(buttonNamed('Use another account')).toBeNull();
    expect((el.querySelector('[data-testid=join-team]') as HTMLButtonElement).disabled).toBe(false);
  });

  for (const [status, message] of [
    ['accepted', 'This invitation has already been used.'],
    ['revoked', 'This invitation was revoked.'],
    ['expired', 'This invitation has expired. Ask for a new one.'],
  ] as const) {
    it(`for an ${status} invitation, says so and offers no way to accept`, async () => {
      const { el, buttonNamed } = await render({
        token: 't1',
        signedIn: true,
        previewInvitation: () => of(preview({ status })),
      });

      expect(el.querySelector('[role=alert]')?.textContent).toContain(message);
      expect(el.querySelector('[data-testid=join-team]')).toBeNull();
      expect(buttonNamed('Sign in to join')).toBeNull();
      expect(el.querySelector('a[href="/"]')?.textContent).toContain('Go to your account');
    });
  }

  it("says why there is no invitation, with the API's words", async () => {
    const { el, text } = await render({
      token: 'nope',
      previewInvitation: () =>
        throwError(() => problem(404, 'invitation-not-found', 'No invitation matches this link.')),
    });

    expect(el.querySelector('h1')?.textContent).toContain("This link doesn't work");
    expect(text()).toContain('No invitation matches this link.');
  });

  it('offers to try again when the invitation could not be read', async () => {
    const previewInvitation = vi
      .fn()
      .mockReturnValueOnce(throwError(() => problem(429, 'rate-limited', 'Too many requests.')))
      .mockReturnValueOnce(of(preview()));
    const { el, text, click } = await render({ token: 't1', previewInvitation });

    expect(el.querySelector('[role=alert]')?.textContent).toContain('Too many requests.');
    expect(text()).not.toContain("This link doesn't work");
    await click(el.querySelector('[role=alert] button'));
    expect(el.querySelector('h1')?.textContent).toContain('Join Acme');
  });
});
