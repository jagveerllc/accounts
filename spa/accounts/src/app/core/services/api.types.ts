/** Types of the account-center API (`/api`). See docs/api.md. */

export type WorkspaceKind = 'personal' | 'team';
export type WorkspaceRole = 'owner' | 'admin' | 'member' | 'viewer';
export type InvitationStatus = 'pending' | 'accepted' | 'revoked' | 'expired';

export interface ScopeDescription {
  scope: string;
  label: string;
  detail?: string | null;
  warning?: 'publish' | 'share-views' | null;
}

export interface ConnectionRequest {
  clientName: string;
  /** Stable instance key. Product-specific scope names retain the canonical product ID. */
  product: string;
  productId?: string;
  scopeGuide?: ScopeDescription[];
  redirectHost: string;
  redirectUri: string;
  resource: string;
  scopes: string[];
  workspaces: (Pick<Workspace, 'id' | 'slug' | 'name' | 'kind' | 'role'> & {
    allowedScopes: string[];
  })[];
}

export type ConnectionDecision =
  { approve: false } | { approve: true; workspaceId: string; scopes: string[] };

export interface AppConnection {
  id: string;
  clientName: string;
  /** Stable instance key. Product-specific scope names retain the canonical product ID. */
  product: string;
  productId?: string;
  scopeGuide?: ScopeDescription[];
  workspaceId: string;
  workspaceName: string;
  scopes: string[];
  /** Granted, but not allowed by the person's current role or plan: unavailable until they are again. */
  pausedScopes?: string[];
  createdAt: string;
  expiresAt: string;
}

export const ROLES: readonly WorkspaceRole[] = ['owner', 'admin', 'member', 'viewer'];

export const ROLE_LABELS: Record<WorkspaceRole, string> = {
  owner: 'Owner',
  admin: 'Admin',
  member: 'Member',
  viewer: 'Viewer',
};

export const ROLE_DESCRIPTIONS: Record<WorkspaceRole, string> = {
  owner: 'Everything, including billing, deleting the workspace and transferring ownership.',
  admin: 'Manages members, invitations, roles below Owner, and workspace settings.',
  member: 'Uses the products, and creates and edits content.',
  viewer: "Reads the workspace's content. Doesn't take a seat.",
};

export interface WorkspacePermissions {
  canRename: boolean;
  canManageMembers: boolean;
  canDelete: boolean;
  canTransferOwnership: boolean;
  canLeave: boolean;
  /** Owners of a Team: which email domains may join it (docs/api.md, "Joining a Team"). */
  canManageEmailDomains?: boolean;
}

export interface Workspace {
  id: string;
  /** Its address: the handle, or something random until a person chose theirs. */
  slug: string;
  name: string;
  kind: WorkspaceKind;
  role: WorkspaceRole;
  /** People in the workspace. */
  memberCount: number;
  /** The products' agents in the Team; they count against the members limit too. */
  agentCount: number;
  createdAt: string;
  permissions: WorkspacePermissions;
}

export interface Me {
  /** Instance admission and access decisions, independent of workspace ownership. */
  operator?: boolean;
  accessDelegated?: boolean;
  invitationConsent?: 'blocked' | 'requested';
  /** An app lets people in one by one, or this person decides who gets in. */
  appAccess?: boolean;
  id: string;
  sub: string;
  email: string;
  emailVerified: boolean;
  name: string;
  username: string | null;
  /** Null until the person chose one (`/welcome`). */
  handle: string | null;
  workspaces: Workspace[];
}

/** A workspace that deleting the account deletes or leaves. */
export interface AccountDeletionWorkspace {
  id: string;
  slug: string;
  name: string;
  kind: 'personal' | 'team';
  role: WorkspaceRole;
  /** Prepaid credit the deleted workspace still has (it is forfeited), or null. */
  creditUsd: string | null;
}

export interface AccountDeletionBlocker {
  code: 'sole-owner' | 'subscription-active' | string;
  workspaceId: string;
  workspaceSlug: string;
  workspaceName: string;
  message: string;
}

/** `GET /api/account/deletion`: what deleting the account would do now. */
export interface AccountDeletionPreview {
  canDelete: boolean;
  recentSignInRequired: boolean;
  /** What to type to confirm (the account's email). */
  confirmation: string;
  deleted: AccountDeletionWorkspace[];
  left: AccountDeletionWorkspace[];
  blockers: AccountDeletionBlocker[];
}

/** Usage alert thresholds, in percent: of the included usage, and of the on-demand spend limit. */
export interface UsageAlertPreferences {
  includedUsage: number[];
  spendLimit: number[];
  /** The thresholds there are to choose from. */
  thresholds: number[];
}

/** How often someone gets a summary from each app. */
export type DigestFrequency = 'off' | 'weekly' | 'daily';

/** `GET /api/account/notifications`: what the person is emailed about, for every app. */
export interface NotificationPreferences {
  /** Messages from the apps about something that concerns them. */
  activity: boolean;
  digest: DigestFrequency;
  usageAlerts: UsageAlertPreferences;
}

export interface Member {
  accountId: string;
  name: string;
  email: string;
  role: WorkspaceRole;
  billable: boolean;
  joinedAt: string;
  isYou: boolean;
  /** Last sign-in (any product) or account-center visit; only Owners and Admins get it. */
  lastActiveAt?: string | null;
}

/** An agent is a Member (takes a seat) or a Viewer, never an Owner or Admin. */
export type AgentRole = Extract<WorkspaceRole, 'member' | 'viewer'>;

export const AGENT_ROLES: readonly AgentRole[] = ['member', 'viewer'];

/**
 * A product's agent in a Team. Only the product adds agents; Owners and Admins change their role and remove them.
 * `createdByName` and `createdByEmail` are empty once the person who added it isn't a member any more.
 */
export interface Agent {
  id: string;
  product: string;
  productName: string;
  name: string;
  role: AgentRole;
  billable: boolean;
  createdByName: string;
  createdByEmail: string;
  createdAt: string;
}

export interface Invitation {
  id: string;
  email: string;
  role: WorkspaceRole;
  status: InvitationStatus;
  invitedBy: string;
  createdAt: string;
  expiresAt: string;
  /** When it was last sent again, or null. */
  lastSentAt: string | null;
}

export interface CreatedInvitation {
  invitation: Invitation;
  acceptUrl: string;
  emailSent: boolean;
}

export interface InvitationPreview {
  workspaceName: string;
  workspaceKind: WorkspaceKind;
  role: WorkspaceRole;
  invitedBy: string;
  emailHint: string;
  status: InvitationStatus;
  expiresAt: string;
}

// --- Joining a Team (docs/api.md, "Joining a Team") ---

export type InviteLinkRole = Extract<WorkspaceRole, 'member' | 'viewer'>;
export type InviteLinkStatus = 'active' | 'expired' | 'usedUp' | 'revoked';

export interface InviteLink {
  id: string;
  role: InviteLinkRole;
  status: InviteLinkStatus;
  createdBy: string;
  createdAt: string;
  expiresAt: string;
  maxUses: number;
  /** People who joined with it since it was created or last renewed. */
  useCount: number;
  lastUsedAt: string | null;
  renewedAt: string | null;
}

/** A new or renewed link: `url` is shown this once (only its hash is stored). */
export interface CreatedInviteLink {
  link: InviteLink;
  url: string;
}

export interface InviteLinkPreview {
  workspaceName: string;
  role: InviteLinkRole;
  createdBy: string;
  memberCount: number;
  status: InviteLinkStatus;
  expiresAt: string;
}

export interface EmailDomain {
  domain: string;
  addedBy: string;
  createdAt: string;
}

/** A Team that allows the domain of the caller's verified email. */
export interface JoinableTeam {
  id: string;
  slug: string;
  name: string;
  memberCount: number;
  domain: string;
}

export interface ProductEntitlement {
  product: string;
  name: string;
  included: boolean;
  tier: string | null;
  features: string[];
  limits: Record<string, number | null>;
}

export interface CountWithLimit {
  count: number;
  limit: number | null;
}

export interface Entitlements {
  workspaceId: string;
  usageTier: string;
  products: ProductEntitlement[];
  members: CountWithLimit;
  seats: CountWithLimit;
  includedUsageUsd: string;
}

export interface UsagePool {
  includedUsd: string;
  includedUsedUsd: string;
  includedRemainingUsd: string;
  creditUsd: string;
  reservedUsd: string;
  availableUsd: string;
  onDemandUsd: string;
  onDemandBilledUsd: string;
  /** Null while on-demand usage is off. */
  spendLimitUsd: string | null;
  /** Nothing is sold on this server, and the included usage has no end. */
  unlimited: boolean;
  /** A team without a plan: past its credit, each member uses the included usage of their own Personal workspace. */
  membersOwn: boolean;
}

/** A meter's usage in a period (`unit` is empty and `description` null for a meter the catalog no longer has). */
export interface UsageByMeter {
  product: string;
  productName: string;
  meter: string;
  unit: string;
  description: string | null;
  quantity: number;
  records: number;
  usd: string;
}

/** One UTC day with usage (`day` is `yyyy-mm-dd`) and each product's part of it. */
export interface UsageDay {
  day: string;
  usd: string;
  byProduct: { product: string; usd: string }[];
}

/**
 * One period's usage by product, member, meter and day (`GET .../usage/breakdown?period=`). `periodEnd` bounds its
 * days; `daily` lists only days with usage.
 */
export interface UsageBreakdown {
  periodStart: string;
  periodEnd: string;
  scope: 'workspace' | 'self';
  totalUsd: string;
  byProduct: { product: string; name: string; usd: string }[];
  byMember: { accountId: string; name: string; email: string; usd: string }[];
  byMeter: UsageByMeter[];
  daily: UsageDay[];
}

export interface UsageSummary extends UsageBreakdown {
  workspaceId: string;
  pool: UsagePool;
  recent: {
    id: string;
    at: string;
    product: string;
    meter: string;
    quantity: number;
    usd: string;
    accountId: string;
    memberName: string;
  }[];
  /** Period starts that can be broken down and exported, newest first; the first is this period. */
  periods: string[];
}

// --- Activity (docs/api.md, "Activity") ---

export interface ActivityPerson {
  accountId: string;
  name: string;
  email: string;
}

export interface ActivityEntry {
  id: number;
  at: string;
  action: string;
  actor: ActivityPerson | null;
  actorProduct: string | null;
  target: ActivityPerson | null;
  subject: string | null;
  product: string | null;
  from: string | null;
  to: string | null;
}

// --- Billing (docs/api.md, "Billing") ---

export type BillingInterval = 'monthly' | 'yearly';
export type PaidTier = string;
export type SubscriptionStatus =
  | 'none'
  | 'incomplete'
  | 'incomplete_expired'
  | 'trialing'
  | 'active'
  | 'past_due'
  | 'unpaid'
  | 'canceled'
  | 'paused';

export interface PlanPrice {
  lookupKey: string;
  name: string;
  version: number;
  workspaceKind: WorkspaceKind;
  /** The tier or profile it gives in each product it covers. Empty for an add-on. */
  profiles: Record<string, string>;
  /** An offer the operator put together, instead of one product's plan or All Apps. */
  custom: boolean;
  addOn: boolean;
  /** The lookup keys an add-on goes with. */
  compatibleWith: string[];
  /** What an add-on adds, by `product.limit`. */
  limitIncreases: Record<string, number>;
  /** No longer sold; subscriptions that have it keep it. */
  retired: boolean;
  /** A product key, or `all-apps`. */
  product: string;
  productName: string;
  tier: PaidTier;
  interval: BillingInterval;
  perSeat: boolean;
  /** Stripe's price per seat (Team) or flat (Pro) per interval, in major units ("30.00"); null when Stripe has none. */
  unitAmount: string | null;
  currency: string;
  includedUsageUsd: string;
  available: boolean;
}

export interface CreditPackPrice {
  key: string;
  creditUsd: string;
  price: string | null;
  currency: string;
  available: boolean;
}

export interface Pricing {
  catalogRevision: string;
  enabled: boolean;
  currency: string;
  contactUrl: string | null;
  products: { key: string; name: string }[];
  plans: PlanPrice[];
  creditPacks: CreditPackPrice[];
}

export interface PlanItem {
  lookupKey: string;
  product: string;
  productName: string;
  tier: PaidTier;
  interval: BillingInterval;
  quantity: number;
  unitAmount: string | null;
  includedUsageUsd: string;
}

export interface Plan {
  /** "Team · Chaox · Monthly". */
  label: string;
  tier: PaidTier;
  allApps: boolean;
  /** Products covered (every product for All Apps). */
  products: string[];
  interval: BillingInterval;
  seats: number;
  items: PlanItem[];
  includedUsageUsd: string;
}

export interface Subscription {
  status: SubscriptionStatus;
  entitled: boolean;
  plan: Plan | null;
  currentPeriodStart: string | null;
  currentPeriodEnd: string | null;
  cancelAtPeriodEnd: boolean;
  pastDue: boolean;
  graceEndsAt: string | null;
  pending: Plan | null;
  pendingEffectiveAt: string | null;
  retained: Plan | null;
  retainedUntil: string | null;
  /**
   * The plan has ended and the workspace is on Free: it was set to cancel and its period end has passed (`status` stays
   * Stripe's until its deletion event arrives), or Stripe ended it. It can't be resumed; a new checkout subscribes again.
   */
  ended: boolean;
  /** When it ended (the period end, or Stripe's `ended_at`); null while it runs. */
  endedAt: string | null;
}

/** A second subscription for one workspace (two checkouts at once). It's refunded, then cancelled; failures are retried. */
export interface DuplicateSubscription {
  subscriptionId: string;
  detectedAt: string;
  status: 'pending' | 'cancelled';
  refunded: boolean;
  canceledAt: string | null;
}

export interface Billing {
  workspaceId: string;
  kind: WorkspaceKind;
  enabled: boolean;
  /** The paid tier this workspace can buy. */
  tier: PaidTier;
  permissions: {
    canManage: boolean;
    canAddSeats: boolean;
    canBuyCredit: boolean;
    canSetSpendLimit: boolean;
    canViewInvoices: boolean;
  };
  subscription: Subscription | null;
  onDemand: { available: boolean; enabled: boolean; spendLimitUsd: string; billedUsd: string };
  creditUsd: string;
  /** What the workspace includes each period, on Free too. */
  includedUsageUsd: string;
  billableMembers: number;
  hasCustomer: boolean;
  contactUrl: string | null;
  /** A second subscription: shown while it is being refunded and cancelled, and for 30 days after. */
  duplicateSubscription: DuplicateSubscription | null;
}

/** A requested plan: products (or `['all-apps']`), interval and seats (Team). */
export interface PlanRequest {
  products: string[];
  interval: BillingInterval;
  seats?: number;
}

/** A replacement set of prices. No product or tier inference, even for a one-item bundle. */
export interface OfferRequest {
  lookupKeys: string[];
  catalogRevision: string;
  interval: BillingInterval;
  seats?: number;
}

export interface PlanChangePreview {
  /** `now` (prorated, charged at once), `renewal` (at the period end) or `none`. */
  when: 'now' | 'renewal' | 'none';
  target: Plan | null;
  amountDueNow: string | null;
  proration: string | null;
  previewRevision: string;
  nextInvoice: string | null;
  currency: string;
  effectiveAt: string | null;
}

export interface Invoice {
  id: string;
  number: string | null;
  status: 'open' | 'paid' | 'uncollectible' | 'void' | string;
  total: string;
  amountDue: string;
  amountPaid: string;
  currency: string;
  created: string;
  hostedUrl: string | null;
  pdfUrl: string | null;
}

/** Who the workspace's invoices and receipts are for: the Stripe customer's billing name and email. */
export interface BillingCustomer {
  name: string | null;
  email: string | null;
}

export interface UpcomingInvoice {
  exists: boolean;
  amountDue: string | null;
  currency: string;
  nextPaymentAt: string | null;
  lines: { description: string; amount: string; proration: boolean }[];
}
