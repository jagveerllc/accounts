import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { Page } from '@jagveerllc/platform/lists';
import { of, throwError } from 'rxjs';
import { provideTestAppConfig } from '@/core/config/app-config.testing';
import { AccountsApi } from '@/core/services/accounts-api';
import { ActivityEntry, Workspace } from '@/core/services/api.types';
import { CurrentWorkspace } from './current-workspace';
import { ActivityPage, describeActivity } from './activity.page';

const ada = { accountId: 'acc_ada', name: 'Ada', email: 'ada@example.com' };
const bob = { accountId: 'acc_bob', name: '', email: 'bob@example.com' };

function entry(id: number, action: string, extra: Partial<ActivityEntry> = {}): ActivityEntry {
  return {
    id,
    at: '2026-12-10T10:00:00Z',
    action,
    actor: ada,
    actorProduct: null,
    target: null,
    subject: null,
    product: null,
    from: null,
    to: null,
    ...extra,
  };
}

const team = (canManageMembers: boolean): Workspace => ({
  id: 'ws_1',
  slug: 'acme',
  name: 'Acme',
  kind: 'team',
  role: canManageMembers ? 'admin' : 'member',
  memberCount: 2,
  agentCount: 0,
  createdAt: '2026-11-01T00:00:00Z',
  permissions: {
    canRename: canManageMembers,
    canManageMembers,
    canDelete: false,
    canTransferOwnership: false,
    canLeave: true,
  },
});

async function render(canManageMembers: boolean) {
  const pages = [
    {
      items: [
        entry(5, 'member.removed', { target: bob }),
        entry(4, 'workspace.renamed', { from: 'Acme', to: 'Acme Labs' }),
      ],
      nextCursor: '4',
    },
    { items: [entry(1, 'workspace.created', { to: 'Acme' })], nextCursor: null },
  ];
  const api = {
    activity: vi.fn((_: string, cursor?: string) =>
      of<Page<ActivityEntry>>(cursor ? pages[1] : pages[0])
    ),
  };
  TestBed.configureTestingModule({
    imports: [ActivityPage],
    providers: [
      provideRouter([]),
      provideTestAppConfig(),
      CurrentWorkspace,
      { provide: AccountsApi, useValue: api },
    ],
  });
  TestBed.inject(CurrentWorkspace).set(team(canManageMembers));
  const fixture = TestBed.createComponent(ActivityPage);
  const settle = async () => {
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();
  };
  await settle();
  const el = fixture.nativeElement as HTMLElement;
  const more = async () => {
    el.querySelector<HTMLButtonElement>('app-load-more button')!.click();
    await settle();
  };
  return { el, api, more };
}

describe('ActivityPage', () => {
  it('lists the log as sentences and pages back', async () => {
    const { el, api, more } = await render(true);
    const lines = () =>
      [...el.querySelectorAll('[data-action] p')].map((p) => p.textContent?.trim());
    expect(lines()).toEqual([
      'Ada removed bob@example.com',
      'Ada renamed the team from "Acme" to "Acme Labs"',
    ]);

    await more();
    expect(api.activity).toHaveBeenLastCalledWith('ws_1', '4');
    expect(lines()).toHaveLength(3);
    expect(el.textContent).not.toContain('Load older');
  });

  it('keeps the entries shown when older ones can’t be loaded, and tries again', async () => {
    const { el, api, more } = await render(true);
    api.activity.mockReturnValueOnce(throwError(() => new Error('offline')));
    await more();
    expect(el.querySelectorAll('[data-action]')).toHaveLength(2);
    expect(el.querySelector('[role=alert]')).not.toBeNull();
    await more();
    expect(el.querySelectorAll('[data-action]')).toHaveLength(3);
    expect(el.querySelector('[role=alert]')).toBeNull();
  });

  it('is only for Owners and Admins', async () => {
    const { el, api } = await render(false);
    expect(api.activity).not.toHaveBeenCalled();
    expect(el.textContent).toContain("Only a Team's Owners and Admins");
  });

  it('distinguishes people with matching names using the emails visible to team managers', () => {
    const target = { ...bob, name: 'Ada' };
    expect(describeActivity(entry(1, 'member.removed', { target }), [])).toBe(
      'Ada (ada@example.com) removed Ada (bob@example.com)'
    );
  });

  it('names products, agents and roles', () => {
    const products = [{ key: 'caxadia', name: 'Caxadia' }];
    expect(
      describeActivity(
        entry(1, 'agent.added', {
          actorProduct: 'caxadia',
          product: 'caxadia',
          subject: 'Scout',
          to: 'member',
        }),
        products
      )
    ).toBe('Ada (in Caxadia) added the Caxadia agent Scout as Member');
    expect(
      describeActivity(
        entry(1, 'agent.removed', {
          actor: null,
          actorProduct: 'caxadia',
          product: 'caxadia',
          subject: 'Scout',
        }),
        products
      )
    ).toBe('Caxadia removed the Caxadia agent Scout');
    expect(
      describeActivity(
        entry(1, 'member.role_changed', { target: bob, from: 'member', to: 'admin' }),
        products
      )
    ).toBe("Ada changed bob@example.com's role from Member to Admin");
    expect(
      describeActivity(
        entry(1, 'billing.on_demand_changed', { from: 'off', to: 'on, up to $250' }),
        products
      )
    ).toBe('Ada turned on-demand usage on, up to $250');
    expect(describeActivity(entry(1, 'something.new'), products)).toBe('Ada: something.new');
  });

  it('describes joining by email domain and invite link', () => {
    const products: { key: string; name: string }[] = [];
    expect(
      describeActivity(
        entry(1, 'member.joined_by_domain', {
          actor: bob,
          target: bob,
          subject: 'acme.com',
          to: 'member',
        }),
        products
      )
    ).toBe('bob@example.com joined as Member with an email address on acme.com');
    expect(
      describeActivity(
        entry(1, 'member.joined_by_link', { actor: bob, target: bob, to: 'viewer' }),
        products
      )
    ).toBe('bob@example.com joined as Viewer with an invite link');
    expect(describeActivity(entry(1, 'invite_link.created', { to: 'member' }), products)).toBe(
      'Ada created an invite link for Members'
    );
    expect(describeActivity(entry(1, 'invite_link.revoked', { to: 'viewer' }), products)).toBe(
      'Ada revoked an invite link for Viewers'
    );
    expect(
      describeActivity(entry(1, 'email_domain.added', { subject: 'acme.com' }), products)
    ).toBe('Ada let people with an email address on acme.com join');
    expect(
      describeActivity(entry(1, 'email_domain.removed', { subject: 'acme.com' }), products)
    ).toBe('Ada stopped letting people with an email address on acme.com join');
  });
});
