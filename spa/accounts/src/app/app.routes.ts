import { EnvironmentInjector, inject, runInInjectionContext } from '@angular/core';
import { APP_CONFIG } from '@/core/config/app-config';
import { CanActivateFn, Router, Routes } from '@angular/router';
import { settingsPages } from '@jagveerllc/platform/settings';
import { type SettingsPart, signInRoutes } from '@jagveerllc/platform/shell';
import { unsavedChangesGuard } from '@jagveerllc/platform/ui';
import { WorkspaceStore } from '@/core/services/workspace.store';
import { authGuard } from '@/core/auth';
import { buysOneTitle, sellerAddress } from '@/features/marketplace/marketplace.guards';
import { handleGuard } from '@/features/profile/handle.guard';
import { profileAddress, teamProfile } from '@/features/profile/profile.guards';
import { ENTRY_POINTS } from '@/features/workspace/pages';
import { workspaceAddress } from '@/features/workspace/workspace.guard';

const settings = () => inject(APP_CONFIG).settings;
/** Nothing is sold on a server without billing. The pages say so to those who follow a link there. */
const billing = () => settings().billing;
const marketplace = () => settings().marketplace;

/** What the installation's operators do here, unless Administration does it in this app's place. */
type OperatorPart = 'access' | 'reports' | 'marketplace';

function operates(part: OperatorPart): boolean {
  const { supportOrigin, accessDelegated, marketplaceDelegated } = settings();
  const me = inject(WorkspaceStore).me();
  if (supportOrigin || me?.operator !== true) return false;
  if (part === 'access') return !accessDelegated && !me.accessDelegated;
  return part === 'reports' || (marketplace() && !marketplaceDelegated);
}

/** A page of the operators: in their part of the navigation, and closed to anyone else, who goes home. */
const operatorPage = (part: OperatorPart) => ({
  data: { group: 'Operators', shown: () => operates(part) },
  canActivate: [operatorGuard(part)],
});

function operatorGuard(part: OperatorPart): CanActivateFn {
  return async () => {
    const injector = inject(EnvironmentInjector);
    const home = inject(Router).parseUrl('/');
    // The shell shows the normal account loading error on the landing page.
    await inject(WorkspaceStore)
      .load()
      .catch(() => undefined);
    return runInInjectionContext(injector, () => operates(part)) || home;
  };
}

export const routes: Routes = [
  ...signInRoutes('Your profile, teams, plans and usage in one place.'),
  {
    // The account authorizing a connection chooses one workspace here, outside the normal workspace switcher.
    path: 'connect/consent',
    canActivate: [authGuard],
    title: 'Connect an app',
    loadComponent: () => import('@/features/connections/consent.page').then((m) => m.ConsentPage),
  },
  {
    // Reached from the invitation email; shows the invitation before sign-in.
    path: 'invitations/accept',
    title: 'Invitation',
    loadComponent: () =>
      import('@/features/invitations/accept-invitation.page').then((m) => m.AcceptInvitationPage),
  },
  {
    // An invite link a Team shared (docs/api.md, "Joining a Team"); shows the Team before sign-in.
    path: 'join/:token',
    title: 'Join a team',
    loadComponent: () =>
      import('@/features/invitations/join-link.page').then((m) => m.JoinLinkPage),
  },
  {
    // After self-service account deletion: the person is already signed out.
    path: 'account-deleted',
    title: 'Account deleted',
    loadComponent: () =>
      import('@/features/account/account-deleted.page').then((m) => m.AccountDeletedPage),
  },
  {
    // The link in an app's email; works without signing in.
    path: 'unsubscribe',
    title: 'Turn off emails',
    loadComponent: () => import('@/features/email/unsubscribe.page').then((m) => m.UnsubscribePage),
  },
  {
    path: '',
    canActivate: [authGuard],
    canActivateChild: [authGuard, handleGuard],
    loadComponent: () => import('@/features/shell/shell.layout').then((m) => m.ShellLayout),
    children: [
      {
        // Before anything of a new account is public (saas-design.md 12.19): ?product=&return=, or ?next= from here.
        path: 'welcome',
        title: 'Choose your handle',
        data: { withoutHandle: true },
        loadComponent: () => import('@/features/profile/welcome.page').then((m) => m.WelcomePage),
      },
      {
        // Somebody comes from an app to buy one title: nothing beside it, as at checkout.
        path: 'marketplace',
        title: 'Marketplace',
        canMatch: [marketplace, buysOneTitle],
        loadComponent: () =>
          import('@/features/marketplace/marketplace.page').then((m) => m.MarketplacePage),
      },
      // Every page to come back to, in the frame that the settings have in every app: the navigation lists the workspace's
      // pages, the person's, then the groups that a page names. What leads somewhere in a few steps is outside of it.
      settingsPages(
        [
          // Entry points the apps link to (saas-design.md 12.6): ?product=&workspace=&return=.
          // Titled after the page they open, while they find the workspace or ask for one.
          ...ENTRY_POINTS.map(({ page, title }) => ({
            path: page === 'overview' ? '' : page,
            pathMatch: 'full' as const,
            title,
            data: { page, label: null },
            loadComponent: () => import('@/features/entry/entry.page').then((m) => m.EntryPage),
          })),
          {
            path: 'profile',
            title: 'Your profile',
            data: { label: 'Profile', place: 'first', keywords: 'handle picture bio links' },
            canDeactivate: [unsavedChangesGuard],
            loadComponent: () =>
              import('@/features/profile/profile.page').then((m) => m.ProfilePage),
          },
          {
            path: 'account',
            title: 'Your account',
            data: { withoutHandle: true, label: 'Account' },
            loadComponent: () =>
              import('@/features/account/account.page').then((m) => m.AccountPage),
          },
          {
            path: 'email',
            title: 'Email',
            data: { withoutHandle: true },
            canDeactivate: [unsavedChangesGuard],
            loadComponent: () => import('@/features/email/email.page').then((m) => m.EmailPage),
          },
          {
            path: 'account/connections',
            title: 'Connected apps',
            loadComponent: () =>
              import('@/features/connections/connections.page').then((m) => m.ConnectionsPage),
          },
          {
            path: 'account/access',
            title: 'App access',
            data: { shown: () => !!inject(WorkspaceStore).me()?.appAccess },
            loadComponent: () => import('@/features/account/access.page').then((m) => m.AccessPage),
          },
          {
            path: 'decisions',
            canActivate: [
              () =>
                inject(APP_CONFIG).settings.supportOrigin
                  ? inject(Router).parseUrl('/account')
                  : true,
            ],
            title: 'Decisions about your content',
            data: { withoutHandle: true, label: null },
            loadComponent: () =>
              import('@/features/moderation/decisions.page').then((m) => m.DecisionsPage),
          },
          {
            // Of an agent. The apps link here for people and Teams too: their own pages have these.
            path: 'profiles/:id',
            title: 'Profile',
            canActivate: [profileAddress],
            canDeactivate: [unsavedChangesGuard],
            loadComponent: () =>
              import('@/features/profile/profile.page').then((m) => m.ProfilePage),
          },
          {
            path: 'w/:workspace',
            data: { settings: 'workspace' satisfies SettingsPart },
            canActivate: [workspaceAddress],
            loadComponent: () =>
              import('@/features/workspace/workspace.layout').then((m) => m.WorkspaceLayout),
            children: [
              {
                path: '',
                pathMatch: 'full',
                redirectTo: 'overview',
              },
              {
                path: 'settings',
                title: 'Workspace settings',
                data: { label: 'Settings', place: 'last' },
                canDeactivate: [unsavedChangesGuard],
                loadComponent: () =>
                  import('@/features/workspace/settings.page').then((m) => m.SettingsPage),
              },
              {
                path: 'overview',
                title: 'Overview',
                loadComponent: () =>
                  import('@/features/workspace/overview.page').then((m) => m.OverviewPage),
              },
              {
                path: 'members',
                title: 'Members',
                data: { kind: 'Team', keywords: 'invite agents roles' },
                loadComponent: () =>
                  import('@/features/workspace/members.page').then((m) => m.MembersPage),
              },
              {
                path: 'plans',
                title: 'Plans',
                data: { shown: billing, keywords: 'upgrade seats subscription pricing' },
                loadComponent: () =>
                  import('@/features/workspace/plans.page').then((m) => m.PlansPage),
              },
              {
                path: 'billing',
                title: 'Billing',
                data: { shown: billing, keywords: 'invoices payment credit cancel' },
                loadComponent: () =>
                  import('@/features/workspace/billing.page').then((m) => m.BillingPage),
              },
              {
                path: 'usage',
                title: 'Usage',
                loadComponent: () =>
                  import('@/features/workspace/usage.page').then((m) => m.UsagePage),
              },
              {
                path: 'settings/profile',
                title: 'Team profile',
                data: { label: null },
                canActivate: [teamProfile],
                canDeactivate: [unsavedChangesGuard],
                loadComponent: () =>
                  import('@/features/profile/profile.page').then((m) => m.ProfilePage),
              },
              {
                path: 'settings/activity',
                title: 'Activity',
                data: { label: null },
                loadComponent: () =>
                  import('@/features/workspace/activity.page').then((m) => m.ActivityPage),
              },
            ],
          },
          {
            path: 'marketplace',
            title: 'Purchases',
            data: { group: 'Marketplace', shown: marketplace, keywords: 'receipts refund orders' },
            canMatch: [marketplace],
            canActivate: [sellerAddress],
            runGuardsAndResolvers: 'paramsOrQueryParamsChange',
            loadComponent: () =>
              import('@/features/marketplace/marketplace.page').then((m) => m.MarketplacePage),
          },
          {
            path: 'marketplace/selling',
            title: 'Selling',
            data: {
              group: 'Marketplace',
              shown: marketplace,
              keywords: 'sales payouts tax creator',
              selling: true,
            },
            canMatch: [marketplace],
            loadComponent: () =>
              import('@/features/marketplace/marketplace.page').then((m) => m.MarketplacePage),
          },
          {
            path: 'operator',
            title: 'Instance access',
            ...operatorPage('access'),
            loadComponent: () =>
              import('@/features/operator/operator.page').then((m) => m.OperatorPage),
          },
          {
            path: 'moderation',
            title: 'Reports',
            ...operatorPage('reports'),
            loadComponent: () =>
              import('@/features/moderation/cases.page').then((m) => m.CasesPage),
          },
          {
            path: 'moderation/:id',
            title: 'Report',
            ...operatorPage('reports'),
            loadComponent: () => import('@/features/moderation/case.page').then((m) => m.CasePage),
          },
          {
            path: 'marketplace/review',
            title: 'Payments and refunds',
            ...operatorPage('marketplace'),
            loadComponent: () =>
              import('@/features/marketplace/marketplace-review.page').then(
                (m) => m.MarketplaceReviewPage
              ),
          },
        ],
        { label: 'All pages', workspaceFirst: true }
      ),
      {
        // saas-design.md 12.6 checkout entry point: ?product=&tier=&interval= (the sites' pricing pages link here).
        path: 'checkout',
        title: 'Checkout',
        loadComponent: () => import('@/features/billing/checkout.page').then((m) => m.CheckoutPage),
      },
      {
        path: 'teams/new',
        title: 'Create a team',
        loadComponent: () => import('@/features/teams/new-team.page').then((m) => m.NewTeamPage),
      },
    ],
  },
  {
    path: '**',
    title: 'Page not found',
    loadComponent: () => import('@/features/not-found.page').then((m) => m.NotFoundPage),
  },
];
