/** The pages of a workspace that an app or a site can open without naming the workspace (saas-design.md 12.6). */
export const ENTRY_POINTS = [
  { page: 'overview', title: 'Overview' },
  { page: 'members', title: 'Members' },
  { page: 'plans', title: 'Plans' },
  { page: 'billing', title: 'Billing' },
  { page: 'usage', title: 'Usage' },
] as const;

/** What the instance can open for people who come without asking for a page (`Navigation:LandingPage`). */
export const LANDING_PAGES = [
  'overview',
  'members',
  'plans',
  'billing',
  'usage',
  'settings',
] as const;
