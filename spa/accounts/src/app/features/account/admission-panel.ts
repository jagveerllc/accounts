import { Component, inject, input, output, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { firstValueFrom } from 'rxjs';
import { type DateValue, formatDate } from '@jagveerllc/platform/i18n';
import { LoadMore, pagedList } from '@jagveerllc/platform/lists';
import { LoadErrorComponent } from '@jagveerllc/platform/ui';
import { OneAtATime } from '@/core/one-at-a-time';
import { InstanceDecision, InstanceRequest, OperatorApi } from '@/core/services/operator-api';
import { LoadingComponent } from '@/shared/loading';

@Component({
  selector: 'app-admission-panel',
  imports: [FormsModule, LoadErrorComponent, LoadMore, LoadingComponent],
  template: `
    <section class="card mt-6" aria-labelledby="operator-title">
      <h2 id="operator-title" class="section-title">Review app access</h2>
      <p class="hint">
        As an operator, you can review requests from any workspace for the selected app.
      </p>
      <fieldset class="grid gap-3 mt-4" [disabled]="busy()">
        @if (proposal(); as decision) {
          <h3 class="font-medium">Confirm access change</h3>
          <p class="wrap-anywhere">
            {{ decision.instanceId }} · {{ decision.workspaceId }} · {{ decision.subject }}
          </p>
          <p class="text-sm">
            @switch (decision.action) {
              @case ('allow') {
                Allow access up to the {{ decision.role || 'shared workspace' }} role.
              }
              @case ('deny') {
                Block access to this app in this workspace.
              }
              @case ('reset') {
                Restore the app’s default access rules.
              }
            }
          </p>
          <p class="hint wrap-anywhere">{{ decision.reason }}</p>
          <div class="page-actions">
            <button class="btn btn-secondary" type="button" (click)="proposal.set(null)">
              Back
            </button>
            <button class="btn btn-primary" type="button" (click)="confirm()">
              Confirm change
            </button>
          </div>
        } @else {
          <div class="field">
            <label class="label" for="instance">App</label>
            <select
              class="select"
              id="instance"
              [ngModel]="instance"
              (ngModelChange)="load($event)"
            >
              <option value="">Select an app</option>
              @for (app of instances(); track app.id) {
                <option [value]="app.id">{{ app.name }} · {{ app.id }}</option>
              }
            </select>
          </div>
          @if (instance) {
            <div class="section-header">
              <h3 class="font-medium">Pending requests</h3>
              <button type="button" class="btn btn-secondary btn-sm" (click)="load(instance)">
                Refresh
              </button>
            </div>
            @if (queue.error(); as error) {
              <app-load-error
                [compact]="true"
                message="We couldn’t load the requests."
                [detail]="error"
                (retry)="load(instance)"
              />
            } @else if (queue.loading()) {
              <app-loading />
            } @else {
              <ul #requests class="divide-y divide-line">
                @for (row of queue.items(); track row.requestId) {
                  <li class="flex flex-wrap items-center justify-between gap-3 py-3">
                    <div class="text-sm wrap-anywhere">
                      {{ row.subject }} · {{ row.workspaceKind }} · {{ row.workspaceId }}<br />
                      <span class="hint">{{ date(row.requestedAt) }}</span>
                    </div>
                    <button type="button" class="btn btn-secondary btn-sm" (click)="select(row)">
                      Select
                    </button>
                  </li>
                } @empty {
                  <li class="hint">Nobody is waiting.</li>
                }
              </ul>
              <app-load-more [list]="queue" [within]="requests" [quiet]="true" />
              <h3 class="font-medium mt-2">Member access</h3>
              @if (selected) {
                <p class="text-sm wrap-anywhere">
                  {{ selected.subject }} · {{ selected.workspaceId }}
                </p>
                <div>
                  <button type="button" class="btn btn-secondary btn-sm" (click)="select()">
                    Clear selection
                  </button>
                </div>
              } @else {
                <p class="hint">Select a request above or enter an existing member’s details.</p>
                <div class="field">
                  <label for="member-subject" class="label">OIDC subject</label>
                  <input
                    class="input"
                    id="member-subject"
                    maxlength="255"
                    autocomplete="off"
                    [(ngModel)]="subject"
                  />
                </div>
                <div class="field">
                  <label for="member-workspace" class="label">Workspace ID</label>
                  <input
                    class="input"
                    id="member-workspace"
                    maxlength="29"
                    autocomplete="off"
                    [(ngModel)]="workspaceId"
                  />
                </div>
              }
              <div class="field">
                <label for="action" class="label">Decision</label>
                <select class="select" id="action" [(ngModel)]="action">
                  <option value="allow">Allow</option>
                  <option value="deny">Deny</option>
                  <option value="reset">Restore app defaults</option>
                </select>
              </div>
              @if (action === 'allow' && selected?.workspaceKind === 'personal') {
                <p class="hint">A personal workspace always keeps the owner role.</p>
              } @else if (action === 'allow') {
                <div class="field">
                  <label for="maximum-role" class="label">Maximum role in this app</label>
                  <select class="select" id="maximum-role" [(ngModel)]="role">
                    <option value="viewer">Viewer</option>
                    <option value="member">Member</option>
                    <option value="admin">Admin</option>
                    <option value="">Shared workspace role</option>
                  </select>
                  <p class="hint">
                    Role limits apply to teams only and can never exceed the shared workspace role.
                    Choose Shared workspace role for personal access.
                  </p>
                </div>
              }
              <div class="field">
                <label for="reason" class="label">Reason for the audit log</label>
                <input
                  class="input"
                  id="reason"
                  maxlength="512"
                  autocomplete="off"
                  [(ngModel)]="reason"
                />
              </div>
              <div>
                <button type="button" class="btn btn-primary" (click)="review()">
                  Review access change
                </button>
              </div>
            }
          }
        }
      </fieldset>
      <p role="status" class="mt-3 text-sm">{{ busy() ? 'Working…' : message() }}</p>
    </section>
  `,
})
export class AdmissionPanel {
  readonly instances = input.required<{ id: string; name: string }[]>();
  readonly updated = output<void>();
  private readonly api = inject(OperatorApi);
  private readonly requests = new OneAtATime();
  readonly busy = this.requests.busy;
  readonly message = this.requests.message;
  readonly queue = pagedList<InstanceRequest>({
    fetch: (cursor) => firstValueFrom(this.api.instanceRequests(this.instance, cursor)),
    noun: ['request', 'requests'],
    key: (request) => request.requestId,
  });
  readonly proposal = signal<InstanceDecision | null>(null);
  selected?: InstanceRequest;
  instance = '';
  subject = '';
  workspaceId = '';
  action: InstanceDecision['action'] = 'allow';
  role: InstanceDecision['role'] | '' = '';
  reason = '';

  readonly date = (value: DateValue) => formatDate(value, 'dateTime');

  async load(instance: string): Promise<void> {
    this.message.set('');
    this.select();
    this.instance = instance;
    if (instance) await this.queue.load();
    else this.queue.clear();
  }

  select(row?: InstanceRequest) {
    this.selected = row;
    this.subject = row?.subject ?? '';
    this.workspaceId = row?.workspaceId ?? '';
    this.action = 'allow';
    this.role = row?.workspaceKind === 'team' ? 'viewer' : '';
    this.reason = '';
    this.message.set('');
  }

  review() {
    if (this.busy() || !this.instance) return;
    if (
      !this.subject.trim() ||
      !/^ws_[0-7][0-9a-hjkmnp-tv-z]{25}$/.test(this.workspaceId.trim()) ||
      !this.reason.trim()
    ) {
      this.message.set('Enter a subject, a valid workspace ID and a reason.');
      return;
    }
    this.message.set('');
    this.proposal.set({
      requestId: crypto.randomUUID(),
      instanceId: this.instance,
      subject: this.subject.trim(),
      workspaceId: this.workspaceId.trim(),
      reason: this.reason.trim(),
      action: this.action,
      ...(this.selected && { pendingRequestId: this.selected.requestId }),
      ...(this.action === 'allow' &&
        this.selected?.workspaceKind !== 'personal' &&
        this.role && { role: this.role }),
    });
  }

  async confirm(): Promise<void> {
    const decision = this.proposal();
    if (!decision) return;
    const saved = await this.requests.run(async () => {
      await firstValueFrom(this.api.decideInstanceAccess(decision));
    });
    if (!saved) return;
    this.proposal.set(null);
    this.updated.emit();
    await this.load(this.instance);
    this.message.set('Access updated. Members may need to sign in again.');
  }
}
