import { HttpClient, HttpResponse } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { inlineErrors } from '@jagveerllc/platform/http';
import { Page } from '@jagveerllc/platform/lists';
import { Observable } from 'rxjs';
import {
  AccountDeletionPreview,
  ActivityEntry,
  Invoice,
  Agent,
  AgentRole,
  AppConnection,
  Billing,
  BillingCustomer,
  ConnectionDecision,
  ConnectionRequest,
  CreatedInvitation,
  CreatedInviteLink,
  EmailDomain,
  Entitlements,
  Invitation,
  InvitationPreview,
  InviteLink,
  InviteLinkPreview,
  InviteLinkRole,
  JoinableTeam,
  Me,
  Member,
  NotificationPreferences,
  OfferRequest,
  PlanChangePreview,
  PlanRequest,
  Pricing,
  UpcomingInvoice,
  UsageBreakdown,
  UsageSummary,
  Workspace,
  WorkspaceRole,
} from './api.types';

export interface MemberApp {
  id: string;
  productId: string;
  name: string;
  appUrl: string;
  allowedReturnOrigin?: string | null;
}

/** Whether a workspace may use an app of this installation. */
export interface InstanceAccess {
  id: string;
  name: string;
  state: 'admitted' | 'available' | 'pending' | 'denied' | 'restricted';
  role?: string;
  /** The person decides who may use the app. */
  operator: boolean;
}

/** The account-center API. Workspaces are addressed by ID or slug. */
@Injectable({ providedIn: 'root' })
export class AccountsApi {
  private readonly http = inject(HttpClient);
  private readonly silent = inlineErrors();

  invitationConsent(request: boolean): Observable<{ state: 'blocked' | 'requested' }> {
    return this.http.post<{ state: 'blocked' | 'requested' }>(
      '/api/me/invitation-consent',
      { request },
      this.silent
    );
  }

  me(): Observable<Me> {
    return this.http.get<Me>('/api/me');
  }

  memberApps(): Observable<{ instances: MemberApp[] }> {
    return this.http.get<{ instances: MemberApp[] }>('/api/me/apps', this.silent);
  }

  instanceAccess(workspaceId: string): Observable<InstanceAccess[]> {
    return this.http.get<InstanceAccess[]>('/api/me/instance-access', {
      ...this.silent,
      params: { workspaceId },
    });
  }

  requestInstanceAccess(workspaceId: string, instanceId: string): Observable<unknown> {
    return this.http.post(
      '/api/me/instance-requests',
      { workspaceId, instanceId, requestId: crypto.randomUUID() },
      this.silent
    );
  }

  /** Opens an assistant's request. Its secret goes in the body, because servers log addresses. */
  connectionRequest(request: string): Observable<ConnectionRequest> {
    return this.http.post<ConnectionRequest>('/api/oauth/requests/open', { request }, this.silent);
  }

  decideConnection(
    request: string,
    decision: ConnectionDecision
  ): Observable<{ redirectUrl: string }> {
    return this.http.post<{ redirectUrl: string }>(
      '/api/oauth/requests/decide',
      { request, ...decision },
      this.silent
    );
  }

  connections(): Observable<{ enabled: boolean; connections: AppConnection[] }> {
    return this.http.get<{ enabled: boolean; connections: AppConnection[] }>(
      '/api/oauth/connections',
      this.silent
    );
  }

  disconnect(id: string): Observable<void> {
    return this.http.delete<void>(`/api/oauth/connections/${enc(id)}`, this.silent);
  }

  accountDeletion(): Observable<AccountDeletionPreview> {
    return this.http.get<AccountDeletionPreview>('/api/account/deletion', this.silent);
  }

  /** Deletes the signed-in account for good. Errors are the caller's to show. */
  deleteAccount(confirmation: string): Observable<void> {
    return this.http.post<void>('/api/account/delete', { confirmation }, this.silent);
  }

  notificationPreferences(): Observable<NotificationPreferences> {
    return this.http.get<NotificationPreferences>('/api/account/notifications', this.silent);
  }

  /** Saves what the person is emailed about. Errors are the caller's to show. */
  updateNotificationPreferences(
    preferences: NotificationPreferences
  ): Observable<NotificationPreferences> {
    return this.http.put<NotificationPreferences>(
      '/api/account/notifications',
      preferences,
      this.silent
    );
  }

  /** Turns one kind of email off with the token of an unsubscribe link, without signing in. */
  unsubscribe(token: string, kind: string): Observable<void> {
    return this.http.post<void>('/api/email/unsubscribe', null, {
      ...this.silent,
      params: { token, kind },
    });
  }

  /**
   * Everything the account center keeps about the person, as a JSON file (Download your data). Errors are the
   * caller's to show (a refusal's body is a Blob here).
   */
  exportAccountData(): Observable<HttpResponse<Blob>> {
    return this.http.get('/api/account/export', {
      ...this.silent,
      observe: 'response',
      responseType: 'blob',
    });
  }

  workspace(ref: string): Observable<Workspace> {
    return this.http.get<Workspace>(`/api/workspaces/${enc(ref)}`, this.silent);
  }

  createTeam(name: string, handle: string): Observable<Workspace> {
    return this.http.post<Workspace>(
      '/api/workspaces',
      { name, slug: handle || null },
      this.silent
    );
  }

  renameWorkspace(ref: string, name: string): Observable<Workspace> {
    return this.http.patch<Workspace>(`/api/workspaces/${enc(ref)}`, { name }, this.silent);
  }

  deleteWorkspace(ref: string): Observable<void> {
    return this.http.delete<void>(`/api/workspaces/${enc(ref)}`, this.silent);
  }

  leave(ref: string): Observable<void> {
    return this.http.post<void>(`/api/workspaces/${enc(ref)}/leave`, null, this.silent);
  }

  transferOwnership(ref: string, accountId: string): Observable<Workspace> {
    return this.http.post<Workspace>(
      `/api/workspaces/${enc(ref)}/transfer-ownership`,
      { accountId },
      this.silent
    );
  }

  members(ref: string): Observable<Member[]> {
    return this.http.get<Member[]>(`/api/workspaces/${enc(ref)}/members`, this.silent);
  }

  changeRole(ref: string, accountId: string, role: WorkspaceRole): Observable<Member> {
    return this.http.patch<Member>(`/api/workspaces/${enc(ref)}/members/${enc(accountId)}`, {
      role,
    });
  }

  removeMember(ref: string, accountId: string): Observable<void> {
    return this.http.delete<void>(
      `/api/workspaces/${enc(ref)}/members/${enc(accountId)}`,
      this.silent
    );
  }

  agents(ref: string): Observable<Agent[]> {
    return this.http.get<Agent[]>(`/api/workspaces/${enc(ref)}/agents`, this.silent);
  }

  changeAgentRole(ref: string, agentId: string, role: AgentRole): Observable<Agent> {
    return this.http.patch<Agent>(`/api/workspaces/${enc(ref)}/agents/${enc(agentId)}`, { role });
  }

  /** Removes an agent from the Team; its product stops the agent's access when it next reads the Team. */
  removeAgent(ref: string, agentId: string): Observable<void> {
    return this.http.delete<void>(
      `/api/workspaces/${enc(ref)}/agents/${enc(agentId)}`,
      this.silent
    );
  }

  /** Pending invitations, or every recent one (accepted, revoked and expired too) with `all`. */
  invitations(ref: string, all = false): Observable<Invitation[]> {
    const query = all ? '?all=true' : '';
    return this.http.get<Invitation[]>(
      `/api/workspaces/${enc(ref)}/invitations${query}`,
      this.silent
    );
  }

  /** Sends a pending or expired invitation again, with a new link and expiry. */
  resendInvitation(ref: string, id: string): Observable<CreatedInvitation> {
    return this.http.post<CreatedInvitation>(
      `/api/workspaces/${enc(ref)}/invitations/${enc(id)}/resend`,
      null
    );
  }

  invite(ref: string, email: string, role: WorkspaceRole): Observable<CreatedInvitation> {
    return this.http.post<CreatedInvitation>(
      `/api/workspaces/${enc(ref)}/invitations`,
      { email, role },
      this.silent
    );
  }

  revokeInvitation(ref: string, id: string): Observable<void> {
    return this.http.delete<void>(
      `/api/workspaces/${enc(ref)}/invitations/${enc(id)}`,
      this.silent
    );
  }

  previewInvitation(token: string): Observable<InvitationPreview> {
    return this.http.post<InvitationPreview>('/api/invitations/preview', { token }, this.silent);
  }

  acceptInvitation(token: string): Observable<Workspace> {
    return this.http.post<Workspace>('/api/invitations/accept', { token }, this.silent);
  }

  /** The email domains whose people may join the Team (Owners and Admins read; Owners change). */
  emailDomains(ref: string): Observable<EmailDomain[]> {
    return this.http.get<EmailDomain[]>(`/api/workspaces/${enc(ref)}/email-domains`, this.silent);
  }

  addEmailDomain(ref: string, domain: string): Observable<EmailDomain> {
    return this.http.post<EmailDomain>(
      `/api/workspaces/${enc(ref)}/email-domains`,
      { domain },
      this.silent
    );
  }

  removeEmailDomain(ref: string, domain: string): Observable<void> {
    return this.http.delete<void>(
      `/api/workspaces/${enc(ref)}/email-domains/${enc(domain)}`,
      this.silent
    );
  }

  /** Teams that allow the domain of the signed-in person's verified email and that they aren't in. */
  joinableTeams(): Observable<JoinableTeam[]> {
    return this.http.get<JoinableTeam[]>('/api/joinable-teams', this.silent);
  }

  joinTeamByDomain(ref: string): Observable<Workspace> {
    return this.http.post<Workspace>(`/api/joinable-teams/${enc(ref)}/join`, null);
  }

  /** Usable and ended invite links. */
  inviteLinks(ref: string): Observable<InviteLink[]> {
    return this.http.get<InviteLink[]>(`/api/workspaces/${enc(ref)}/invite-links`, this.silent);
  }

  createInviteLink(
    ref: string,
    body: { role: InviteLinkRole; expiresInDays: number; maxUses: number }
  ): Observable<CreatedInviteLink> {
    return this.http.post<CreatedInviteLink>(
      `/api/workspaces/${enc(ref)}/invite-links`,
      body,
      this.silent
    );
  }

  /** A new address for the link (the old one stops working), a new expiry and a fresh use count. */
  renewInviteLink(
    ref: string,
    id: string,
    body: { expiresInDays: number; maxUses: number }
  ): Observable<CreatedInviteLink> {
    return this.http.post<CreatedInviteLink>(
      `/api/workspaces/${enc(ref)}/invite-links/${enc(id)}/renew`,
      body,
      this.silent
    );
  }

  revokeInviteLink(ref: string, id: string): Observable<void> {
    return this.http.delete<void>(
      `/api/workspaces/${enc(ref)}/invite-links/${enc(id)}`,
      this.silent
    );
  }

  previewInviteLink(token: string): Observable<InviteLinkPreview> {
    return this.http.post<InviteLinkPreview>('/api/invite-links/preview', { token }, this.silent);
  }

  joinByInviteLink(token: string): Observable<Workspace> {
    return this.http.post<Workspace>('/api/invite-links/join', { token }, this.silent);
  }

  usage(ref: string): Observable<UsageSummary> {
    return this.http.get<UsageSummary>(`/api/workspaces/${enc(ref)}/usage`, this.silent);
  }

  /** A period's usage by product, member, meter and day (this period without `period`). */
  usageBreakdown(ref: string, period?: string): Observable<UsageBreakdown> {
    return this.http.get<UsageBreakdown>(`/api/workspaces/${enc(ref)}/usage/breakdown`, {
      ...this.silent,
      params: period ? { period } : {},
    });
  }

  /** The workspace's activity log, newest first (Owners and Admins). */
  activity(ref: string, cursor?: string): Observable<Page<ActivityEntry>> {
    return this.http.get<Page<ActivityEntry>>(`/api/workspaces/${enc(ref)}/activity`, {
      ...this.silent,
      params: { ...(cursor && { cursor }) },
    });
  }

  /** The usage records of a period as CSV (this period without `period`). */
  exportUsage(ref: string, period?: string): Observable<HttpResponse<Blob>> {
    return this.http.get(`/api/workspaces/${enc(ref)}/usage/export`, {
      params: period ? { period } : {},
      observe: 'response',
      responseType: 'blob',
    });
  }

  entitlements(ref: string): Observable<Entitlements> {
    return this.http.get<Entitlements>(`/api/workspaces/${enc(ref)}/entitlements`, this.silent);
  }

  pricing(): Observable<Pricing> {
    return this.http.get<Pricing>('/api/billing/pricing', this.silent);
  }

  billing(ref: string): Observable<Billing> {
    return this.http.get<Billing>(`/api/workspaces/${enc(ref)}/billing`, this.silent);
  }

  /** The workspace's latest invoices, newest first, and who they are for (Owners and Admins). */
  invoices(ref: string): Observable<{ invoices: Invoice[]; customer?: BillingCustomer | null }> {
    return this.http.get<{ invoices: Invoice[]; customer?: BillingCustomer | null }>(
      `/api/workspaces/${enc(ref)}/billing/invoices`,
      this.silent
    );
  }

  upcomingInvoice(ref: string): Observable<UpcomingInvoice> {
    return this.http.get<UpcomingInvoice>(
      `/api/workspaces/${enc(ref)}/billing/upcoming-invoice`,
      this.silent
    );
  }

  /** Starts Stripe Checkout; the answer's `url` is Stripe's page. */
  checkout(
    ref: string,
    body: (
      | { product: string; tier: string; interval: string }
      | { lookupKey: string; catalogRevision: string }
    ) & { seats?: number; appProduct?: string | null; return?: string | null }
  ): Observable<{ url: string }> {
    return this.http.post<{ url: string }>(
      `/api/workspaces/${enc(ref)}/billing/checkout`,
      body,
      this.silent
    );
  }

  previewPlanChange(ref: string, plan: PlanRequest | OfferRequest): Observable<PlanChangePreview> {
    return this.http.post<PlanChangePreview>(
      `/api/workspaces/${enc(ref)}/billing/changes/preview`,
      plan,
      this.silent
    );
  }

  changePlan(
    ref: string,
    plan: PlanRequest | OfferRequest,
    previewRevision: string
  ): Observable<Billing> {
    return this.http.post<Billing>(
      `/api/workspaces/${enc(ref)}/billing/changes`,
      { ...plan, previewRevision },
      this.silent
    );
  }

  discardPendingChange(ref: string): Observable<Billing> {
    return this.http.delete<Billing>(
      `/api/workspaces/${enc(ref)}/billing/changes/pending`,
      this.silent
    );
  }

  cancelSubscription(ref: string): Observable<Billing> {
    return this.http.post<Billing>(`/api/workspaces/${enc(ref)}/billing/cancel`, null, this.silent);
  }

  resumeSubscription(ref: string): Observable<Billing> {
    return this.http.post<Billing>(`/api/workspaces/${enc(ref)}/billing/resume`, null, this.silent);
  }

  setOnDemand(ref: string, enabled: boolean, spendLimitUsd: number): Observable<Billing> {
    return this.http.put<Billing>(
      `/api/workspaces/${enc(ref)}/billing/on-demand`,
      { enabled, spendLimitUsd },
      this.silent
    );
  }

  buyCredit(ref: string, pack: string): Observable<{ url: string }> {
    return this.http.post<{ url: string }>(
      `/api/workspaces/${enc(ref)}/billing/credit`,
      { pack },
      this.silent
    );
  }

  portal(ref: string): Observable<{ url: string }> {
    return this.http.post<{ url: string }>(
      `/api/workspaces/${enc(ref)}/billing/portal`,
      null,
      this.silent
    );
  }

  grantDevCredit(ref: string, amountUsd: number): Observable<{ creditUsd: string }> {
    return this.http.post<{ creditUsd: string }>(`/api/workspaces/${enc(ref)}/dev/credit`, {
      amountUsd,
    });
  }
}

function enc(value: string): string {
  return encodeURIComponent(value);
}
