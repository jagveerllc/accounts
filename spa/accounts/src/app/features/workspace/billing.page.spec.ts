import { HttpErrorResponse } from '@angular/common/http';
import { TestBed } from '@angular/core/testing';
import { of, throwError } from 'rxjs';
import { formatDate } from '@jagveerllc/platform/i18n';
import { Billing, Subscription, WorkspaceRole } from '@/core/services/api.types';
import { BillingPage } from './billing.page';
import {
  PERIOD_END,
  active,
  billing,
  cancelling,
  deleted,
  lapsed,
  plan,
  refusal,
  renderPage,
} from './billing.testing';

const render = (state: Billing, role?: WorkspaceRole, query?: Record<string, string>) =>
  renderPage(BillingPage, state, role, query);

describe('BillingPage, the next payment', () => {
  const invoice = {
    exists: true,
    amountDue: '60.00',
    currency: 'usd',
    nextPaymentAt: '2026-12-02T00:00:00Z',
    lines: [],
  };

  it('says how much is charged when and for what, and leads to the plans', async () => {
    const { api, fixture, settle, text } = await render(active);
    expect(text('next-payment')).toBe(
      `Team · Chaox · Monthly renews on ${formatDate(PERIOD_END)}.`
    );
    expect(text('see-plans')).toBe('Change the plan');
    api.upcomingInvoice.mockReturnValue(of(invoice) as never);
    fixture.componentInstance.upcoming.reload();
    await settle();
    expect(text('next-invoice')).toBe('$60.00');
    expect(text('next-payment')).toBe(
      `On ${formatDate(invoice.nextPaymentAt)}, for Team · Chaox · Monthly.`
    );
  });

  it('names the plan that the workspace changes to at the renewal', async () => {
    const pending = { ...plan, label: 'Team · All Apps · Monthly' };
    const { text } = await render(
      billing({ ...active.subscription!, pending, pendingEffectiveAt: PERIOD_END })
    );
    expect(text('next-payment')).toContain('Team · All Apps · Monthly renews on');
  });

  it('shows no amount beside an unpaid invoice, whose amount is another one', async () => {
    const unpaid = { ...active.subscription!, status: 'past_due' as const, pastDue: true };
    const { api, fixture, settle, testId, text } = await render(billing(unpaid));
    api.upcomingInvoice.mockReturnValue(of(invoice) as never);
    fixture.componentInstance.upcoming.reload();
    await settle();
    expect(testId('next-invoice')).toBeNull();
    expect(text('next-payment')).toBe('Team · Chaox · Monthly: an invoice is unpaid.');
  });

  it('has nothing of the plans on it, on Free either', async () => {
    for (const [state, link] of [
      [active, 'Change the plan'],
      [billing(null), 'Compare plans'],
      [billing(null, 'member'), 'See the plan'],
      [billing(cancelling), 'See the plan'],
    ] as const) {
      TestBed.resetTestingModule();
      const { testId, text } = await render(state);
      expect(text('see-plans')).toBe(link);
      expect(testId('pricing-table')).toBeNull();
      expect(testId('plan-label')).toBeNull();
    }
  });
});

describe('BillingPage, a cancelled plan', () => {
  it('before the period end says when it ends, and Owners can resume it', async () => {
    const { api, testId, text } = await render(billing(cancelling));
    expect(text('next-payment')).toBe(
      `Team · Chaox · Monthly ends on ${formatDate(PERIOD_END)}. Nothing is charged for it after that.`
    );
    expect(text('cancelling')).toContain(`It ends on ${formatDate(PERIOD_END)};`);
    expect(testId('cancel-subscription')).toBeNull();
    testId('resume')!.click();
    expect(api.resumeSubscription).toHaveBeenCalledWith('ws_1');
  });

  it('can’t be resumed once it has ended, nor by a Member', async () => {
    for (const state of [
      billing(lapsed),
      billing(deleted),
      billing(lapsed, 'member'),
      billing(cancelling, 'member'),
    ]) {
      TestBed.resetTestingModule();
      const { testId } = await render(state);
      expect(testId('resume')).toBeNull();
      expect(testId('cancel-subscription')).toBeNull();
    }
  });

  it('identifies the team by slug before cancellation, and says why it was refused', async () => {
    const { el, api, press, settle } = await render(active);
    api.cancelSubscription.mockReturnValueOnce(refusal('billing-busy'));
    await press('Cancel at the period end');
    const dialog = () => el.querySelector('[role=alertdialog]');
    expect(dialog()?.textContent).toContain('Acme (acme)');

    const confirm = () =>
      [...dialog()!.querySelectorAll('button')].find((b) =>
        b.textContent?.includes('Cancel at the period end')
      )!;
    confirm().click();
    await settle();
    expect(dialog()?.textContent).toContain('Refused: billing-busy.');
    await press('Keep the plan');
    expect(api.cancelSubscription).toHaveBeenCalledWith('ws_1');
    expect(dialog()).toBeNull();
  });

  it('before the period end shows on-demand usage; after it, says nothing of it, even if it was on', async () => {
    const withOnDemand = (subscription: Subscription): Billing => {
      const state = billing(subscription);
      return {
        ...state,
        onDemand: { ...state.onDemand, enabled: true, spendLimitUsd: '50.000000' },
      };
    };
    const running = await render(withOnDemand(cancelling));
    expect(running.testId('on-demand')).not.toBeNull();

    for (const subscription of [lapsed, deleted]) {
      TestBed.resetTestingModule();
      const { el, testId } = await render(withOnDemand(subscription));
      expect(testId('on-demand')).toBeNull();
      expect(el.textContent).not.toContain('Spend limit');
    }
  });

  it('after the period end, drops the past-due notice: paying no longer brings the plan back', async () => {
    const { testId, text } = await render(
      billing({ ...lapsed, pastDue: true, graceEndsAt: '2026-11-20T00:00:00Z' })
    );

    expect(testId('past-due')).toBeNull();
    expect(text('next-payment')).toBe('Nothing to pay. This workspace is on Free.');
  });
});

describe('BillingPage on-demand usage', () => {
  async function edit(el: HTMLElement, settle: () => Promise<void>, limit: string) {
    const toggle = el.querySelector<HTMLInputElement>('#on-demand')!;
    if (!toggle.checked) toggle.click();
    await settle();
    const input = el.querySelector<HTMLInputElement>('#spend-limit')!;
    input.value = limit;
    input.dispatchEvent(new Event('input'));
    await settle();
  }

  it('says whether the limit is for a month or a year', async () => {
    const label = (el: HTMLElement) => el.querySelector('label[for="spend-limit"]')?.textContent;
    expect(label((await render(active)).el)).toBe('Spend limit per month (USD)');
    TestBed.resetTestingModule();
    const yearly = { ...cancelling, plan: { ...plan, interval: 'yearly' as const } };
    expect(label((await render(billing(yearly))).el)).toBe('Spend limit per year (USD)');
  });

  it('needs a limit above $0', async () => {
    const { el, api, settle, press } = await render(active);
    await edit(el, settle, '0');
    expect(el.textContent).toContain('Enter a limit from $1 to $100,000.');
    await press('Save');
    expect(api.setOnDemand).not.toHaveBeenCalled();
    await edit(el, settle, '25');
    await press('Save');
    expect(api.setOnDemand).toHaveBeenCalledExactlyOnceWith('ws_1', true, 25);
  });

  it('keeps the edits, and says why, when they are refused', async () => {
    const { el, api, settle, press, testId } = await render(active);
    api.setOnDemand.mockReturnValue(
      throwError(() => new HttpErrorResponse({ status: 409, error: { detail: 'Pay first.' } }))
    );
    await edit(el, settle, '25');
    await press('Save');
    expect(testId('on-demand')?.textContent).toContain('Pay first.');
    expect(el.querySelector<HTMLInputElement>('#spend-limit')!.value).toBe('25');
  });
});

describe('BillingPage invoices', () => {
  it('lists invoices with their status and links for Owners and Admins', async () => {
    const { el, api } = await render(billing(cancelling));
    expect(api.invoices).toHaveBeenCalledWith('ws_1');
    const rows = [...el.querySelectorAll<HTMLElement>('[data-invoice]')];
    expect(rows.map((r) => r.querySelector('.mono')?.textContent?.trim())).toEqual([
      'INV-0002',
      'INV-0001',
    ]);
    expect(rows[0].textContent).toContain('Due');
    expect(rows[0].querySelector('a')?.textContent?.trim()).toBe('Pay invoice INV-0002');
    expect([...rows[1].querySelectorAll('a')].map((a) => a.getAttribute('href'))).toEqual([
      'https://invoice.stripe.com/i/1',
      'https://pay.stripe.com/1.pdf',
    ]);
    expect(rows[1].querySelector('a')?.getAttribute('rel')).toBe('noopener noreferrer');
  });

  it('says who invoices and receipts go to, and where Owners change it', async () => {
    const owner = await render(billing(cancelling));
    expect(
      owner.el
        .querySelector('[data-testid="billing-email"]')
        ?.textContent?.replace(/\s+/g, ' ')
        .trim()
    ).toBe('Invoices and receipts go to billing@acme.test, for Acme Labs.');
    expect(owner.el.textContent).toContain(
      'Change the billing name and email under Manage payments.'
    );
    expect(owner.el.querySelector('[data-testid="portal"]')).not.toBeNull();

    TestBed.resetTestingModule();
    const admin = await render(billing(cancelling, 'admin'), 'admin');
    expect(admin.el.querySelector('[data-testid="billing-email"]')).not.toBeNull();
    expect(admin.el.querySelector('[data-testid="portal"]')).toBeNull();
    expect(admin.el.textContent).not.toContain('Change the billing name');
  });

  it.each([deleted, lapsed, { ...cancelling, status: 'unpaid', entitled: false }])(
    'keeps Admin invoice links even when paid access ends',
    async (subscription) => {
      const { el, api } = await render(billing(subscription as Subscription, 'admin'), 'admin');
      expect(api.invoices).toHaveBeenCalledWith('ws_1');
      expect(el.querySelectorAll('[data-invoice]')).toHaveLength(2);
      expect(el.querySelector('[data-testid="portal"]')).toBeNull();
    }
  );

  it('is not asked for by Members', async () => {
    const { api } = await render(billing(cancelling, 'member'), 'member');
    expect(api.invoices).not.toHaveBeenCalled();
  });
});

describe('BillingPage after a payment', () => {
  beforeEach(() => void vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout'] }));
  afterEach(() => void vi.useRealTimers());

  it('waits for the credit, then reads the invoices again, without losing form edits', async () => {
    const { fixture, el, api, text } = await render(active, 'owner', { credit: 'success' });
    const limit = el.querySelector<HTMLInputElement>('#spend-limit')!;
    limit.value = '9';
    limit.dispatchEvent(new Event('input'));
    api.billing.mockReturnValue(of({ ...active, creditUsd: '15.00' }));
    await vi.advanceTimersByTimeAsync(2000);
    fixture.detectChanges();
    expect(text('credit')).toBe('$15.00');
    expect(limit.value).toBe('9');
    expect(api.invoices).toHaveBeenCalledTimes(2);
    await vi.advanceTimersByTimeAsync(20_000);
    expect(api.billing).toHaveBeenCalledTimes(2);
  });
});

it('goes to Stripe for payment methods, and says so when Stripe can’t be reached', async () => {
  const { el, api, testId, settle } = await render(
    billing({ ...cancelling, status: 'past_due', pastDue: true, graceEndsAt: PERIOD_END })
  );
  api.portal.mockReturnValueOnce(
    throwError(() => new HttpErrorResponse({ status: 409, error: { detail: 'Try later.' } }))
  );
  testId('past-due')!.querySelector('button')!.click();
  await settle();
  expect(testId('past-due')?.textContent).toContain('Try later.');

  testId('portal')!.click();
  await settle();
  expect(api.portal).toHaveBeenLastCalledWith('ws_1');
  expect(location.hash).toBe('#stripe');
  expect(testId('portal')).toHaveProperty('disabled', true);
  window.dispatchEvent(new PageTransitionEvent('pageshow', { persisted: true }));
  await settle();
  expect(testId('portal')).toHaveProperty('disabled', false);
  history.replaceState(null, '', location.pathname);
  expect(el.querySelector('app-next-payment-section [role=alert]')).toBeNull();
});

it('shows what could not be loaded, and loads it again', async () => {
  const broken = throwError(() => new HttpErrorResponse({ status: 429 }));
  const { el, fixture, api, settle, press } = await render(billing(cancelling));
  api.invoices.mockReturnValue(broken as never);
  fixture.componentInstance.invoices.reload();
  await settle();
  expect(el.textContent).toContain('We couldn’t load the invoices.');
  expect(el.querySelector('[data-testid=next-payment]')).not.toBeNull();

  api.billing.mockReturnValueOnce(broken as never);
  fixture.componentInstance.billing.reload();
  await settle();
  expect(el.textContent).toContain('We couldn’t load this workspace’s billing.');
  await press('Try again');
  expect(el.querySelector('[data-testid=next-payment]')).not.toBeNull();
});
