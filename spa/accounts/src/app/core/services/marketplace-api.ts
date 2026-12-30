import { HttpClient } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { Observable } from 'rxjs';
import { inlineErrors } from '@jagveerllc/platform/http';

export interface CreatorProgram {
  terms: string;
  termsUrl: string;
  policy: {
    basisPoints: number;
    minimumCents: number;
    maximumCents: number;
    payoutCents: number;
    holdDays: number;
    refundDays: number;
    revision: number;
  };
  application: {
    status: 'pending' | 'approved' | 'declined' | 'suspended';
    terms: string;
    reason: string | null;
    revision: number;
    submittedAt: string;
  } | null;
}

export interface SellerApplication {
  terms: string;
  termsUrl: string;
  policyRevision: number;
  country: 'US';
  adult: boolean;
  acceptsTerms: boolean;
  ownsRights: boolean;
  description: string;
  revision: number;
}

export interface MarketplaceOffer {
  artifactType?: MarketplaceOrder['artifact_type'];
  termsVersion?: string | null;
  license?: string | null;
  id: string;
  label: string;
  kind: string;
  product: string;
  resource: string;
  amount: number;
  fee: number;
  revision: number;
  currency: string;
}

export interface OrderSupportRequest {
  reason: 'delivery' | 'purchase' | 'appeal' | 'details';
  message: string;
  revision: number;
}

export interface MarketplaceOrder {
  creator?: boolean;
  support_notice?: 'open' | 'closed' | null;
  support?: {
    status: 'open' | 'escalated' | 'resolved' | 'appealed' | 'final';
    can_add_details?: boolean;
    revision: number;
    due_at: string | null;
    response: string | null;
    reason: string;
  } | null;
  product?: string;
  resource?: string;
  tax?: number | null;
  processing_fee?: number | null;
  platform_fee?: number | null;
  balance_currency?: string | null;
  refund_requested_at?: string | null;
  refund_status?:
    | 'available'
    | 'requested'
    | 'pending'
    | 'disputed'
    | 'reopened'
    | 'resolved'
    | 'refunded'
    | 'chargeback'
    | 'reconciled'
    | null;
  refund_guaranteed?: boolean | null;
  remedy_total?: number | null;
  refund_days?: number;
  license?: string | null;
  terms_version?: string | null;
  artifact_type?: 'game' | 'story' | 'poem' | 'image' | 'track' | null;
  version?: string | null;
  revision?: number;
  id: string;
  label: string;
  kind: string;
  buyer: boolean;
  closed: boolean;
  recurring: boolean;
  /** A membership that the buyer has cancelled. It runs until `valid_until`. */
  ending?: boolean | null;
  receipt?: string;
  paid_at?: string;
  entitled: boolean | null;
  gross: number | null;
  payable: number;
  transferred: number;
  refunded: number;
  review: boolean;
  release_at: string;
  currency: string;
  valid_until: string | null;
}

/** A creator's sales or tips of one month, split by where sales tax was collected. Amounts are in minor units. */
export interface SellerMonth {
  month: string;
  kind: 'sale' | 'tip';
  /** Such as `US-WA`; null where no tax was due. */
  region: string | null;
  currency: string;
  payments: number;
  net: number;
  tax: number;
  returned: number;
  share: number;
}

export interface MarketplaceStore {
  /** Stripe's test mode: nobody pays real money. */
  test?: boolean;
  creatorProgram?: CreatorProgram | null;
  countries: string[];
  creator: boolean;
  payoutStatus?: 'not-started' | 'needs-attention' | 'ready' | 'unavailable' | 'suspended' | null;
  offers: MarketplaceOffer[];
  /** What the person paid for, newest first. {@link MarketplaceApi.purchases} has the ones after these. */
  purchases: MarketplaceOrder[];
  /** What they pay for again and again: one entry each, with its latest payment. */
  memberships: MarketplaceOrder[];
  /** What others paid them for. */
  sales: MarketplaceOrder[];
  publishableKey: string;
  refundDays: number;
  acceptOrders: boolean;
}

export type OrderAction = 'cancel' | 'refund-request';

/** Why a payment is held. `pending` ends by itself; an operator decides the others. */
export type HoldReason =
  | 'pending'
  | 'recovery'
  | 'rounding'
  | 'overlap'
  | 'country'
  | 'refused'
  | 'refund-and-dispute'
  | 'partial-dispute'
  | 'partial-refund';

export interface HeldPayment {
  label: string;
  reason: HoldReason;
  currency: string;
  gross: number;
  refunded: number;
  disputed: number;
  creatorShare: number;
  writtenOff?: number;
  transferred: number;
  /** Goes with the decision, which is refused if the payment has changed since. */
  revision: number;
}

export interface ReviewEntry {
  kind: 'event' | 'movement' | 'payment' | 'checkout' | 'seller' | 'refund-request';
  reference: string;
  order_id: string | null;
  attempts: number;
  since: string;
  payment?: HeldPayment | null;
}

export interface MarketplaceReview {
  queue: ReviewEntry[];
  requests: {
    seq: number;
    created_at: string;
    actor: string;
    action: string;
    reference: string;
    note?: string | null;
  }[];
  orders: { id: string; label: string; charge: string | null; review: boolean; closed: boolean }[];
}

const base = '/api/marketplace';
/** How many purchases the server answers with at once. A shorter page is the last one. */
export const PURCHASES_PAGE = 50;
const operator = `${base}/operator`;

/** Creator sales (docs/marketplace.md). Every page that calls this shows its errors itself. */
@Injectable({ providedIn: 'root' })
export class MarketplaceApi {
  private readonly http = inject(HttpClient);
  private readonly silent = inlineErrors();

  store(): Observable<MarketplaceStore> {
    return this.http.get<MarketplaceStore>(base, this.silent);
  }

  apply(application: SellerApplication): Observable<unknown> {
    return this.post(base + '/apply', application);
  }

  /** The purchases after the one with this receipt, {@link PURCHASES_PAGE} at a time. */
  purchases(after: string): Observable<MarketplaceOrder[]> {
    return this.http.get<MarketplaceOrder[]>(`${base}/purchases`, {
      ...this.silent,
      params: { after },
    });
  }

  /** A link to Stripe's receipt of one payment. It ends after some weeks, so it is never kept. */
  receipt(receipt: string): Observable<{ url: string }> {
    return this.http.get<{ url: string }>(`${base}/receipts/${enc(receipt)}`, this.silent);
  }

  /** One order of the buyer with its payments, newest first. It has a row without one while it isn't paid. */
  order(id: string): Observable<MarketplaceOrder[]> {
    return this.http.get<MarketplaceOrder[]>(`${base}/orders/${enc(id)}`, this.silent);
  }

  checkout(attempt: string, offer: MarketplaceOffer): Observable<{ url: string }> {
    return this.post(`${base}/checkout`, {
      attempt,
      offer: offer.id,
      revision: offer.revision,
      ...(offer.termsVersion && { termsVersion: offer.termsVersion, adult: true, country: 'US' }),
    });
  }

  act(order: string, action: OrderAction, receipt?: string): Observable<unknown> {
    const query = action === 'refund-request' && receipt ? `?receipt=${enc(receipt)}` : '';
    return this.post(`${base}/orders/${enc(order)}/${action}${query}`);
  }

  requestSupport(order: string, request: OrderSupportRequest): Observable<unknown> {
    return this.post(`${base}/orders/${enc(order)}/support`, request);
  }

  enroll(country: string): Observable<unknown> {
    return this.post(`${base}/enroll`, { country });
  }

  /** A session for Stripe's embedded account pages. */
  accountSession(): Observable<{ clientSecret: string }> {
    return this.post(`${base}/session`);
  }

  dashboard(): Observable<{ url: string }> {
    return this.post(`${base}/dashboard`);
  }

  statement(): Observable<SellerMonth[]> {
    return this.http.get<SellerMonth[]>(`${base}/statement`, this.silent);
  }

  /** What waits for an operator, with the recent orders and the audit log. */
  review(): Observable<MarketplaceReview> {
    return this.http.get<MarketplaceReview>(operator, this.silent);
  }

  resolveRefund(reference: string, reason: string): Observable<unknown> {
    return this.post(`${operator}/refund-requests/${enc(reference)}/resolve`, { reason });
  }

  retryEvent(id: string): Observable<unknown> {
    return this.post(`${operator}/events/${enc(id)}/retry`);
  }

  /** Looks an unconfirmed transfer up in Stripe. Not found: it never happened, and its payment is held. */
  checkMovement(id: string): Observable<{ found: boolean }> {
    return this.post(`${operator}/moves/${enc(id)}/check`);
  }

  confirmMovement(id: string, providerId: string): Observable<unknown> {
    return this.post(`${operator}/moves/${enc(id)}/confirm`, { providerId });
  }

  recoverCheckout(order: string, providerId: string): Observable<unknown> {
    return this.post(`${operator}/orders/${enc(order)}/recover`, { providerId });
  }

  /** Settles a held payment at its current amounts, or refunds the buyer what is left of it. */
  decide(
    charge: string,
    decision: 'release' | 'refund',
    revision: number,
    reason: string
  ): Observable<unknown> {
    return this.post(`${operator}/payments/${enc(charge)}/${decision}`, { revision, reason });
  }

  private post<T>(path: string, body: object = {}): Observable<T> {
    return this.http.post<T>(path, body, this.silent);
  }
}

function enc(value: string): string {
  return encodeURIComponent(value);
}
