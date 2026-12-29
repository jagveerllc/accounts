import { HttpClient } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { inlineErrors } from '@jagveerllc/platform/http';
import { Page } from '@jagveerllc/platform/lists';
import { Observable } from 'rxjs';
import { keyLabel } from '../format';
import { ProductInfo } from '../config/app-config';

/** The person or Team that published a reported item. */
export interface CaseAuthor {
  workspaceId: string;
  name: string;
  kind: 'personal' | 'team';
  slug: string;
}

/** One reported item. A profile belongs to every app: its `product` is `accounts`. */
export interface CaseSummary {
  id: string;
  product: string;
  kind: string;
  summary: string | null;
  state: 'open' | 'appealed' | 'closed';
  hidden: boolean;
  /** Someone called it unsafe, illegal or malware, or reports hid it, and nobody has decided since. */
  urgent: boolean;
  reports: number;
  openedAt: string;
  closedAt: string | null;
  author: CaseAuthor;
}

export interface CaseReport {
  id: string;
  reporterName: string;
  product: string;
  category: string;
  reason: string | null;
  createdAt: string;
  /** No moderator has decided since. */
  waiting: boolean;
}

export interface CaseDecision {
  id: number;
  hidden: boolean;
  reason: string | null;
  /** Null when it was hidden because several people reported it. */
  moderator: string | null;
  decidedAt: string;
  appeal: { name: string; text: string; createdAt: string } | null;
}

/** Everything a moderator needs to decide. The texts and pictures come from people: only ever shown as text and images. */
export interface ModerationCase extends Omit<CaseSummary, 'reports' | 'summary'> {
  itemId: string;
  /** Which copy of the item this is. A decision names it. */
  version: string;
  /** Null, like the texts, once the copy is deleted: 90 days after the case closed. */
  url: string | null;
  title: string | null;
  text: string | null;
  context: string | null;
  images: { type: string; data: string }[];
  /** The moderator's own content, or their Team's. */
  own: boolean;
  /** False for their own while another moderator could decide. */
  canDecide: boolean;
  identityDelegated?: boolean;
  accessDelegated?: boolean;
  /** The author is suspended. */
  authorHidden: boolean;
  reports: CaseReport[];
  decisions: CaseDecision[];
  otherCases: CaseSummary[];
}

/** A decision about something the signed-in person or their Team published. */
export interface ContentDecision {
  id: number;
  product: string;
  kind: string;
  url: string | null;
  summary: string | null;
  /** The Team that published it. Null for the person's own. */
  team: string | null;
  hidden: boolean;
  reason: string | null;
  /** Hidden because several people reported it: no moderator has looked yet. */
  automatic: boolean;
  decidedAt: string;
  /** Set while the person can ask for another look. */
  appealUntil: string | null;
  appealText: string | null;
  appealedAt: string | null;
}

/** "Caxadia post", "Profile". Apps name their own kinds of items. */
export function itemLabel(
  item: { product: string; kind: string },
  products: ProductInfo[]
): string {
  const product = products.find((p) => p.key === item.product)?.name;
  return product ? `${product} ${keyLabel(item.kind).toLowerCase()}` : keyLabel(item.kind);
}

/** Reports and what came of them (docs/api.md, "Reports"). The pages show their errors themselves. */
@Injectable({ providedIn: 'root' })
export class ModerationApi {
  private readonly http = inject(HttpClient);
  private readonly silent = inlineErrors();

  cases(closed: boolean, cursor?: string): Observable<Page<CaseSummary>> {
    return this.http.get<Page<CaseSummary>>('/api/moderation/cases', {
      ...this.silent,
      params: { closed, ...(cursor && { cursor }) },
    });
  }

  case(id: string): Observable<ModerationCase> {
    return this.http.get<ModerationCase>(
      `/api/moderation/cases/${encodeURIComponent(id)}`,
      this.silent
    );
  }

  /** @param version The copy the moderator looked at. `case-changed` when a newer one was reported since. */
  decide(id: string, version: string, hidden: boolean, reason: string): Observable<ModerationCase> {
    return this.http.put<ModerationCase>(
      `/api/moderation/cases/${encodeURIComponent(id)}`,
      { version, hidden, reason },
      this.silent
    );
  }

  /** Suspends a person or a Team in every app, or ends that. */
  decideProfile(workspaceId: string, hidden: boolean, reason: string): Observable<ModerationCase> {
    return this.http.put<ModerationCase>(
      `/api/moderation/profiles/${encodeURIComponent(workspaceId)}`,
      { hidden, reason },
      this.silent
    );
  }

  decisions(cursor?: string): Observable<Page<ContentDecision>> {
    return this.http.get<Page<ContentDecision>>('/api/decisions', {
      ...this.silent,
      params: { ...(cursor && { cursor }) },
    });
  }

  appeal(decisionId: number, text: string): Observable<void> {
    return this.http.post<void>(`/api/decisions/${decisionId}/appeal`, { text }, this.silent);
  }
}
