import { HttpErrorResponse } from '@angular/common/http';
import { TestBed } from '@angular/core/testing';
import { Router, provideRouter } from '@angular/router';
import { Observable, Subject, of, throwError } from 'rxjs';
import { provideTestAppConfig } from '@/core/config/app-config.testing';
import { provideTestWayBack } from '@/core/navigation/way-back.testing';
import { AccountsApi } from '@/core/services/accounts-api';
import { ProfilesApi } from '@/core/services/profiles-api';
import { Workspace } from '@/core/services/api.types';
import { WorkspaceStore } from '@/core/services/workspace.store';
import { testWorkspace } from '@/core/services/workspace.testing';
import { NewTeamPage } from './new-team.page';

const team = testWorkspace({ id: 'ws_new', slug: 'acme-labs', name: 'Acme Labs' });

async function render(
  options: {
    inputs?: { next?: string };
    wayBack?: Parameters<typeof provideTestWayBack>;
    createTeam?: () => Observable<Workspace>;
  } = {}
) {
  const api = { createTeam: vi.fn(options.createTeam ?? (() => of(team))) };
  const store = { refresh: vi.fn(() => Promise.resolve()) };
  TestBed.configureTestingModule({
    imports: [NewTeamPage],
    providers: [
      provideRouter([]),
      provideTestAppConfig(),
      provideTestWayBack(...(options.wayBack ?? [])),
      { provide: AccountsApi, useValue: api },
      {
        provide: ProfilesApi,
        useValue: { checkHandle: () => of({ available: true, reason: null }) },
      },
      { provide: WorkspaceStore, useValue: store },
    ],
  });
  const router = TestBed.inject(Router);
  const navigate = vi.spyOn(router, 'navigate').mockResolvedValue(true);
  const navigateByUrl = vi.spyOn(router, 'navigateByUrl').mockResolvedValue(true);
  const fixture = TestBed.createComponent(NewTeamPage);
  for (const [name, value] of Object.entries(options.inputs ?? {})) {
    fixture.componentRef.setInput(name, value);
  }
  fixture.detectChanges();
  await fixture.whenStable();
  const el = fixture.nativeElement as HTMLElement;

  const type = async (selector: string, value: string) => {
    const input = el.querySelector<HTMLInputElement>(selector)!;
    input.value = value;
    input.dispatchEvent(new Event('input'));
    fixture.detectChanges();
    await fixture.whenStable();
  };
  const submit = async () => {
    el.querySelector('form')!.dispatchEvent(new Event('submit'));
    fixture.detectChanges();
    await new Promise((resolve) => setTimeout(resolve));
    await fixture.whenStable();
    fixture.detectChanges();
  };
  const button = () => el.querySelector<HTMLButtonElement>('button[type=submit]')!;
  return { fixture, el, api, store, navigate, navigateByUrl, type, submit, button };
}

describe('NewTeamPage', () => {
  it('creates the team with a trimmed name, an optional handle, reloads the workspaces and opens the team', async () => {
    const { api, store, navigate, type, submit, button } = await render();
    expect(button().disabled).toBe(true);

    await type('#team-name', '  Acme Labs  ');
    expect(button().disabled).toBe(false);
    await submit();

    expect(api.createTeam).toHaveBeenCalledWith('Acme Labs', '');
    expect(store.refresh).toHaveBeenCalled();
    expect(navigate).toHaveBeenCalledWith(['/w', 'acme-labs', 'overview']);
  });

  it('sends the handle when one is given', async () => {
    const { api, el, type, submit } = await render();
    expect(el.querySelector('#handle-hint')?.textContent).toContain('3 to 40');

    await type('#team-name', 'Acme Labs');
    await type('#handle', ' @Labs ');
    await submit();

    expect(api.createTeam).toHaveBeenCalledWith('Acme Labs', 'labs');
  });

  it('coming from an app, names it, then offers "Back to" it and the new team\'s pages', async () => {
    const { el, navigate, type, submit } = await render({
      wayBack: ['chaox', 'https://app.chaox.io/w/acme'],
    });
    expect(el.textContent).toContain("You'll go back to Chaox when you're done.");

    await type('#team-name', 'Acme Labs');
    await submit();

    expect(navigate).not.toHaveBeenCalled();
    const created = el.querySelector<HTMLElement>('[data-testid=team-created]')!;
    expect(created.querySelector('h1')?.textContent).toContain('Acme Labs is ready');
    expect(created.querySelector('[data-testid=return-to-product]')?.getAttribute('href')).toBe(
      'https://app.chaox.io/w/acme'
    );
    expect(created.querySelector('a[href="/w/acme-labs/members"]')?.textContent).toContain(
      'Invite members'
    );
    expect(created.querySelector('a[href="/w/acme-labs/overview"]')?.textContent).toContain(
      'Open team'
    );
  });

  it('goes back to checkout with the new team for ?next=/checkout?…', async () => {
    const next = '/checkout?product=chaox&tier=team&interval=monthly';
    const { navigateByUrl, navigate, type, submit } = await render({ inputs: { next } });

    await type('#team-name', 'Acme Labs');
    await submit();

    expect(navigateByUrl).toHaveBeenCalledWith(`${next}&workspace=ws_new`);
    expect(navigate).not.toHaveBeenCalled();
  });

  for (const next of [
    'https://evil.example/checkout?x=1',
    '//evil.example/checkout?x=1',
    '/w/acme/billing?x=1',
  ]) {
    it(`never follows ?next=${next}`, async () => {
      const { navigateByUrl, navigate, type, submit } = await render({ inputs: { next } });

      await type('#team-name', 'Acme Labs');
      await submit();

      expect(navigateByUrl).not.toHaveBeenCalled();
      expect(navigate).toHaveBeenCalledWith(['/w', 'acme-labs', 'overview']);
    });
  }

  it("shows the API's problem and lets the person try again", async () => {
    const problem = new HttpErrorResponse({
      status: 409,
      error: { code: 'handle-taken', detail: '"acme" is taken.' },
    });
    const { el, api, store, type, submit, button } = await render({
      createTeam: () => throwError(() => problem),
    });

    await type('#team-name', 'Acme');
    await submit();

    expect(el.querySelector('#handle-verdict')?.textContent).toContain('"acme" is taken.');
    expect(el.querySelector('#handle')?.getAttribute('aria-invalid')).toBe('true');
    expect(el.querySelector('#team-name')?.getAttribute('aria-invalid')).toBeNull();
    expect(store.refresh).not.toHaveBeenCalled();
    expect(button().disabled).toBe(false);

    api.createTeam.mockReturnValue(of(team));
    await submit();
    expect(api.createTeam).toHaveBeenCalledTimes(2);
  });

  it.each([
    ['invalid-name', 'true'],
    ['too-many-teams', null],
  ])('says %s below the form, and marks the name only when it is the name', async (code, mark) => {
    const { el, type, submit } = await render({
      createTeam: () =>
        throwError(
          () => new HttpErrorResponse({ status: 400, error: { code, detail: 'Not like that.' } })
        ),
    });

    await type('#team-name', 'Acme');
    await submit();

    expect(el.querySelector('[role=alert]')?.textContent).toBe('Not like that.');
    expect(el.querySelector('#team-name')?.getAttribute('aria-invalid')).toBe(mark);
    expect(el.querySelector('#handle')?.getAttribute('aria-invalid')).toBeNull();
  });

  it('creates the team once when submitted again while it is being created', async () => {
    const pending = new Subject<Workspace>();
    const { fixture, api, navigate, type, submit, button } = await render({
      createTeam: () => pending,
    });

    await type('#team-name', 'Acme Labs');
    const first = submit();
    fixture.detectChanges();
    expect(button().disabled).toBe(true);
    expect(button().textContent).toContain('Creating…');
    await fixture.componentInstance.create();
    expect(api.createTeam).toHaveBeenCalledTimes(1);

    pending.next(team);
    pending.complete();
    await first;
    expect(navigate).toHaveBeenCalledTimes(1);
  });
});
