import { provideTestAppConfig } from '@/core/config/app-config.testing';
import { parseCustomization } from '@jagveerllc/platform/config';
import { TestBed } from '@angular/core/testing';
import { ActivatedRoute, Router, convertToParamMap, provideRouter } from '@angular/router';
import { of } from 'rxjs';
import { rememberLastWorkspace } from '@/core/navigation/entry';
import { AccountsApi } from '@/core/services/accounts-api';
import { Workspace } from '@/core/services/api.types';
import { testMe, testPersonal, testWorkspace } from '@/core/services/workspace.testing';
import { EntryPage, EntryTarget } from './entry.page';

const personal = testPersonal();
const acme = testWorkspace({ id: 'ws_acme', slug: 'acme', name: 'Acme', role: 'admin' });
const globex = testWorkspace({ id: 'ws_globex', slug: 'globex', name: 'Globex', role: 'viewer' });

async function render(
  options: { workspaces?: Workspace[]; page?: EntryTarget; query?: Record<string, string> } = {},
  config?: Parameters<typeof provideTestAppConfig>[1]
) {
  const api = { me: vi.fn(() => of(testMe(options.workspaces ?? [personal, acme, globex]))) };
  TestBed.configureTestingModule({
    imports: [EntryPage],
    providers: [
      provideRouter([]),
      provideTestAppConfig({}, config),
      { provide: AccountsApi, useValue: api },
      {
        provide: ActivatedRoute,
        useValue: {
          snapshot: {
            data: options.page ? { page: options.page } : {},
            queryParamMap: convertToParamMap(options.query ?? {}),
          },
        },
      },
    ],
  });
  const navigate = vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
  const fixture = TestBed.createComponent(EntryPage);
  fixture.detectChanges();
  await new Promise((resolve) => setTimeout(resolve));
  await fixture.whenStable();
  fixture.detectChanges();
  const el = fixture.nativeElement as HTMLElement;
  const picker = () => el.querySelector('[data-testid=workspace-picker]');
  const links = () =>
    [...el.querySelectorAll<HTMLAnchorElement>('[data-testid=workspace-picker] a')].map((a) => ({
      text: [...a.querySelectorAll('span.block')]
        .map((span) => span.textContent!.replace(/\s+/g, ' ').trim())
        .join(' / '),
      href: a.getAttribute('href'),
    }));
  return { el, navigate, picker, links };
}

describe('EntryPage', () => {
  afterEach(() => localStorage.clear());

  it('opens the page that the instance starts on, unless a link asks for more', async () => {
    const customization = parseCustomization({
      version: 1,
      instance: { id: 'accounts', productId: 'accounts' },
      navigation: { landingPage: 'usage' },
    });
    const home = await render({ workspaces: [acme] }, { customization });
    expect(home.navigate).toHaveBeenCalledWith(['/w', 'acme', 'usage'], { replaceUrl: true });
    TestBed.resetTestingModule();
    const link = await render({ query: { workspace: 'acme' } }, { customization });
    expect(link.navigate).toHaveBeenCalledWith(['/w', 'acme', 'overview'], { replaceUrl: true });
  });

  it('opens the requested workspace (by ID or slug, in any case) on the page of its entry point', async () => {
    const { navigate, picker } = await render({ page: 'billing', query: { workspace: 'WS_ACME' } });

    expect(navigate).toHaveBeenCalledWith(['/w', 'acme', 'billing'], { replaceUrl: true });
    expect(picker()).toBeNull();

    TestBed.resetTestingModule();
    const bySlug = await render({ page: 'members', query: { workspace: 'globex' } });
    expect(bySlug.navigate).toHaveBeenCalledWith(['/w', 'globex', 'members'], { replaceUrl: true });
  });

  it('opens the last-used workspace without a workspace parameter, on Overview for `/`', async () => {
    rememberLastWorkspace(testMe().sub, globex.id);

    const { navigate } = await render();

    expect(navigate).toHaveBeenCalledWith(['/w', 'globex', 'overview'], { replaceUrl: true });
  });

  it('opens the only workspace', async () => {
    const { navigate } = await render({ workspaces: [personal], page: 'usage' });

    expect(navigate).toHaveBeenCalledWith(['/w', 'ada', 'usage'], { replaceUrl: true });
  });

  it('asks which workspace to open when there are several, linking each to the page', async () => {
    const { el, navigate, links } = await render({ page: 'settings' });

    expect(navigate).not.toHaveBeenCalled();
    expect(el.querySelector('h1')?.textContent).toContain('Choose a workspace');
    expect(el.textContent).toContain('Which workspace do you want to open?');
    expect(links()).toEqual([
      { text: 'Ada Lovelace / Personal workspace', href: '/w/ada/settings' },
      { text: 'Acme / Team · Admin', href: '/w/acme/settings' },
      { text: 'Globex / Team · Viewer', href: '/w/globex/settings' },
    ]);
    expect(el.querySelector('a[href="/teams/new"]')).not.toBeNull();
  });

  it('distinguishes similarly named teams by slug in the picker', async () => {
    const { links } = await render({
      workspaces: [acme, { ...acme, id: 'other', name: 'ACME', slug: 'acme-west' }],
    });
    expect(links().map((link) => link.text)).toEqual([
      'Acme / Team · Admin · acme',
      'ACME / Team · Admin · acme-west',
    ]);
  });

  it("says so when the requested workspace isn't one of the account's, and lets the person choose", async () => {
    rememberLastWorkspace(testMe().sub, acme.id);

    const { el, navigate, picker } = await render({
      page: 'billing',
      query: { workspace: 'ws_unknown' },
    });

    expect(navigate).not.toHaveBeenCalled();
    expect(picker()).not.toBeNull();
    expect(el.textContent).toContain(
      "You aren't a member of that workspace, or it no longer exists. Choose one of yours."
    );
  });
});
