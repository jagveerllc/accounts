import { HttpErrorResponse } from '@angular/common/http';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { of, throwError } from 'rxjs';
import { AuthService } from '@/core/auth';
import { AccountsApi } from '@/core/services/accounts-api';
import { InviteLinkPreview } from '@/core/services/api.types';
import { WorkspaceStore } from '@/core/services/workspace.store';
import { testWorkspace } from '@/core/services/workspace.testing';
import { provideTestAppConfig } from '@/core/config/app-config.testing';
import { provideTestWayBack } from '@/core/navigation/way-back.testing';
import { JoinLinkPage } from './join-link.page';

const preview = (overrides: Partial<InviteLinkPreview> = {}): InviteLinkPreview => ({
  workspaceName: 'Acme',
  role: 'viewer',
  createdBy: 'Ada',
  memberCount: 3,
  status: 'active',
  expiresAt: '2026-12-17T10:00:00Z',
  ...overrides,
});

const acme = testWorkspace({ id: 'ws_acme', slug: 'acme', name: 'Acme', role: 'viewer' });

async function render(options: { signedIn?: boolean; api?: Record<string, unknown> } = {}) {
  const api = {
    previewInviteLink: vi.fn(() => of(preview())),
    joinByInviteLink: vi.fn(() => of(acme)),
    ...options.api,
  };
  const auth = {
    init: vi.fn().mockResolvedValue(undefined),
    isAuthenticated: () => options.signedIn ?? false,
    email: () => 'bob@example.com',
    login: vi.fn().mockResolvedValue(undefined),
    logout: vi.fn().mockResolvedValue(undefined),
  };
  const store = { refresh: vi.fn().mockResolvedValue({}) };
  TestBed.configureTestingModule({
    imports: [JoinLinkPage],
    providers: [
      provideRouter([]),
      provideTestAppConfig(),
      provideTestWayBack(),
      { provide: AccountsApi, useValue: api },
      { provide: AuthService, useValue: auth },
      { provide: WorkspaceStore, useValue: store },
    ],
  });
  const fixture = TestBed.createComponent(JoinLinkPage);
  fixture.componentRef.setInput('token', 'tok');
  const settle = async () => {
    fixture.detectChanges();
    await new Promise((resolve) => setTimeout(resolve));
    fixture.detectChanges();
  };
  await settle();
  const el = fixture.nativeElement as HTMLElement;
  const click = async (name: string) => {
    [...el.querySelectorAll('button')].find((b) => b.textContent!.includes(name))!.click();
    await settle();
  };
  return { el, click, api, auth, store };
}

describe('JoinLinkPage', () => {
  it('previews the Team before sign-in and signs in to join', async () => {
    const { el, click, api, auth } = await render();
    expect(api.previewInviteLink).toHaveBeenCalledWith('tok');
    expect(el.querySelector('h1')?.textContent).toContain('Join Acme');
    expect(el.textContent).toContain('Ada shared a link to join this team as Viewer');
    expect(el.textContent).toContain('3 members');
    expect(el.querySelector('[data-testid=join-team]')).toBeNull();

    await click('Sign in to join');
    expect(auth.login).toHaveBeenCalled();
  });

  it('joins once signed in', async () => {
    const { el, click, api, store } = await render({ signedIn: true });
    expect(el.textContent).toContain('bob@example.com');
    await click('Join Acme');
    expect(api.joinByInviteLink).toHaveBeenCalledWith('tok');
    expect(store.refresh).toHaveBeenCalled();
    expect(el.querySelector('[data-testid=joined-team]')?.textContent).toContain('You joined Acme');
    expect(el.textContent).toContain('Your role is Viewer');
  });

  it('says why a link no longer works', async () => {
    const { el } = await render({
      api: { previewInviteLink: vi.fn(() => of(preview({ status: 'usedUp' }))) },
    });
    expect(el.querySelector('[role=alert]')?.textContent).toContain(
      'used as many times as it allows'
    );

    TestBed.resetTestingModule();
    const missing = await render({
      api: {
        previewInviteLink: vi.fn(() =>
          throwError(
            () =>
              new HttpErrorResponse({
                status: 404,
                error: { code: 'invite-link-not-found', detail: 'This invite link is not valid.' },
              })
          )
        ),
      },
    });
    expect(missing.el.querySelector('h1')?.textContent).toContain("This link doesn't work");
  });

  it('offers another account when the email is not verified', async () => {
    const { el, click, auth } = await render({
      signedIn: true,
      api: {
        joinByInviteLink: vi.fn(() =>
          throwError(
            () =>
              new HttpErrorResponse({
                status: 403,
                error: { code: 'email-not-verified', detail: 'Verify your email first.' },
              })
          )
        ),
      },
    });
    await click('Join Acme');
    expect(el.querySelector('[role=alert]')?.textContent).toContain("isn't verified yet");
    await click('Use another account');
    expect(auth.logout).toHaveBeenCalled();
  });
});
