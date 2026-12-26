import { HttpErrorResponse } from '@angular/common/http';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { of, throwError } from 'rxjs';
import { provideTestAppConfig } from '@/core/config/app-config.testing';
import { AccountsApi } from '@/core/services/accounts-api';
import { UnsubscribePage } from './unsubscribe.page';

async function render(unsubscribe: ReturnType<typeof vi.fn>, kind = 'digest') {
  TestBed.configureTestingModule({
    imports: [UnsubscribePage],
    providers: [
      provideRouter([]),
      provideTestAppConfig(),
      { provide: AccountsApi, useValue: { unsubscribe } },
    ],
  });
  const fixture = TestBed.createComponent(UnsubscribePage);
  fixture.componentRef.setInput('token', 'secret');
  fixture.componentRef.setInput('kind', kind);
  const settle = async () => {
    fixture.detectChanges();
    await new Promise((resolve) => setTimeout(resolve));
    fixture.detectChanges();
  };
  await settle();
  const el = fixture.nativeElement as HTMLElement;
  return { el, settle, button: () => el.querySelector('button') };
}

describe('UnsubscribePage', () => {
  it('changes nothing until the button is pressed', async () => {
    const unsubscribe = vi.fn(() => of(undefined));
    const { el, button, settle } = await render(unsubscribe);
    expect(el.querySelector('h1')!.textContent).toBe('Turn off summaries?');
    expect(unsubscribe).not.toHaveBeenCalled();

    button()!.click();
    await settle();
    expect(unsubscribe).toHaveBeenCalledWith('secret', 'digest');
    expect(el.querySelector('[role=status]')!.textContent).toContain(
      "You won't get summaries any more"
    );
    expect(button()).toBeNull();
    expect(el.querySelector('a')!.getAttribute('href')).toBe('/email');
  });

  it('stops invitations to an address that may have no account', async () => {
    const unsubscribe = vi.fn(() => of(undefined));
    const { el, button, settle } = await render(unsubscribe, 'invitation');
    expect(el.querySelector('h1')!.textContent).toBe('Turn off invitations?');
    expect(el.querySelector('a[href="/email"]')).toBeNull();

    button()!.click();
    await settle();
    expect(unsubscribe).toHaveBeenCalledWith('secret', 'invitation');
    expect(el.querySelector('[role=status]')!.textContent).toContain('every app and every team');
  });

  it('says why a link does not work', async () => {
    const { el, button, settle } = await render(
      vi.fn(() =>
        throwError(
          () =>
            new HttpErrorResponse({
              status: 404,
              error: { detail: "This link isn't valid any more." },
            })
        )
      ),
      'activity'
    );
    expect(el.querySelector('h1')!.textContent).toBe('Turn off messages about you?');
    button()!.click();
    await settle();
    expect(el.querySelector('[role=alert]')!.textContent).toContain(
      "This link isn't valid any more."
    );
  });
});
