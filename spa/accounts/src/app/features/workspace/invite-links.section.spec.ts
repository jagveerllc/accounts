import { HttpErrorResponse } from '@angular/common/http';
import { TestBed } from '@angular/core/testing';
import { of, throwError } from 'rxjs';
import { AccountsApi } from '@/core/services/accounts-api';
import { InviteLink, Workspace } from '@/core/services/api.types';
import { ToastService } from '@jagveerllc/platform/ui';
import { InviteLinksSection, lifetimeDays } from './invite-links.section';

const team: Workspace = {
  id: 'ws_1',
  slug: 'acme',
  name: 'Acme',
  kind: 'team',
  role: 'admin',
  memberCount: 2,
  agentCount: 0,
  createdAt: '2026-11-01T00:00:00Z',
  permissions: {
    canRename: true,
    canManageMembers: true,
    canDelete: false,
    canTransferOwnership: false,
    canLeave: true,
  },
};

const link = (id: string, overrides: Partial<InviteLink> = {}): InviteLink => ({
  id,
  role: 'member',
  status: 'active',
  createdBy: 'Ada',
  createdAt: '2026-12-01T10:00:00Z',
  expiresAt: '2026-12-15T10:00:00Z',
  maxUses: 25,
  useCount: 3,
  lastUsedAt: '2026-12-02T10:00:00Z',
  renewedAt: null,
  ...overrides,
});

async function render(api: Record<string, unknown>) {
  const toast = { success: vi.fn(), info: vi.fn(), error: vi.fn() };
  TestBed.configureTestingModule({
    imports: [InviteLinksSection],
    providers: [
      { provide: AccountsApi, useValue: api },
      { provide: ToastService, useValue: toast },
    ],
  });
  const fixture = TestBed.createComponent(InviteLinksSection);
  fixture.componentRef.setInput('workspace', team);
  const settle = async () => {
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();
  };
  await settle();
  return { fixture, el: fixture.nativeElement as HTMLElement, settle, toast };
}

describe('InviteLinksSection', () => {
  it('lists the links with their uses and status', async () => {
    const api = {
      inviteLinks: vi.fn(() =>
        of([link('lnk_a'), link('lnk_b', { status: 'usedUp', role: 'viewer', useCount: 25 })])
      ),
    };
    const { el } = await render(api);

    expect(api.inviteLinks).toHaveBeenCalledWith('ws_1');
    const rows = el.querySelectorAll('[data-link]');
    expect(rows).toHaveLength(2);
    expect(rows[0].textContent).toContain('3 of 25 uses');
    expect(rows[1].getAttribute('data-status')).toBe('usedUp');
    expect(rows[1].textContent).toContain('Used up');
  });

  it('creates a link and shows its address once', async () => {
    const created = link('lnk_new', { useCount: 0, maxUses: 10 });
    const api = {
      inviteLinks: vi
        .fn()
        .mockReturnValueOnce(of([]))
        .mockReturnValue(of([created])),
      createInviteLink: vi.fn(() =>
        of({ link: created, url: 'https://account.example.com/join/secret' })
      ),
    };
    const { fixture, el, settle } = await render(api);
    expect(el.textContent).toContain('No invite links.');

    fixture.componentInstance.openCreate();
    await settle();
    fixture.componentInstance.role = 'viewer';
    fixture.componentInstance.expiresInDays = 14;
    fixture.componentInstance.maxUses = 10;
    await fixture.componentInstance.create();
    await settle();

    expect(api.createInviteLink).toHaveBeenCalledWith('ws_1', {
      role: 'viewer',
      expiresInDays: 14,
      maxUses: 10,
    });
    expect(el.querySelector('[data-testid=invite-link-url]')?.textContent).toContain(
      'https://account.example.com/join/secret'
    );
    expect(el.querySelector('[data-testid=invite-link-form]')).toBeNull();
    expect(el.querySelectorAll('[data-link]')).toHaveLength(1);
  });

  it('refuses a number of uses out of range and shows the API refusal', async () => {
    const api = {
      inviteLinks: vi.fn(() => of([])),
      createInviteLink: vi.fn(() =>
        throwError(
          () =>
            new HttpErrorResponse({
              status: 409,
              error: {
                code: 'invite-link-limit',
                detail: 'A team can have at most 20 usable invite links.',
              },
            })
        )
      ),
    };
    const { fixture, el, settle } = await render(api);
    fixture.componentInstance.openCreate();
    fixture.componentInstance.maxUses = 401;
    expect(fixture.componentInstance.validUses()).toBe(false);
    await fixture.componentInstance.create();
    expect(api.createInviteLink).not.toHaveBeenCalled();
    await settle();
    const input = el.querySelector('#link-uses')!;
    expect(input.getAttribute('aria-invalid')).toBe('true');
    expect(input.getAttribute('aria-describedby')).toContain('link-uses-error');
    expect(el.querySelector('#link-uses-error')?.textContent).toContain('whole number');

    fixture.componentInstance.maxUses = 400;
    await fixture.componentInstance.create();
    await settle();
    expect(el.querySelector('[role=alert]')?.textContent).toContain(
      'at most 20 usable invite links'
    );
  });

  it('renews with the same lifetime and uses, and revokes', async () => {
    const old = link('lnk_a', {
      status: 'expired',
      createdAt: '2026-11-01T10:00:00Z',
      expiresAt: '2026-11-15T10:00:00Z',
    });
    const renewed = link('lnk_a', {
      useCount: 0,
      renewedAt: '2026-12-10T10:00:00Z',
      expiresAt: '2026-12-24T10:00:00Z',
    });
    const api = {
      inviteLinks: vi
        .fn()
        .mockReturnValueOnce(of([old]))
        .mockReturnValue(of([renewed])),
      renewInviteLink: vi.fn(() =>
        of({ link: renewed, url: 'https://account.example.com/join/new' })
      ),
      revokeInviteLink: vi.fn(() => of(undefined)),
    };
    const { fixture, el, settle, toast } = await render(api);

    fixture.componentInstance.renewal.ask(old);
    await settle();
    expect(el.textContent).toContain('works for 14 days and 25 uses');
    await fixture.componentInstance.renew();
    await settle();
    expect(api.renewInviteLink).toHaveBeenCalledWith('ws_1', 'lnk_a', {
      expiresInDays: 14,
      maxUses: 25,
    });
    expect(el.querySelector('[data-testid=invite-link-url]')?.textContent).toContain('/join/new');

    fixture.componentInstance.revocation.ask(renewed);
    await fixture.componentInstance.revoke();
    await settle();
    expect(api.revokeInviteLink).toHaveBeenCalledWith('ws_1', 'lnk_a');
    expect(toast.success).toHaveBeenCalledWith('Link revoked.');
    expect(el.querySelector('[data-testid=invite-link-url]')).toBeNull();
  });
});

it('keeps the dialog open with the reason when a link can’t be revoked', async () => {
  const { fixture, el, settle } = await render({
    inviteLinks: () => of([link('lnk_a')]),
    revokeInviteLink: () => throwError(() => new Error('offline')),
  });
  fixture.componentInstance.revocation.ask(link('lnk_a'));
  await fixture.componentInstance.revoke();
  await settle();
  expect(el.querySelector('[role=alertdialog] [role=alert]')).not.toBeNull();
  expect(el.querySelectorAll('[data-link]')).toHaveLength(1);
});

describe('lifetimeDays', () => {
  it('measures from the last renewal and stays within 1 to 30 days', () => {
    expect(
      lifetimeDays(
        link('a', { createdAt: '2026-12-01T00:00:00Z', expiresAt: '2026-12-08T00:00:00Z' })
      )
    ).toBe(7);
    expect(
      lifetimeDays(
        link('a', {
          createdAt: '2026-10-01T00:00:00Z',
          renewedAt: '2026-12-01T00:00:00Z',
          expiresAt: '2026-12-02T00:00:00Z',
        })
      )
    ).toBe(1);
    expect(
      lifetimeDays(
        link('a', { createdAt: '2026-10-01T00:00:00Z', expiresAt: '2026-12-31T00:00:00Z' })
      )
    ).toBe(30);
  });
});
