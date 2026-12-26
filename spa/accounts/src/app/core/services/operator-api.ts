import { HttpClient } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { inlineErrors } from '@jagveerllc/platform/http';
import { Page } from '@jagveerllc/platform/lists';
import { Observable } from 'rxjs';

/** A decision in the installation's access log: about an account (admission) or a workspace (grant). */
export interface OperatorDecision {
  id: string;
  target: string;
  scope: string;
  action: string;
  actor: string;
  reason: string;
  revision: number;
  createdAt: string;
  expiresAt?: string;
  replacedAt?: string;
  profile?: string;
  override?: boolean;
}

export interface AdmissionChange {
  requestId: string;
  subject: string;
  action: 'allow' | 'deny';
  reason: string;
}

export interface GrantChange {
  requestId: string;
  workspaceId: string;
  product: string;
  action: 'grant' | 'suspend' | 'resume' | 'revoke';
  reason: string;
  profile?: string;
  expiresAt?: string;
  override?: boolean;
}

/** Someone waiting to join an app instance with a workspace. */
export interface InstanceRequest {
  requestId: string;
  subject: string;
  workspaceId: string;
  requestedAt: string;
  workspaceKind: 'team' | 'personal';
}

export interface InstanceDecision {
  requestId: string;
  instanceId: string;
  subject: string;
  workspaceId: string;
  action: 'allow' | 'deny' | 'reset';
  role?: 'viewer' | 'member' | 'admin';
  reason: string;
  pendingRequestId?: string;
}

/**
 * What the installation's operators decide: new accounts, workspace access, and who may use an app instance. A
 * decision carries a request ID: sending the same one again after a lost answer changes nothing twice. The pages show
 * their errors themselves.
 */
@Injectable({ providedIn: 'root' })
export class OperatorApi {
  private readonly http = inject(HttpClient);
  private readonly silent = inlineErrors();

  /** Accounts waiting to be admitted, the longest wait first. */
  admissions(cursor?: string): Observable<Page<OperatorDecision>> {
    return this.http.get<Page<OperatorDecision>>('/api/operator/admissions', {
      ...this.silent,
      params: { ...(cursor && { cursor }) },
    });
  }

  admit(change: AdmissionChange): Observable<OperatorDecision> {
    return this.http.post<OperatorDecision>('/api/operator/admissions', change, this.silent);
  }

  grants(workspaceId: string): Observable<OperatorDecision[]> {
    return this.http.get<OperatorDecision[]>(
      `/api/operator/grants/${encodeURIComponent(workspaceId)}`,
      this.silent
    );
  }

  grant(change: GrantChange): Observable<OperatorDecision> {
    return this.http.post<OperatorDecision>('/api/operator/grants', change, this.silent);
  }

  /** Pending requests to join an app instance, the longest wait first. */
  instanceRequests(instanceId: string, cursor?: string): Observable<Page<InstanceRequest>> {
    return this.http.get<Page<InstanceRequest>>(
      `/api/operator/instance-requests/${encodeURIComponent(instanceId)}`,
      {
        ...this.silent,
        params: { ...(cursor && { cursor }) },
      }
    );
  }

  decideInstanceAccess(decision: InstanceDecision): Observable<unknown> {
    return this.http.post('/api/operator/instance-members', decision, this.silent);
  }
}
