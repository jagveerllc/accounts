import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { of } from 'rxjs';
import { ProductInfo } from '@/core/config/app-config';
import { provideTestAppConfig, testProduct } from '@/core/config/app-config.testing';
import { AccountsApi } from '@/core/services/accounts-api';
import { Entitlements, UsageSummary, Workspace } from '@/core/services/api.types';
import { CurrentWorkspace } from './current-workspace';
import { OverviewPage } from './overview.page';

const personal: Workspace = {
  id: 'ws_1',
  slug: 'ada',
  name: 'Ada',
  kind: 'personal',
  role: 'owner',
  memberCount: 1,
  agentCount: 0,
  createdAt: '2026-11-01T00:00:00Z',
  permissions: {
    canRename: true,
    canManageMembers: false,
    canDelete: false,
    canTransferOwnership: false,
    canLeave: false,
  },
};

const entitlements: Entitlements = {
  workspaceId: 'ws_1',
  usageTier: 'free',
  products: [
    {
      product: 'chaox',
      name: 'Chaox',
      included: true,
      tier: 'free',
      features: [],
      limits: { simulations: 10, max_run_minutes: 10, run_retention_days: null, members: 3 },
    },
    { product: 'arxtic', name: 'Arxtic', included: false, tier: null, features: [], limits: {} },
    { product: 'biostox', name: 'Biostox', included: true, tier: 'free', features: [], limits: {} },
  ],
  members: { count: 1, limit: null },
  seats: { count: 1, limit: null },
  includedUsageUsd: '0.000000',
};

const zero = '0.000000';
const usage = {
  workspaceId: 'ws_1',
  pool: {
    includedUsd: zero,
    includedUsedUsd: zero,
    includedRemainingUsd: zero,
    creditUsd: zero,
    reservedUsd: zero,
    availableUsd: zero,
    onDemandUsd: zero,
    onDemandBilledUsd: zero,
    spendLimitUsd: null,
    unlimited: false,
    membersOwn: false,
  },
} as unknown as UsageSummary;

async function render(products: ProductInfo[], pool: Partial<UsageSummary['pool']> = {}) {
  const api = {
    entitlements: vi.fn(() => of(entitlements)),
    usage: vi.fn(() => of({ ...usage, pool: { ...usage.pool, ...pool } })),
    agents: vi.fn(() => of([])),
  };
  TestBed.configureTestingModule({
    imports: [OverviewPage],
    providers: [
      provideRouter([]),
      provideTestAppConfig({ products }),
      CurrentWorkspace,
      { provide: AccountsApi, useValue: api },
    ],
  });
  TestBed.inject(CurrentWorkspace).set(personal);
  const fixture = TestBed.createComponent(OverviewPage);
  fixture.detectChanges();
  await fixture.whenStable();
  fixture.detectChanges();
  const el = fixture.nativeElement as HTMLElement;
  const row = (product: string) => el.querySelector<HTMLElement>(`[data-product=${product}]`)!;
  const links = (product: string) =>
    [...row(product).querySelectorAll<HTMLAnchorElement>('a')].map((a) => [
      a.textContent!.trim(),
      a.getAttribute('href'),
    ]);
  return { el, row, links };
}

describe('OverviewPage', () => {
  it("links each product's app, when the workspace includes it, and its website, in this environment", async () => {
    const { links } = await render([
      testProduct('chaox', 'Chaox', {
        appUrl: 'https://app.staging.chaox.io/',
        siteUrl: 'https://staging.chaox.io/',
      }),
      testProduct('arxtic', 'Arxtic', {
        appUrl: 'https://app.staging.arxtic.ai/',
        siteUrl: 'https://staging.arxtic.ai/',
      }),
      testProduct('biostox', 'Biostox'),
    ]);

    expect(links('chaox')).toEqual([
      ['Open Chaox', 'https://app.staging.chaox.io/'],
      ['staging.chaox.io', 'https://staging.chaox.io/'],
    ]);
    expect(links('arxtic')).toEqual([['staging.arxtic.ai', 'https://staging.arxtic.ai/']]);
    expect(links('biostox')).toEqual([]);
  });

  it('shows no links when none are configured', async () => {
    const { el } = await render([testProduct('chaox', 'Chaox'), testProduct('arxtic', 'Arxtic')]);

    expect(el.querySelector('[data-product=chaox]')).not.toBeNull();
    expect(el.querySelectorAll('[data-product] a')).toHaveLength(0);
  });

  it('says where usage has no limit, and where it is each member’s own', async () => {
    const usageOf = (el: HTMLElement) =>
      el.querySelector('[aria-labelledby=usage-title]')!.textContent!.replace(/\s+/g, ' ');
    const selfHosted = await render([], { unlimited: true, includedUsedUsd: '3.000000' });
    expect(usageOf(selfHosted.el)).toContain('No limit');
    expect(usageOf(selfHosted.el)).toContain('$3.00 used');
    TestBed.resetTestingModule();
    expect(usageOf((await render([], { membersOwn: true })).el)).toContain('each member’s own');
  });

  it('names the limits a Personal workspace has, not the unlimited ones or its members', async () => {
    const { row } = await render([testProduct('chaox', 'Chaox')]);
    expect([...row('chaox').querySelectorAll('p span')].map((s) => s.textContent)).toEqual([
      'Simulations: 10',
      'Longest run: 10 minutes',
    ]);
  });
});
