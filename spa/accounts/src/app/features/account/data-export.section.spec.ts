import { HttpErrorResponse, HttpHeaders, HttpResponse } from '@angular/common/http';
import { TestBed } from '@angular/core/testing';
import { of, throwError } from 'rxjs';
import { AccountsApi } from '@/core/services/accounts-api';
import { DataExportSection } from './data-export.section';

async function render(exportAccountData: ReturnType<typeof vi.fn>) {
  TestBed.configureTestingModule({
    imports: [DataExportSection],
    providers: [{ provide: AccountsApi, useValue: { exportAccountData } }],
  });
  const fixture = TestBed.createComponent(DataExportSection);
  fixture.detectChanges();
  await fixture.whenStable();
  return { fixture, el: fixture.nativeElement as HTMLElement };
}

describe('DataExportSection', () => {
  afterEach(() => vi.restoreAllMocks());

  it('downloads the file under the name the server gives it', async () => {
    const response = new HttpResponse({
      body: new Blob(['{}'], { type: 'application/json' }),
      headers: new HttpHeaders({
        'Content-Disposition':
          "attachment; filename=account-data-2026-12-10.json; filename*=UTF-8''account-data-2026-12-10.json",
      }),
    });
    const created = vi.spyOn(URL, 'createObjectURL').mockReturnValue('blob:export');
    vi.spyOn(URL, 'revokeObjectURL').mockImplementation(() => undefined);
    const click = vi
      .spyOn(HTMLAnchorElement.prototype, 'click')
      .mockImplementation(() => undefined);
    const api = vi.fn(() => of(response));
    const { fixture } = await render(api);

    await fixture.componentInstance.download();

    expect(api).toHaveBeenCalledTimes(1);
    expect(created).toHaveBeenCalled();
    expect((click.mock.contexts.at(-1) as HTMLAnchorElement).download).toBe(
      'account-data-2026-12-10.json'
    );
    expect(fixture.componentInstance.error()).toBeNull();
  });

  it('says when downloads are rate-limited', async () => {
    const { fixture, el } = await render(
      vi.fn(() => throwError(() => new HttpErrorResponse({ status: 429 })))
    );

    await fixture.componentInstance.download();
    fixture.detectChanges();

    expect(el.querySelector('[role=alert]')!.textContent).toContain('Try again in 10 minutes');
    expect(el.querySelector<HTMLButtonElement>('[data-testid=download-data]')!.disabled).toBe(
      false
    );
  });
});
