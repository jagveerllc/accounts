import { HttpErrorResponse } from '@angular/common/http';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { Observable, of, throwError } from 'rxjs';
import { provideTestAppConfig } from '@/core/config/app-config.testing';
import { AccountsApi } from '@/core/services/accounts-api';
import { formatDate } from '@jagveerllc/platform/i18n';
import {
  Agent,
  Entitlements,
  Invitation,
  Member,
  PlanChangePreview,
  Workspace,
  WorkspaceRole,
} from '@/core/services/api.types';
import { ToastService } from '@jagveerllc/platform/ui';
import { WorkspaceStore } from '@/core/services/workspace.store';
import { CurrentWorkspace } from './current-workspace';
import { activeLabel, MembersPage } from './members.page';

const manager = (role: WorkspaceRole) => role === 'owner' || role === 'admin';

const workspace = (role: WorkspaceRole, kind: Workspace['kind'] = 'team'): Workspace => ({
  id: 'ws_1',
  slug: 'acme',
  name: 'Acme',
  kind,
  role,
  memberCount: 2,
  agentCount: 2,
  createdAt: '2026-11-01T00:00:00Z',
  permissions: {
    canRename: manager(role),
    canManageMembers: kind === 'team' && manager(role),
    canDelete: role === 'owner',
    canTransferOwnership: role === 'owner',
    canLeave: true,
  },
});

const people: Member[] = [
  {
    accountId: 'acc_alice',
    name: 'Alice Owner',
    email: 'alice@example.com',
    role: 'owner',
    billable: true,
    joinedAt: '2026-11-01T00:00:00Z',
    isYou: true,
  },
  {
    accountId: 'acc_bob',
    name: 'Bob',
    email: 'bob@example.com',
    role: 'member',
    billable: true,
    joinedAt: '2026-11-02T00:00:00Z',
    isYou: false,
  },
];

const agent = (
  id: string,
  name: string,
  role: Agent['role'],
  createdByName: string,
  createdByEmail = ''
): Agent => ({
  id,
  product: 'caxadia',
  productName: 'Caxadia',
  name,
  role,
  billable: role === 'member',
  createdByName,
  createdByEmail,
  createdAt: '2026-11-20T10:00:00Z',
});

const agents = [
  agent('agt_scout', 'Scout', 'member', 'Alice Owner'),
  agent('agt_lookout', 'Lookout', 'viewer', ''),
];

const entitlements = (members: number | null = null): Entitlements => ({
  workspaceId: 'ws_1',
  usageTier: 'team',
  products: [],
  members: { count: 4, limit: members },
  seats: { count: 3, limit: 6 },
  includedUsageUsd: '0.000000',
});

function fakeApi(overrides: Record<string, unknown> = {}) {
  return {
    members: vi.fn(() => of(people)),
    agents: vi.fn(() => of(agents)),
    invitations: vi.fn((): Observable<Invitation[]> => of([])),
    resendInvitation: vi.fn(),
    revokeInvitation: vi.fn(() => of(undefined)),
    entitlements: vi.fn(() => of(entitlements())),
    changeAgentRole: vi.fn(() => of({ ...agents[0], role: 'viewer' })),
    removeAgent: vi.fn(() => of(undefined)),
    invite: vi.fn(),
    ...overrides,
  };
}

async function render(
  role: WorkspaceRole = 'owner',
  api = fakeApi(),
  kind: Workspace['kind'] = 'team',
  billing = false
) {
  TestBed.configureTestingModule({
    imports: [MembersPage],
    providers: [
      provideRouter([]),
      provideTestAppConfig({ billing }),
      CurrentWorkspace,
      { provide: AccountsApi, useValue: api },
      { provide: WorkspaceStore, useValue: { refresh: vi.fn() } },
    ],
  });
  TestBed.inject(CurrentWorkspace).set(workspace(role, kind));
  const fixture = TestBed.createComponent(MembersPage);
  fixture.detectChanges();
  await fixture.whenStable();
  fixture.detectChanges();
  const el = fixture.nativeElement as HTMLElement;
  const rows = () => [...el.querySelectorAll<HTMLElement>('[data-agent]')];
  const settle = async () => {
    fixture.detectChanges();
    await new Promise((resolve) => setTimeout(resolve));
    fixture.detectChanges();
  };
  /** Fills in the invitation form and sends it. */
  const invite = async (email: string, role: WorkspaceRole = 'member') => {
    const field = el.querySelector<HTMLInputElement>('#invite-email')!;
    field.value = email;
    field.dispatchEvent(new Event('input'));
    const select = el.querySelector<HTMLSelectElement>('#invite-role')!;
    select.value = role;
    select.dispatchEvent(new Event('change'));
    await settle();
    el.querySelector<HTMLButtonElement>('form button[type=submit]')!.click();
    await settle();
  };
  return { fixture, el, api, rows, settle, invite };
}

describe('MembersPage agents', () => {
  it('lists the agents after the people, unlike people, with their product, role and who added them', async () => {
    const { el, rows } = await render();

    expect(el.querySelectorAll('[data-member]').length).toBe(2);
    expect(rows().map((r) => r.getAttribute('data-agent'))).toEqual(['agt_scout', 'agt_lookout']);
    expect(el.querySelector('#members-title')?.textContent).toContain('4');
    const [scout, lookout] = rows();
    expect(scout.querySelector('.agent-avatar')).not.toBeNull();
    expect(scout.querySelector('.avatar')).toBeNull();
    expect(scout.textContent).toContain('Agent');
    expect(scout.textContent).toContain('Caxadia · added by Alice Owner on');
    expect(scout.textContent).not.toContain('No seat');
    expect(lookout.textContent).toContain('added by a former member on');
    expect(lookout.textContent).toContain('No seat');
  });

  it('names the creator by email when they have no name', async () => {
    const api = fakeApi({
      agents: vi.fn(() => of([agent('agt_x', 'X', 'viewer', '', 'carol@example.com')])),
    });
    const { rows } = await render('owner', api);

    expect(rows()[0].textContent).toContain('added by carol@example.com on');
  });

  it('counts the seats agents hold, and the members limit when there is one', async () => {
    const { el } = await render();
    expect(el.querySelector('[data-testid=seats]')?.textContent?.trim()).toBe(
      '3 of 6 seats in use (1 agent)'
    );

    TestBed.resetTestingModule();
    const limited = await render(
      'viewer',
      fakeApi({ entitlements: vi.fn(() => of(entitlements(10))) })
    );
    expect(limited.el.querySelector('[data-testid=seats]')?.textContent?.trim()).toBe(
      '4 of 10 members (2 agents) · 3 of 6 seats in use (1 agent)'
    );
  });

  it('gives Owners and Admins a Member or Viewer choice and Remove, and Members and Viewers only the role', async () => {
    for (const role of ['owner', 'admin'] as const) {
      TestBed.resetTestingModule();
      const { rows } = await render(role);
      const select = rows()[0].querySelector('select') as HTMLSelectElement;
      expect([...select.options].map((o) => o.textContent?.trim())).toEqual(['Member', 'Viewer']);
      expect(select.getAttribute('aria-label')).toBe('Role of Scout');
      expect(rows()[0].querySelector('button[aria-label="Remove Scout"]')).not.toBeNull();
    }
    for (const role of ['member', 'viewer'] as const) {
      TestBed.resetTestingModule();
      const { rows } = await render(role);
      expect(rows()[0].querySelector('select')).toBeNull();
      expect(rows()[0].querySelector('button')).toBeNull();
      expect([...rows()[0].querySelectorAll('.badge')].map((b) => b.textContent?.trim())).toEqual([
        'Agent',
        'Member',
      ]);
    }
  });

  it("changes an agent's role, and puts the select back when that's refused", async () => {
    const api = fakeApi();
    const { rows, settle } = await render('owner', api);
    const toast = vi.spyOn(TestBed.inject(ToastService), 'success');

    const select = rows()[0].querySelector('select') as HTMLSelectElement;
    select.value = 'viewer';
    select.dispatchEvent(new Event('change'));
    await settle();
    expect(api.changeAgentRole).toHaveBeenCalledWith('ws_1', 'agt_scout', 'viewer');
    expect(toast).toHaveBeenCalledWith('Scout is now Viewer.');
    expect(api.agents).toHaveBeenCalledTimes(2);

    api.changeAgentRole.mockReturnValue(
      throwError(
        () =>
          new HttpErrorResponse({
            status: 409,
            error: { code: 'seat-limit', detail: 'All 6 seats are taken.' },
          })
      )
    );
    const raise = rows()[1].querySelector('select') as HTMLSelectElement;
    raise.value = 'member';
    raise.dispatchEvent(new Event('change'));
    await settle();
    expect(api.changeAgentRole).toHaveBeenLastCalledWith('ws_1', 'agt_lookout', 'member');
    expect((rows()[1].querySelector('select') as HTMLSelectElement).value).toBe('viewer');
  });

  it('removes an agent after confirming, saying its product stops its access within minutes', async () => {
    const api = fakeApi();
    const { el, rows, settle } = await render('admin', api);

    (rows()[0].querySelector('button[aria-label="Remove Scout"]') as HTMLButtonElement).click();
    await settle();
    const dialog = el.querySelector('[role=alertdialog]') as HTMLElement;
    expect(dialog.querySelector('[id^="confirm-title-"]')?.textContent).toContain('Remove Scout?');
    const message = dialog.querySelector('[id^="confirm-message-"]')?.textContent ?? '';
    expect(message).toContain('Scout leaves Acme (acme) and frees its seat.');
    expect(message).toContain("Caxadia stops the agent's access within a few minutes");
    expect(message).toContain('What it published stays.');
    expect(message).not.toMatch(/immediately|at once/i);

    api.agents.mockReturnValue(of([agents[1]]));
    (dialog.querySelector('[data-testid=confirm]') as HTMLButtonElement).click();
    await settle();
    expect(api.removeAgent).toHaveBeenCalledWith('ws_1', 'agt_scout');
    expect(el.querySelector('[role=alertdialog]')).toBeNull();
    expect(rows().map((r) => r.getAttribute('data-agent'))).toEqual(['agt_lookout']);
    expect(document.activeElement?.id).toBe('members-title');
  });

  it('cancelling keeps the agent', async () => {
    const api = fakeApi();
    const { el, rows, settle } = await render('owner', api);

    (rows()[1].querySelector('button[aria-label="Remove Lookout"]') as HTMLButtonElement).click();
    await settle();
    expect(el.querySelector('[id^="confirm-message-"]')?.textContent).toContain(
      'Lookout leaves Acme (acme). Caxadia'
    );
    (el.querySelector('[role=alertdialog] button[autofocus]') as HTMLButtonElement).click();
    await settle();
    expect(el.querySelector('[role=alertdialog]')).toBeNull();
    expect(api.removeAgent).not.toHaveBeenCalled();
  });

  it('says agents are added from their product when a team has none, and nothing about agents for Personal', async () => {
    const { el } = await render('owner', fakeApi({ agents: vi.fn(() => of([])) }));
    expect(el.querySelector('[data-testid=agents-note]')?.textContent).toContain(
      'No agents yet. Set them up in the app they use.'
    );
    expect(el.textContent).not.toMatch(/add (an )?agent/i);

    TestBed.resetTestingModule();
    const api = fakeApi();
    const personal = await render('owner', api, 'personal');
    expect(api.agents).not.toHaveBeenCalled();
    expect(personal.el.querySelector('[data-testid=agents-note]')).toBeNull();
    expect(personal.el.querySelector('[data-testid=seats]')).toBeNull();
  });

  it('when an invitation is refused at a limit, says how much of it agents take', async () => {
    const refusal = (code: string) =>
      throwError(
        () => new HttpErrorResponse({ status: 409, error: { code, detail: `Refused: ${code}.` } })
      );
    const api = fakeApi({ invite: vi.fn(() => refusal('seat-limit')) });
    const { el, invite } = await render('owner', api);

    await invite('dave@example.com');
    expect(el.querySelector('[role=alert]')?.textContent).toContain('Refused: seat-limit.');
    expect(el.querySelector('[data-testid=limit-note]')?.textContent).toContain(
      'a Member agent holds one of these seats. Making it a Viewer frees the seat.'
    );

    api.invite.mockReturnValue(refusal('member-limit'));
    await invite('dave@example.com');
    expect(el.querySelector('[data-testid=limit-note]')?.textContent).toContain(
      'Agents count toward the members limit too, and this team has 2.'
    );
  });
});

const invitation = (
  id: string,
  email: string,
  status: Invitation['status'],
  lastSentAt: string | null = null
): Invitation => ({
  id,
  email,
  role: 'member',
  status,
  invitedBy: 'Alice Owner',
  createdAt: '2026-11-20T10:00:00Z',
  expiresAt: '2026-11-27T10:00:00Z',
  lastSentAt,
});

describe('MembersPage invitations', () => {
  it('shows the full invitation address, cancels with Escape and revokes only the confirmed invitation', async () => {
    const first = invitation('a', 'jessica.mangrove@example.org', 'pending');
    const second = invitation('b', 'jessica.mangrove@example.net', 'pending');
    const api = fakeApi();
    api.invitations.mockReturnValueOnce(of([first, second]));
    const { el, settle } = await render('owner', api);
    const revoke = el.querySelector<HTMLButtonElement>(
      `[aria-label="Revoke the invitation for ${second.email}"]`
    )!;
    revoke.focus();
    revoke.click();
    await settle();
    const dialog = () => el.querySelector<HTMLElement>('[role=alertdialog]');
    expect(dialog()?.textContent).toContain(second.email);
    expect(dialog()?.textContent).not.toContain(first.email);
    expect(document.activeElement?.textContent?.trim()).toBe('Cancel');
    document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape' }));
    await settle();
    expect(dialog()).toBeNull();
    expect(document.activeElement).toBe(revoke);
    expect(api.revokeInvitation).not.toHaveBeenCalled();

    revoke.click();
    await settle();
    dialog()!.querySelector<HTMLButtonElement>('[data-testid=confirm]')!.click();
    await settle();
    expect(api.revokeInvitation).toHaveBeenCalledExactlyOnceWith('ws_1', second.id);
    expect(document.activeElement?.id).toBe('invitations-title');
  });

  it('lists pending invitations with Resend and Revoke, and expired ones that can be sent again', async () => {
    const api = fakeApi({
      invitations: vi.fn(() =>
        of([
          invitation('inv_carol', 'carol@example.com', 'pending', '2026-11-21T10:00:00Z'),
          invitation('inv_dan', 'dan@example.com', 'expired'),
          invitation('inv_carol_old', 'carol@example.com', 'expired'),
          invitation('inv_bob', 'BOB@example.com', 'expired'),
          invitation('inv_eve', 'eve@example.com', 'revoked'),
        ])
      ),
    });
    const { el } = await render('owner', api);

    expect(api.invitations).toHaveBeenCalledWith('ws_1', true);
    const list = el.querySelector('[data-testid=invitations]')!;
    const rows = [...list.querySelectorAll('li')];
    expect(rows.map((r) => r.querySelector('p')?.textContent?.trim())).toEqual([
      'carol@example.com',
      'dan@example.com',
    ]);
    expect(rows[0].textContent).toContain('sent again');
    expect([...rows[0].querySelectorAll('button')].map((b) => b.textContent?.trim())).toEqual([
      'Resend',
      'Revoke',
    ]);
    expect(rows[1].getAttribute('data-status')).toBe('expired');
    expect(rows[1].querySelector('button')?.textContent?.trim()).toBe('Send again');
    expect(el.querySelector('#invitations-title')?.textContent).toContain('1');
  });

  it('resends an invitation and shows its new link when the email could not be sent', async () => {
    const pending = invitation('inv_carol', 'carol@example.com', 'pending');
    const api = fakeApi({
      invitations: vi.fn(() => of([pending])),
      resendInvitation: vi.fn(() =>
        of({
          invitation: {
            ...pending,
            lastSentAt: '2026-11-22T10:00:00Z',
            expiresAt: '2026-11-24T10:00:00Z',
          },
          acceptUrl: 'https://account.example/invitations/accept?token=new',
          emailSent: false,
        })
      ),
    });
    const { el, settle } = await render('owner', api);

    el.querySelector<HTMLButtonElement>('[aria-label^="Resend the invitation"]')!.click();
    await settle();

    expect(api.resendInvitation).toHaveBeenCalledWith('ws_1', 'inv_carol');
    expect(el.querySelector('[data-testid=invitation-link]')?.textContent).toContain('token=new');
    expect(el.querySelector('[data-testid=invitation-link]')?.textContent).toContain(
      formatDate('2026-11-24T10:00:00Z')
    );
    expect(el.textContent).not.toContain('7 days');
    expect(api.invitations).toHaveBeenCalledTimes(2);
  });
});

describe('MembersPage last active', () => {
  it('shows when each person was last active, when the API gives it', async () => {
    const recent = new Date(Date.now() - 3 * 86_400_000).toISOString();
    const api = fakeApi({
      members: vi.fn(() =>
        of([
          { ...people[0], lastActiveAt: recent },
          { ...people[1], lastActiveAt: null },
        ])
      ),
    });
    const { el } = await render('owner', api);

    const labels = [...el.querySelectorAll('[data-testid=last-active]')].map((e) =>
      e.textContent?.trim()
    );
    expect(labels).toEqual(['· active 3 days ago']);
  });

  it('words the time since', () => {
    const now = Date.parse('2026-12-10T12:00:00Z');
    expect(activeLabel('2026-12-10T08:00:00Z', now)).toBe('active today');
    expect(activeLabel('2026-12-09T08:00:00Z', now)).toBe('active yesterday');
    expect(activeLabel('2026-12-01T12:00:00Z', now)).toBe('active 9 days ago');
    expect(activeLabel('2026-10-01T12:00:00Z', now)).toMatch(/^last active /);
  });
});

describe('MembersPage paid seat offers', () => {
  const seatPrice: PlanChangePreview = {
    when: 'now',
    target: null,
    amountDueNow: '10.00',
    proration: null,
    nextInvoice: null,
    currency: 'usd',
    effectiveAt: null,
    previewRevision: 'invite-quote',
  };
  const refusal = () =>
    throwError(() => new HttpErrorResponse({ status: 409, error: { code: 'seat-limit' } }));
  const paid = {
    permissions: { canAddSeats: true },
    subscription: {
      entitled: true,
      plan: { tier: 'team', products: ['chaox'], interval: 'monthly', seats: 2 },
    },
  };

  async function refused(role: WorkspaceRole = 'member', billing: unknown = paid) {
    const api = fakeApi({
      invite: vi.fn(refusal),
      billing: vi.fn(() => of(billing)),
      changePlan: vi.fn(() => of({})),
      previewPlanChange: vi.fn(() => of(seatPrice)),
    });
    const page = await render('owner', api, 'team', true);
    await page.invite('ada@example.com', role);
    const press = async (words: string) => {
      [...page.el.querySelectorAll('button')]
        .find((button) => button.textContent?.trim() === words)!
        .click();
      await page.settle();
    };
    return { ...page, press, offer: () => page.el.querySelector('[data-testid=add-seat]') };
  }

  it('adds the seat at the price shown and sends the invitation', async () => {
    const { el, api, press, offer } = await refused();
    expect(offer()?.textContent).toContain('Add one to invite ada@example.com.');
    await press('Add a seat');
    expect(el.querySelector('[data-testid=due-now]')?.textContent).toBe('$10.00');

    api.invite.mockReturnValue(
      of({
        invitation: invitation('inv_ada', 'ada@example.com', 'pending'),
        acceptUrl: 'https://account.example/invitations/accept?token=ada',
        emailSent: true,
      })
    );
    await press('Confirm');
    expect(api['changePlan' as keyof typeof api]).toHaveBeenCalledExactlyOnceWith(
      'ws_1',
      { products: ['chaox'], seats: 3, interval: 'monthly' },
      'invite-quote'
    );
    expect(api.invite).toHaveBeenCalledTimes(2);
    expect(api.invite).toHaveBeenLastCalledWith('ws_1', 'ada@example.com', 'member');
    expect(el.querySelector('[role=dialog]')).toBeNull();
    expect(el.querySelector('[data-testid=invitation-link]')?.textContent).toContain(
      'Invitation sent to ada@example.com.'
    );
    expect(el.querySelector<HTMLInputElement>('#invite-email')!.value).toBe('');
  });

  it('is withdrawn when the invitation changes, and never made for a Viewer', async () => {
    const { el, offer, settle } = await refused();
    const role = el.querySelector<HTMLSelectElement>('#invite-role')!;
    role.value = 'viewer';
    role.dispatchEvent(new Event('change'));
    await settle();
    expect(offer()).toBeNull();
    expect(el.querySelector('#invite-error')).toBeNull();

    TestBed.resetTestingModule();
    const viewer = await refused('viewer');
    expect(viewer.el.querySelector('#invite-error')).not.toBeNull();
    expect(viewer.offer()).toBeNull();
  });

  it('sends a team on Free to its plans', async () => {
    const { el, offer } = await refused('member', { ...paid, subscription: null });
    expect(offer()).toBeNull();
    expect(el.textContent).toContain('This team is on Free.');
  });
});

it('asks for a new sign-in when making someone an Owner needs one', async () => {
  const refused = () =>
    throwError(
      () => new HttpErrorResponse({ status: 403, error: { code: 'sign-in-needed', detail: 'No.' } })
    );
  const changeRole = vi.fn(refused);
  const api = fakeApi({ changeRole, invite: vi.fn(refused) });
  const { el, settle, invite } = await render('owner', api);
  const question = () => el.querySelector<HTMLElement>('[role=alertdialog]');
  const select = el.querySelector<HTMLSelectElement>('select[aria-label*="Bob"]')!;
  select.value = 'owner';
  select.dispatchEvent(new Event('change'));
  await settle();
  expect(changeRole).toHaveBeenCalledWith('ws_1', 'acc_bob', 'owner');
  expect(question()?.textContent).toContain('Sign in again first');
  question()!.querySelector<HTMLButtonElement>('.btn-secondary, .btn-ghost')!.click();
  await settle();
  expect(question()).toBeNull();
  await invite('eve@example.com', 'owner');
  expect(question()?.textContent).toContain('Sign in again first');
});

it('offers a retry when the members query fails instead of reporting an empty team', async () => {
  const api = fakeApi();
  api.members.mockReturnValueOnce(throwError(() => new Error('offline')));
  const { el, settle } = await render('owner', api);
  expect(el.querySelector('[data-member]')).toBeNull();
  el.querySelector<HTMLButtonElement>('app-load-error button')!.click();
  await settle();
  expect(el.querySelectorAll('[data-member]').length).toBe(people.length);
});

it('shows pending Owner invitations to Admins without actions', async () => {
  const invite = { ...invitation('inv_owner', 'boss@example.com', 'pending'), role: 'owner' };
  const { el } = await render('admin', fakeApi({ invitations: () => of([invite]) }));
  expect(el.querySelector('[data-testid=invitations]')?.textContent).toContain('boss@example.com');
  expect(el.querySelector('[data-testid=invitations] button')).toBeNull();
});
