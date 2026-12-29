import { Component, computed, inject, signal } from '@angular/core';
import { APP_CONFIG } from '@/core/config/app-config';
import { FormsModule } from '@angular/forms';
import { firstValueFrom } from 'rxjs';
import { InstanceDirectory } from '@/core/navigation/instance-directory';
import { OneAtATime } from '@/core/one-at-a-time';
import { AccountsApi, InstanceAccess } from '@/core/services/accounts-api';
import { WorkspaceStore } from '@/core/services/workspace.store';
import { AdmissionPanel } from './admission-panel';

@Component({
  selector: 'app-access-page',
  imports: [FormsModule, AdmissionPanel],
  template: `
    <div class="page page-narrow">
      <header class="page-header">
        <div>
          <h1 class="page-title">App access</h1>
          <p class="page-subtitle">
            Check your role or ask to join an app with one workspace at a time.
          </p>
        </div>
      </header>
      <section class="card" aria-labelledby="workspace-title">
        <div class="section-header">
          <h2 class="section-title" id="workspace-title">Your access</h2>
          <button
            class="btn btn-secondary btn-sm"
            type="button"
            [disabled]="busy()"
            (click)="load(workspace)"
          >
            Refresh
          </button>
        </div>
        <fieldset [disabled]="busy()">
          <div class="field mt-4">
            <label class="label" for="workspace">Workspace</label>
            <select
              class="select"
              id="workspace"
              [ngModel]="workspace"
              (ngModelChange)="load($event)"
            >
              @for (w of store.workspaces(); track w.id) {
                <option [value]="w.id">
                  {{ w.name }}{{ store.needsSlug(w) ? ' · ' + w.slug : '' }}
                </option>
              }
            </select>
          </div>
          <ul class="my-4 divide-y divide-line">
            @for (app of apps(); track app.id) {
              <li class="flex flex-wrap items-center justify-between gap-3 py-3">
                <span class="text-sm font-medium wrap-anywhere"
                  >{{ app.name }}
                  @if (app.name !== app.id) {
                    <span class="text-fg-3">· {{ app.id }}</span>
                  }
                </span>
                @switch (app.state) {
                  @case ('available') {
                    <button
                      type="button"
                      class="btn btn-secondary btn-sm"
                      (click)="request(app.id)"
                    >
                      Request access
                    </button>
                  }
                  @case ('admitted') {
                    <span class="flex items-center gap-3 text-sm">
                      <span class="capitalize">{{ app.role }}</span>
                      @if (directory.urlOf(app.id); as url) {
                        <a class="btn btn-secondary btn-sm" [href]="url"
                          >Open<span class="sr-only"> {{ app.name }}</span></a
                        >
                      }
                    </span>
                  }
                  @case ('pending') {
                    <span class="hint">Waiting for approval</span>
                  }
                  @case ('denied') {
                    <span class="hint">Access declined</span>
                  }
                  @default {
                    <span class="hint">Contact the operator</span>
                  }
                }
              </li>
            }
          </ul>
          <details>
            <summary class="cursor-pointer text-sm font-medium">Have a private app ID?</summary>
            <div class="field mt-3">
              <label for="private-id" class="label">App ID from your operator</label>
              <input
                class="input"
                id="private-id"
                maxlength="32"
                autocomplete="off"
                [(ngModel)]="privateId"
              />
            </div>
            <button
              type="button"
              class="btn btn-secondary mt-3"
              [disabled]="!privateId.trim()"
              (click)="request(privateId.trim())"
            >
              Request private access
            </button>
          </details>
        </fieldset>
        <p role="status" class="mt-3 text-sm">{{ busy() ? 'Updating access…' : message() }}</p>
      </section>
      @if (managed().length) {
        <app-admission-panel [instances]="managed()" (updated)="load(workspace)" />
      }
    </div>
  `,
})
export class AccessPage {
  private readonly api = inject(AccountsApi);
  private readonly requests = new OneAtATime();
  readonly store = inject(WorkspaceStore);
  readonly directory = inject(InstanceDirectory);
  readonly apps = signal<InstanceAccess[]>([]);
  private readonly settings = inject(APP_CONFIG).settings;
  readonly managed = computed(() =>
    this.settings.accessDelegated || this.settings.supportOrigin
      ? []
      : this.apps().filter((app) => app.operator)
  );
  readonly busy = this.requests.busy;
  readonly message = this.requests.message;
  workspace = this.store.personal()?.id ?? this.store.workspaces()[0]?.id ?? '';
  privateId = '';

  constructor() {
    void this.load(this.workspace);
  }

  async load(workspaceId: string, success = ''): Promise<void> {
    if (!workspaceId || this.busy()) return;
    this.workspace = workspaceId;
    this.privateId = '';
    const loaded = await this.requests.run(async () => {
      this.apps.set(await firstValueFrom(this.api.instanceAccess(workspaceId)));
      this.message.set(success);
    });
    if (!loaded) this.apps.set([]);
  }

  async request(instanceId: string): Promise<void> {
    if (!this.workspace || !instanceId) return;
    const sent = await this.requests.run(async () => {
      await firstValueFrom(this.api.requestInstanceAccess(this.workspace, instanceId));
    });
    if (sent)
      await this.load(
        this.workspace,
        'Request submitted. Refresh this page to check the decision.'
      );
  }
}
