import { HttpHeaders, HttpResponse } from '@angular/common/http';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { Observable, of, Subject, throwError } from 'rxjs';
import { provideTestAppConfig } from '@/core/config/app-config.testing';
import { AccountsApi } from '@/core/services/accounts-api';
import { UsageBreakdown, UsageSummary, Workspace } from '@/core/services/api.types';
import { CurrentWorkspace } from './current-workspace';
import { UsagePage } from './usage.page';

const team: Workspace = {
  id: 'ws_1',
  slug: 'acme',
  name: 'Acme',
  kind: 'team',
  role: 'owner',
  memberCount: 1,
  agentCount: 0,
  createdAt: '2026-11-01T00:00:00Z',
  permissions: {
    canRename: true,
    canManageMembers: true,
    canDelete: true,
    canTransferOwnership: true,
    canLeave: true,
  },
};

const zero = '0.000000';
const summary: UsageSummary = {
  workspaceId: 'ws_1',
  periodStart: '2026-11-01T00:00:00Z',
  periodEnd: '2026-12-01T00:00:00Z',
  scope: 'workspace',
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
  totalUsd: '1.500000',
  byProduct: [
    { product: 'chaox', name: 'Chaox', usd: '1.000000' },
    { product: 'arxtic', name: 'Arxtic', usd: '0.500000' },
  ],
  byMember: [{ accountId: 'acc_1', name: 'Owner', email: 'owner@example.com', usd: '1.500000' }],
  byMeter: [
    {
      product: 'chaox',
      productName: 'Chaox',
      meter: 'chaox.cloud_cpu_seconds',
      unit: 'second',
      description: 'Server run CPU time',
      quantity: 20000,
      records: 3,
      usd: '1.000000',
    },
    {
      product: 'arxtic',
      productName: 'Arxtic',
      meter: 'arxtic.ai_tokens',
      unit: 'token',
      description: null,
      quantity: 1,
      records: 1,
      usd: '0.500000',
    },
  ],
  daily: [
    {
      day: '2026-11-03',
      usd: '1.250000',
      byProduct: [
        { product: 'arxtic', usd: '0.250000' },
        { product: 'chaox', usd: '1.000000' },
      ],
    },
    { day: '2026-11-05', usd: '0.250000', byProduct: [{ product: 'arxtic', usd: '0.250000' }] },
  ],
  recent: [],
  periods: ['2026-11-01T00:00:00Z', '2026-10-01T00:00:00Z'],
};

const october: UsageBreakdown = {
  periodStart: '2026-10-01T00:00:00Z',
  periodEnd: '2026-11-01T00:00:00Z',
  scope: 'workspace',
  totalUsd: '0.200000',
  byProduct: [{ product: 'chaox', name: 'Chaox', usd: '0.200000' }],
  byMember: [{ accountId: 'acc_1', name: 'Owner', email: 'owner@example.com', usd: '0.200000' }],
  byMeter: [],
  daily: [
    { day: '2026-10-20', usd: '0.200000', byProduct: [{ product: 'chaox', usd: '0.200000' }] },
  ],
};

async function render(
  breakdown: Observable<UsageBreakdown> = of(october),
  pool: Partial<UsageSummary['pool']> = {}
) {
  const csv = new HttpResponse({
    body: new Blob(['id\r\n'], { type: 'text/csv' }),
    headers: new HttpHeaders({
      'Content-Disposition':
        "attachment; filename=usage-acme-2026-10-01.csv; filename*=UTF-8''usage-acme-2026-10-01.csv",
    }),
  });
  const api = {
    usage: vi.fn(() => of({ ...summary, pool: { ...summary.pool, ...pool } })),
    exportUsage: vi.fn(() => of(csv)),
    usageBreakdown: vi.fn(() => breakdown),
  };
  TestBed.configureTestingModule({
    imports: [UsagePage],
    providers: [
      provideRouter([]),
      provideTestAppConfig(),
      CurrentWorkspace,
      { provide: AccountsApi, useValue: api },
    ],
  });
  TestBed.inject(CurrentWorkspace).set(team);
  const fixture = TestBed.createComponent(UsagePage);
  const settle = async () => {
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();
  };
  await settle();
  return { fixture, el: fixture.nativeElement as HTMLElement, api, settle };
}

function pick(el: HTMLElement, value: string): void {
  const select = el.querySelector<HTMLSelectElement>('[data-testid=usage-period]')!;
  select.value = value;
  select.dispatchEvent(new Event('change'));
}

describe('UsagePage', () => {
  it('draws this period by day, stacked by product, with a legend and a table', async () => {
    const { el } = await render();
    const chart = el.querySelector('app-column-chart')!;
    expect(Array.from(chart.querySelectorAll('li')).map((li) => li.textContent?.trim())).toEqual([
      'Chaox',
      'Arxtic',
    ]);
    // Nov 3 has two parts, Nov 5 one. Colours follow the catalog (Arxtic first, Chaox second), not the ranking.
    expect(
      Array.from(chart.querySelectorAll('svg path')).map((bar) => bar.getAttribute('style'))
    ).toEqual([
      'fill: var(--color-data-2);',
      'fill: var(--color-data-1);',
      'fill: var(--color-data-1);',
    ]);
    const label = chart.querySelector('[role=group]')?.getAttribute('aria-label');
    expect(label).toContain('Usage per day, UTC, Sun, Nov 1, 2026 to Mon, Nov 30, 2026');
    expect(label).toContain('The most is $1.25, Tue, Nov 3, 2026');

    const rows = Array.from(chart.querySelectorAll('tbody tr')).map((tr) =>
      Array.from(tr.children).map((cell) => cell.textContent?.trim())
    );
    expect(rows).toHaveLength(30);
    expect(rows[2]).toEqual(['Tue, Nov 3, 2026', '$1.25', '$1.00', '$0.25']);
    expect(rows[4]).toEqual(['Thu, Nov 5, 2026', '$0.25', '$0.00', '$0.25']);
    expect(el.querySelector('[data-testid=period-total]')?.textContent).toContain('$1.50');
  });

  it("says that a team on Free uses its members' own included usage", async () => {
    const free = await render(of(october), { membersOwn: true });
    expect(free.el.querySelector('[data-testid=members-own]')?.textContent).toContain(
      'usage of their own Personal workspace'
    );
    TestBed.resetTestingModule();
    const paid = await render();
    expect(paid.el.querySelector('[data-testid=members-own]')).toBeNull();
  });

  it('has no limit to show where nothing is sold', async () => {
    const { el } = await render(of(october), { unlimited: true, includedUsedUsd: '3.000000' });
    expect(el.querySelector('[data-testid=pool-available]')?.textContent).toBe('No limit');
    expect(el.textContent).toContain('used of any amount');
  });

  it('lists usage by meter with units and charges', async () => {
    const { el } = await render();
    const rows = Array.from(el.querySelectorAll('[data-testid=by-meter] tbody tr')).map((tr) =>
      Array.from(tr.querySelectorAll('td')).map((cell) => {
        const lines = Array.from(cell.querySelectorAll('p')).map((p) => p.textContent?.trim());
        return lines.length > 0 ? lines.join(' / ') : cell.textContent?.replace(/\s+/g, ' ').trim();
      })
    );
    expect(rows).toEqual([
      ['Server run CPU time / chaox.cloud_cpu_seconds', 'Chaox', '20,000 seconds', '3', '$1.00'],
      ['arxtic.ai_tokens', 'Arxtic', '1 token', '1', '$0.50'],
    ]);
  });

  it('shows an earlier period, keeping the frame while it loads, and downloads the one picked', async () => {
    const pending = new Subject<UsageBreakdown>();
    const { fixture, el, api, settle } = await render(pending);
    const select = el.querySelector<HTMLSelectElement>('[data-testid=usage-period]')!;
    expect(Array.from(select.options).map((o) => o.textContent?.trim())).toEqual([
      'This period',
      'Period from Oct 1, 2026',
    ]);
    expect(el.querySelector('[data-testid=usage-alerts-note]')).not.toBeNull();

    pick(el, '2026-10-01T00:00:00Z');
    fixture.detectChanges();
    expect(api.usageBreakdown).toHaveBeenCalledWith('ws_1', '2026-10-01T00:00:00Z');
    expect(el.querySelector('[aria-busy=true]')).not.toBeNull();
    expect(el.querySelector('[data-testid=period-total]')?.textContent).toContain('$1.50');

    pending.next(october);
    await settle();
    expect(el.querySelector('[aria-busy=true]')).toBeNull();
    expect(el.querySelector('[data-testid=period-total]')?.textContent).toContain('$0.20');
    expect(el.querySelectorAll('app-column-chart tbody tr')).toHaveLength(31);
    expect(el.querySelector('[aria-labelledby=by-meter]')?.textContent).toContain(
      'No usage in this period.'
    );

    const created = vi.spyOn(URL, 'createObjectURL').mockReturnValue('blob:usage');
    vi.spyOn(URL, 'revokeObjectURL').mockImplementation(() => undefined);
    const click = vi
      .spyOn(HTMLAnchorElement.prototype, 'click')
      .mockImplementation(() => undefined);
    await fixture.componentInstance.download();
    expect(api.exportUsage).toHaveBeenLastCalledWith('ws_1', '2026-10-01T00:00:00Z');
    expect(created).toHaveBeenCalled();
    expect((click.mock.contexts.at(-1) as HTMLAnchorElement).download).toBe(
      'usage-acme-2026-10-01.csv'
    );

    pick(el, '2026-11-01T00:00:00Z');
    fixture.detectChanges();
    expect(el.querySelector('[data-testid=period-total]')?.textContent).toContain('$1.50');
    await fixture.componentInstance.download();
    expect(api.exportUsage).toHaveBeenLastCalledWith('ws_1', undefined);
  });
});

it('says so when an earlier period can’t be loaded, without showing another period’s costs', async () => {
  const { el, api, settle } = await render();
  api.usageBreakdown.mockReturnValueOnce(throwError(() => new Error('offline')));
  pick(el, october.periodStart);
  await settle();
  expect(el.querySelector('[data-testid=period-total]')).toBeNull();
  el.querySelector<HTMLButtonElement>('app-load-error button')!.click();
  await settle();
  expect(el.querySelector('[data-testid=period-total]')?.textContent).toContain('$0.20');
});

it('recovers usage from a failed request when the user retries', async () => {
  const { fixture, el, api, settle } = await render();
  api.usage.mockReturnValueOnce(throwError(() => new Error('offline')));
  fixture.componentInstance.summary.reload();
  await settle();
  expect(el.querySelector('app-column-chart')).toBeNull();
  el.querySelector<HTMLButtonElement>('app-load-error button')!.click();
  await settle();
  expect(el.querySelector('app-column-chart')).not.toBeNull();
});

it('names recent usage by its meter, with the quantity in its unit', async () => {
  const { fixture, el, api, settle } = await render();
  api.usage.mockReturnValue(
    of({
      ...summary,
      recent: [
        {
          id: 'use_1',
          at: '2026-11-05T10:00:00Z',
          product: 'chaox',
          meter: 'chaox.cloud_cpu_seconds',
          quantity: 12000,
          usd: '0.600000',
          memberName: 'Owner',
        },
      ],
    } as UsageSummary)
  );
  fixture.componentInstance.summary.reload();
  await settle();
  const cells = [...el.querySelectorAll('[aria-labelledby=recent] td')].map((cell) =>
    cell.textContent?.replace(/\s+/g, ' ').trim()
  );
  expect(cells.slice(1)).toEqual([
    'Chaox',
    'Server run CPU time',
    '12,000 seconds',
    'Owner',
    '$0.60',
  ]);
});
