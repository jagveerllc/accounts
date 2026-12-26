import { TestBed } from '@angular/core/testing';
import { ActivatedRoute, convertToParamMap, provideRouter } from '@angular/router';
import { of, throwError } from 'rxjs';
import { AccountsApi } from '@/core/services/accounts-api';
import { PricingPage } from './pricing.page';

it('preserves an explicit checkout target when switching plans', () => {
  TestBed.configureTestingModule({
    providers: [
      provideRouter([]),
      { provide: AccountsApi, useValue: { pricing: () => of({ enabled: false }) } },
      {
        provide: ActivatedRoute,
        useValue: { snapshot: { queryParamMap: convertToParamMap({ workspace: 'ws_globex' }) } },
      },
    ],
  });
  expect(TestBed.createComponent(PricingPage).componentInstance.workspace).toBe('ws_globex');
});

it('offers a retry when loading plans fails', () => {
  const pricing = vi
    .fn(() => of({ enabled: false }))
    .mockReturnValueOnce(throwError(() => new Error('offline')));
  TestBed.configureTestingModule({
    imports: [PricingPage],
    providers: [provideRouter([]), { provide: AccountsApi, useValue: { pricing } }],
  });
  const fixture = TestBed.createComponent(PricingPage);
  fixture.detectChanges();
  const el = fixture.nativeElement as HTMLElement;
  el.querySelector<HTMLButtonElement>('[role=alert] button')!.click();
  fixture.detectChanges();
  expect(el.querySelector('[data-testid=billing-off]')).not.toBeNull();
});
