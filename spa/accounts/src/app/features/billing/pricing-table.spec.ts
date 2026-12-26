import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { testPrice, testPricing } from '@/core/services/pricing.testing';
import { PricingTableComponent } from './pricing-table';

const price = (product: string, tier: 'pro' | 'team', amount: string, available = true) =>
  testPrice({ product, tier, unitAmount: amount, available });

const pricing = testPricing({
  contactUrl: 'https://jagveer.com/contact',
  products: [
    { key: 'arxtic', name: 'Arxtic' },
    { key: 'chaox', name: 'Chaox' },
  ],
  plans: [
    { ...price('arxtic', 'pro', '20.00'), includedUsageUsd: '0.000000' },
    price('arxtic', 'team', '30.00'),
    price('chaox', 'pro', '20.00'),
    price('chaox', 'team', '30.00', false),
    { ...price('all-apps', 'team', '70.00'), profiles: { arxtic: 'team', chaox: 'team' } },
  ],
});

function render(kind: 'personal' | null = null): HTMLElement {
  TestBed.configureTestingModule({
    imports: [PricingTableComponent],
    providers: [provideRouter([])],
  });
  const fixture = TestBed.createComponent(PricingTableComponent);
  fixture.componentRef.setInput('pricing', pricing);
  fixture.componentRef.setInput('kind', kind);
  fixture.componentRef.setInput('workspace', 'ws_1');
  fixture.detectChanges();
  return fixture.nativeElement as HTMLElement;
}

describe('PricingTableComponent', () => {
  it('renders one row per product and All Apps, and one Choose link per available price', () => {
    const el = render();

    expect(el.querySelectorAll('[data-testid=pricing-table]').length).toBe(1);
    expect(
      [...el.querySelectorAll('[data-product]')].map((r) => r.getAttribute('data-product'))
    ).toEqual(['arxtic', 'chaox', 'all-apps']);
    expect(el.querySelectorAll('[data-testid=choose-chaox_pro_monthly]').length).toBe(1);
    expect(el.querySelector('[data-testid=choose-chaox_pro_monthly]')?.textContent?.trim()).toBe(
      'Choose Pro'
    );
    expect(el.querySelector('[data-testid=choose-arxtic_team_monthly]')?.textContent?.trim()).toBe(
      'Choose Team'
    );
    expect(el.querySelector('[data-testid=choose-chaox_team_monthly]')).toBeNull();
    expect(el.querySelector('[data-testid=choose-arxtic_team_monthly]')?.getAttribute('href')).toBe(
      '/checkout?workspace=ws_1&product=arxtic&tier=team&interval=monthly'
    );
    expect(el.textContent).toContain('Contact us');
    expect(el.textContent).toContain('Includes $10.00 of usage per seat');
    expect(el.textContent).not.toContain('Includes $0.00');
  });

  it('shows only Pro, without Enterprise, for a Personal workspace', () => {
    const el = render('personal');

    expect(el.querySelectorAll('[data-product]').length).toBe(2);
    expect(el.querySelector('[data-testid=choose-arxtic_team_monthly]')).toBeNull();
    expect(el.textContent).not.toContain('Enterprise');
  });
});

it('shows custom prices and eligible add-ons while keeping retired and incompatible offers out of checkout', () => {
  const base = {
    ...price('duo', 'team', '30.00'),
    custom: true,
    tier: 'creative',
    lookupKey: 'duo1',
    name: 'Creator Duo',
    workspaceKind: 'team',
    profiles: { chaox: 'builder', arxtic: 'editor' },
  };
  TestBed.configureTestingModule({
    imports: [PricingTableComponent],
    providers: [provideRouter([])],
  });
  const fixture = TestBed.createComponent(PricingTableComponent);
  fixture.componentRef.setInput('pricing', {
    ...pricing,
    plans: [
      base,
      { ...base, retired: true, lookupKey: 'old' },
      { ...base, name: 'Capacity', lookupKey: 'plus', addOn: true, compatibleWith: ['duo1'] },
      { ...base, workspaceKind: 'personal', lookupKey: 'solo' },
    ],
  });
  fixture.componentRef.setInput('kind', 'team');
  fixture.detectChanges();
  const el = fixture.nativeElement as HTMLElement;
  expect(el.querySelectorAll('[data-offer]').length).toBe(2);
  expect(el.querySelector('[data-offer=duo1] a')?.getAttribute('href')).toBe(
    '/checkout?lookupKey=duo1'
  );
  expect(el.querySelector('[data-offer=plus] a')).toBeNull();
  expect(el.textContent).toContain('Add to Creator Duo');
  expect(el.textContent).toContain('Arxtic · editor');
});
