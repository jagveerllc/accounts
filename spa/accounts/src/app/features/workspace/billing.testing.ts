import { expect, vi } from 'vitest';
import { Type } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { ActivatedRoute, convertToParamMap, provideRouter } from '@angular/router';
import { HttpErrorResponse } from '@angular/common/http';
import { of, throwError } from 'rxjs';
import { provideTestAppConfig } from '@/core/config/app-config.testing';
import { AccountsApi } from '@/core/services/accounts-api';
import {
  Billing,
  Plan,
  PlanChangePreview,
  Subscription,
  Workspace,
  WorkspaceRole,
} from '@/core/services/api.types';
import { testPrice, testPricing } from '@/core/services/pricing.testing';
import { CurrentWorkspace } from './current-workspace';

export const PERIOD_END = '2026-12-01T00:00:00Z';

const workspace = (role: WorkspaceRole): Workspace => ({
  id: 'ws_1',
  slug: 'acme',
  name: 'Acme',
  kind: 'team',
  role,
  memberCount: 2,
  agentCount: 0,
  createdAt: '2026-11-01T00:00:00Z',
  permissions: {
    canRename: role === 'owner',
    canManageMembers: role === 'owner',
    canDelete: role === 'owner',
    canTransferOwnership: role === 'owner',
    canLeave: true,
  },
});

export const plan: Plan = {
  label: 'Team · Chaox · Monthly',
  tier: 'team',
  allApps: false,
  products: ['chaox'],
  interval: 'monthly',
  seats: 2,
  items: [],
  includedUsageUsd: '20.000000',
};

/** A Team subscription set to cancel at its period end: running until then. */
export const cancelling: Subscription = {
  status: 'active',
  entitled: true,
  plan,
  currentPeriodStart: '2026-11-01T00:00:00Z',
  currentPeriodEnd: PERIOD_END,
  cancelAtPeriodEnd: true,
  pastDue: false,
  graceEndsAt: null,
  pending: null,
  pendingEffectiveAt: null,
  retained: null,
  retainedUntil: null,
  ended: false,
  endedAt: null,
};

/** Past the period end, before Stripe's deletion event: Stripe's status still says active. */
export const lapsed: Subscription = {
  ...cancelling,
  entitled: false,
  ended: true,
  endedAt: PERIOD_END,
};

/** After Stripe's deletion event. */
export const deleted: Subscription = { ...lapsed, status: 'canceled' };

export const billing = (
  subscription: Subscription | null,
  role: WorkspaceRole = 'owner'
): Billing => {
  const running = !!subscription?.entitled;
  const owner = role === 'owner';
  return {
    workspaceId: 'ws_1',
    kind: 'team',
    enabled: true,
    tier: 'team',
    permissions: {
      canManage: owner,
      canAddSeats: owner || role === 'admin',
      canViewInvoices: owner || role === 'admin',
      canBuyCredit: running && (owner || role === 'admin'),
      canSetSpendLimit: running && (owner || role === 'admin'),
    },
    subscription,
    onDemand: {
      available: running,
      enabled: false,
      spendLimitUsd: '0.000000',
      billedUsd: '0.000000',
    },
    creditUsd: '0.000000',
    includedUsageUsd: running ? '20.000000' : '0.000000',
    billableMembers: 2,
    hasCustomer: true,
    contactUrl: null,
    duplicateSubscription: null,
  };
};

export const pricing = testPricing({
  products: [
    { key: 'chaox', name: 'Chaox' },
    { key: 'arxtic', name: 'Arxtic' },
  ],
  plans: ['chaox', 'arxtic'].map((product) =>
    testPrice({ product, tier: 'team', unitAmount: '30.00' })
  ),
});

/** A Team subscription that renews. */
export const active = billing({ ...cancelling, cancelAtPeriodEnd: false });

export const refusal = (code: string, status = 409) =>
  throwError(() => new HttpErrorResponse({ status, error: { code, detail: `Refused: ${code}.` } }));

const invoices = [
  {
    id: 'in_2',
    number: 'INV-0002',
    status: 'open',
    total: '30.00',
    amountDue: '30.00',
    amountPaid: '0.00',
    currency: 'usd',
    created: '2026-11-01T00:00:00Z',
    hostedUrl: 'https://invoice.stripe.com/i/2',
    pdfUrl: null,
  },
  {
    id: 'in_1',
    number: 'INV-0001',
    status: 'paid',
    total: '60.00',
    amountDue: '60.00',
    amountPaid: '60.00',
    currency: 'usd',
    created: '2026-10-01T00:00:00Z',
    hostedUrl: 'https://invoice.stripe.com/i/1',
    pdfUrl: 'https://pay.stripe.com/1.pdf',
  },
];

/** The test page itself: jsdom follows only a changed fragment. */
const STRIPE = `${location.origin}${location.pathname}#stripe`;

/** What the pages ask for, answered with this billing. */
function fakeApi(state: Billing) {
  return {
    invoices: vi.fn(() =>
      of({ invoices, customer: { name: 'Acme Labs', email: 'billing@acme.test' } })
    ),
    billing: vi.fn(() => of(state)),
    pricing: vi.fn(() => of(pricing)),
    upcomingInvoice: vi.fn(() =>
      of({ exists: false, amountDue: null, currency: 'usd', nextPaymentAt: null, lines: [] })
    ),
    resumeSubscription: vi.fn(() => of(state)),
    cancelSubscription: vi.fn(() => of(state)),
    setOnDemand: vi.fn(() => of(state)),
    portal: vi.fn(() => of({ url: STRIPE })),
    changePlan: vi.fn(() => of(state)),
    discardPendingChange: vi.fn(() => of(state)),
    previewPlanChange: vi.fn(() =>
      of<PlanChangePreview>({
        when: 'none',
        target: null,
        amountDueNow: null,
        nextInvoice: null,
        currency: 'usd',
        effectiveAt: null,
        proration: null,
        previewRevision: 'quote',
      })
    ),
  };
}

/** Opens the Plans or the Billing page of a Team with this billing. */
export async function renderPage<T>(
  page: Type<T>,
  state: Billing,
  role: WorkspaceRole = 'owner',
  query: Record<string, string> = {}
) {
  const api = fakeApi(state);
  TestBed.configureTestingModule({
    imports: [page],
    providers: [
      provideRouter([]),
      provideTestAppConfig({ billing: true }),
      CurrentWorkspace,
      { provide: AccountsApi, useValue: api },
      {
        provide: ActivatedRoute,
        useValue: { snapshot: { queryParamMap: convertToParamMap(query) } },
      },
    ],
  });
  TestBed.inject(CurrentWorkspace).set(workspace(role));
  const fixture = TestBed.createComponent(page);
  fixture.detectChanges();
  await fixture.whenStable();
  fixture.detectChanges();
  const el = fixture.nativeElement as HTMLElement;
  const testId = (id: string) => el.querySelector<HTMLElement>(`[data-testid=${id}]`);
  const text = (id: string) => testId(id)?.textContent?.replace(/\s+/g, ' ').trim() ?? null;
  const settle = async () => {
    fixture.detectChanges();
    await new Promise((resolve) => setTimeout(resolve));
    fixture.detectChanges();
  };
  /** Presses the button with these words. */
  const press = async (words: string) => {
    const button = [...el.querySelectorAll('button')].find(
      (b) => b.textContent!.replace(/\s+/g, ' ').trim() === words
    );
    expect(button, words).toBeDefined();
    button!.click();
    await settle();
  };
  return { fixture, el, api, testId, text, settle, press };
}
