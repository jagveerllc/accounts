import { HttpErrorResponse } from '@angular/common/http';
import { TestBed } from '@angular/core/testing';
import { ActivatedRoute, convertToParamMap, provideRouter, Router } from '@angular/router';
import { of, throwError } from 'rxjs';
import { AuthService } from '@/core/auth';
import { provideTestAppConfig } from '@/core/config/app-config.testing';
import { AccountsApi } from '@/core/services/accounts-api';
import { AccountDeletionPreview } from '@/core/services/api.types';
import { WorkspaceStore } from '@/core/services/workspace.store';
import { AccountPage, DELETE_RETURN_URL, securityLinks } from './account.page';

const preview = (overrides: Partial<AccountDeletionPreview> = {}): AccountDeletionPreview => ({
  canDelete: true,
  recentSignInRequired: false,
  confirmation: 'ada@example.com',
  deleted: [
    {
      id: 'ws_p',
      slug: 'ada',
      name: 'Personal',
      kind: 'personal',
      role: 'owner',
      creditUsd: '5.000000',
    },
    { id: 'ws_s', slug: 'solo', name: 'Solo', kind: 'team', role: 'owner', creditUsd: null },
  ],
  left: [{ id: 'ws_b', slug: 'bobs', name: 'Bobs', kind: 'team', role: 'member', creditUsd: null }],
  blockers: [],
  ...overrides,
});

const problem = (status: number, code: string, detail = 'Refused.') =>
  new HttpErrorResponse({ status, error: { code, detail } });

async function render(
  options: {
    consent?: 'blocked' | 'requested';
    preview?: AccountDeletionPreview;
    deleteAccount?: ReturnType<typeof vi.fn>;
    query?: Record<string, string>;
    connectorsEnabled?: boolean;
    linkedAccountsEnabled?: boolean;
    supportOrigin?: string;
  } = {}
) {
  const api = {
    accountDeletion: vi.fn(() => of(options.preview ?? preview())),
    deleteAccount: options.deleteAccount ?? vi.fn(() => of(undefined)),
    exportAccountData: vi.fn(),
    invitationConsent: vi.fn((request: boolean) =>
      of({ state: request ? 'requested' : 'blocked' })
    ),
  };
  const auth = {
    login: vi.fn().mockResolvedValue(undefined),
    logout: vi.fn().mockResolvedValue(undefined),
  };
  TestBed.configureTestingModule({
    imports: [AccountPage],
    providers: [
      provideRouter([]),
      provideTestAppConfig({
        marketplace: true,
        supportOrigin: options.supportOrigin,
        connectors: options.connectorsEnabled ?? false,
        linkedAccounts: options.linkedAccountsEnabled ?? false,
      }),
      { provide: AccountsApi, useValue: api },
      { provide: AuthService, useValue: auth },
      {
        provide: WorkspaceStore,
        useValue: {
          me: () => ({ name: 'Ada', email: 'ada@example.com', invitationConsent: options.consent }),
          refresh: vi.fn(),
        },
      },
      {
        provide: ActivatedRoute,
        useValue: { snapshot: { queryParamMap: convertToParamMap(options.query ?? {}) } },
      },
    ],
  });
  vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
  const fixture = TestBed.createComponent(AccountPage);
  fixture.detectChanges();
  const settle = async () => {
    await fixture.whenStable();
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();
  };
  await settle();
  const el = fixture.nativeElement as HTMLElement;
  const button = (testId: string) =>
    el.querySelector<HTMLButtonElement>(`[data-testid=${testId}]`)!;
  const type = async (text: string) => {
    const input = el.querySelector<HTMLInputElement>('#delete-confirm')!;
    input.value = text;
    input.dispatchEvent(new Event('input'));
    await settle();
  };
  return { fixture, el, api, auth, button, type, settle };
}

describe('AccountPage', () => {
  it('opens public Support without a referrer or links to retired decisions', async () => {
    const { el } = await render({ supportOrigin: 'https://support.example' });
    expect(el.querySelector('a[href="https://support.example"]')?.getAttribute('rel')).toBe(
      'noreferrer'
    );
    expect(el.querySelector('a[href="/decisions"]')).toBeNull();
  });

  it.each(['blocked', 'requested'] as const)(
    'only updates invitation preference %s when clicked',
    async (consent) => {
      const { api, button, settle } = await render({ consent });
      expect(api.invitationConsent).not.toHaveBeenCalled();
      button('invite-consent').click();
      await settle();
      expect(api.invitationConsent).toHaveBeenCalledWith(consent === 'blocked');
    }
  );

  it('keeps the route to revoke existing connections while new connections are paused', async () => {
    const { el } = await render({ connectorsEnabled: false });
    expect(el.querySelector('a[href^="/account/connections"]')?.textContent).toContain('paused');
  });

  it('links to Connected apps from Sign-in and security when enabled', async () => {
    const { el } = await render({ connectorsEnabled: true });
    const link = el.querySelector<HTMLAnchorElement>(
      '[data-testid=security-section] a[href^="/account/connections"]'
    )!;
    expect(link.textContent).toContain('Connected apps');
  });

  it('lists what goes with the account, the Teams it leaves and lost credit', async () => {
    const { el, button } = await render();

    const deleted = el.querySelector('[data-testid=deleted-workspaces]')!.textContent!;
    expect(deleted).toContain('Your Personal workspace');
    expect(deleted).toContain('$5.00 of credit is lost');
    expect(deleted).toContain('Solo (solo)');
    expect(el.querySelector('[data-testid=left-workspaces]')!.textContent).toContain('Bobs (bobs)');
    expect(button('delete-account').disabled).toBe(false);
  });

  it('shows the blockers with links and keeps the button disabled', async () => {
    const { el, button } = await render({
      preview: preview({
        canDelete: false,
        blockers: [
          {
            code: 'sole-owner',
            workspaceId: 'ws_x',
            workspaceSlug: 'shared',
            workspaceName: 'Shared',
            message: 'You are the only Owner of Shared.',
          },
        ],
      }),
    });

    const blocker = el.querySelector('[data-blocker=sole-owner]')!;
    expect(blocker.textContent).toContain('only Owner of Shared');
    expect(blocker.textContent).toContain('Settings (shared)');
    expect(blocker.querySelector('a')!.getAttribute('href')).toBe('/w/shared/settings');
    expect(button('delete-account').disabled).toBe(true);
  });

  it('links account-level membership blockers to Marketplace', async () => {
    const { el, button } = await render({
      preview: preview({
        canDelete: false,
        blockers: [
          {
            code: 'marketplace-membership',
            workspaceId: '',
            workspaceSlug: '',
            workspaceName: '',
            message: 'Cancel your creator membership.',
          },
        ],
      }),
    });
    const link = el.querySelector('[data-blocker=marketplace-membership] a')!;
    expect(link.getAttribute('href')).toBe('/marketplace');
    expect(button('delete-account').disabled).toBe(true);
  });

  it('deletes only after the confirmation is typed, then signs out to the goodbye page', async () => {
    const { auth, api, button, type, settle, el } = await render();
    button('delete-account').click();
    await settle();
    const said = el.querySelector('[role=dialog]')?.textContent;
    expect(said).toContain('Solo (solo)');
    expect(said).toContain('Bobs (bobs)');

    expect(button('confirm-delete-account').disabled).toBe(true);
    await type('someone@example.com');
    expect(button('confirm-delete-account').disabled).toBe(true);
    await type(' ADA@example.com ');
    expect(button('confirm-delete-account').disabled).toBe(false);

    button('confirm-delete-account').click();
    await settle();
    expect(api.deleteAccount).toHaveBeenCalledWith('ADA@example.com');
    expect(auth.logout).toHaveBeenCalledWith({ endSession: false, redirectTo: '/account-deleted' });
  });

  it('asks to sign in again when the sign-in is too old, before or on delete', async () => {
    const stale = await render({ preview: preview({ recentSignInRequired: true }) });
    stale.button('delete-account').click();
    await stale.settle();
    stale.button('sign-in-again').click();
    expect(stale.auth.login).toHaveBeenCalledWith(DELETE_RETURN_URL, { reauthenticate: true });

    TestBed.resetTestingModule();
    const late = await render({
      deleteAccount: vi.fn(() => throwError(() => problem(403, 'recent-sign-in-required'))),
    });
    late.button('delete-account').click();
    await late.settle();
    await late.type('ada@example.com');
    late.button('confirm-delete-account').click();
    await late.settle();
    expect(late.button('sign-in-again')).not.toBeNull();
    expect(late.auth.logout).not.toHaveBeenCalled();
  });

  it('opens the confirmation on return from signing in again', async () => {
    const { el } = await render({ query: { delete: '1' } });

    expect(el.querySelector('#delete-confirm')).not.toBeNull();
    expect(TestBed.inject(Router).navigate).toHaveBeenCalled();
  });

  it('shows other errors in the dialog', async () => {
    const { el, button, type, settle } = await render({
      deleteAccount: vi.fn(() =>
        throwError(() => problem(400, 'confirmation-mismatch', 'Type ada@example.com to confirm.'))
      ),
    });
    button('delete-account').click();
    await settle();
    await type('ada@example.com');
    button('confirm-delete-account').click();
    await settle();

    expect(el.querySelector('[role=dialog] .field-error')!.textContent).toContain(
      'Type ada@example.com to confirm.'
    );
  });

  it('has the Download your data section before deleting', async () => {
    const { el } = await render();

    const sections = [...el.querySelectorAll('section[data-testid]')].map((s) =>
      s.getAttribute('data-testid')
    );
    expect(sections).toEqual(['security-section', 'data-export-section', 'delete-account-section']);
  });

  it('labels the security console and hides account linking unless explicitly enabled', async () => {
    const { el } = await render();
    expect(el.querySelector('[data-testid=security-section]')?.textContent).toContain(
      'Sign-in settings'
    );
    expect(el.querySelectorAll('[data-security]')).toHaveLength(2);
    expect(el.textContent).not.toContain('Linked accounts');
  });

  it('links to the sign-in service for password, two-factor, devices and linked accounts', async () => {
    const { el } = await render({ linkedAccountsEnabled: true });

    const links = [
      ...el.querySelectorAll<HTMLAnchorElement>('[data-testid=security-section] a[data-security]'),
    ];
    expect(links.map((a) => a.getAttribute('data-security'))).toEqual([
      'account-security/signing-in',
      'account-security/device-activity',
      'account-security/linked-accounts',
    ]);
    const url = new URL(links[0].href);
    expect(url.origin + url.pathname).toBe(
      'https://login.example.com/realms/example/account/account-security/signing-in'
    );
    expect(url.searchParams.get('referrer')).toBe('account-center');
    expect(url.searchParams.has('referrer_uri')).toBe(false);
  });
});

describe('securityLinks', () => {
  it('builds the account console URLs from the realm URL, with or without a trailing slash', () => {
    const [signingIn] = securityLinks('https://login.example.com/realms/jagveer/');
    expect(signingIn.url).toBe(
      'https://login.example.com/realms/jagveer/account/account-security/signing-in?referrer=account-center'
    );
  });
});

it('requires the current confirmation dialog and recent sign-in for every deletion attempt', async () => {
  const { fixture, api } = await render();
  const page = fixture.componentInstance;
  page.openDialog();
  page.typed.set('ada@example.com');
  page.closeDialog();
  await page.delete();
  expect(api.deleteAccount).not.toHaveBeenCalled();

  page.openDialog();
  page.typed.set('ada@example.com');
  page.needsSignIn.set(true);
  await page.delete();
  expect(api.deleteAccount).not.toHaveBeenCalled();
});
