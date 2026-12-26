import { HttpTestingController } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { provideTestApi } from '@jagveerllc/platform/testing';
import { provideTestAppConfig } from '@/core/config/app-config.testing';
import { AccountsApi } from './accounts-api';

describe('AccountsApi agents', () => {
  function setup() {
    TestBed.configureTestingModule({ providers: [provideTestApi(), provideTestAppConfig()] });
    return { api: TestBed.inject(AccountsApi), http: TestBed.inject(HttpTestingController) };
  }

  it("lists a team's agents", () => {
    const { api, http } = setup();
    let names: string[] = [];
    api.agents('acme').subscribe((agents) => (names = agents.map((a) => a.name)));

    const req = http.expectOne('/api/workspaces/acme/agents');
    expect(req.request.method).toBe('GET');
    req.flush([{ id: 'agt_1', name: 'Scout' }]);
    expect(names).toEqual(['Scout']);
    http.verify();
  });

  it("changes an agent's role with PATCH {role}", () => {
    const { api, http } = setup();
    api.changeAgentRole('ws_1', 'agt_1', 'viewer').subscribe();

    const req = http.expectOne('/api/workspaces/ws_1/agents/agt_1');
    expect(req.request.method).toBe('PATCH');
    expect(req.request.body).toEqual({ role: 'viewer' });
    req.flush({});
    http.verify();
  });

  it('removes an agent with DELETE, escaping both IDs', () => {
    const { api, http } = setup();
    let done = false;
    api.removeAgent('ws 1', 'agt/1').subscribe(() => (done = true));

    const req = http.expectOne('/api/workspaces/ws%201/agents/agt%2F1');
    expect(req.request.method).toBe('DELETE');
    req.flush(null, { status: 204, statusText: 'No Content' });
    expect(done).toBe(true);
    http.verify();
  });
});
