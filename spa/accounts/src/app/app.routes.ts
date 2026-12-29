import { inject } from '@angular/core';
import { APP_CONFIG } from '@/core/config/app-config';
import { CanActivateFn, Router, Routes } from '@angular/router';
import { settingsPages } from '@jagveerllc/platform/settings';
import { type SettingsPart, signInRoutes } from '@jagveerllc/platform/shell';
import { unsavedChangesGuard } from '@jagveerllc/platform/ui';
import { WorkspaceStore } from '@/core/services/workspace.store';
import { authGuard } from '@/core/auth';
import { handleGuard } from '@/features/profile/handle.guard';
import { ENTRY_POINTS } from '@/features/workspace/pages';
import { workspaceAddress } from '@/features/workspace/workspace.guard';

/** Pages for the installation's operators; anyone else goes home. */
const operatorGuard: CanActivateFn = async (route) => {
  const store = inject(WorkspaceStore);
  const router = inject(Router);
  const settings = inject(APP_CONFIG).settings;
  if (
    settings.supportOrigin ||
    (route.routeConfig?.path === 'operator' && settings.accessDelegated)
  )
    return router.parseUrl('/');
  try {
    const me = await store.load();
    if (me.operator === true && !(route.routeConfig?.path === 'operator' && me.accessDelegated))
      return true;
  } catch {
    // Let the shell show the normal account loading error on the landing page.
  }
  return router.parseUrl('/');
};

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
      // Entry points the apps link to (saas-design.md 12.6): ?product=&workspace=&return=.
      // Titled after the page they open, while they resolve the workspace or show the picker.
      ...ENTRY_POINTS.map(({ page, title }) => ({
        path: page === 'overview' ? '' : page,
        pathMatch: 'full' as const,
        title,
        data: { page },
        loadComponent: () => import('@/features/entry/entry.page').then((m) => m.EntryPage),
      })),
      {
        // Before anything of a new account is public (saas-design.md 12.19): ?product=&return=, or ?next= from here.
        path: 'welcome',
        title: 'Choose your handle',
        data: { withoutHandle: true },
        loadComponent: () => import('@/features/profile/welcome.page').then((m) => m.WelcomePage),
      },
      // Everything about the person and the workspace, in the frame that the settings have in every app.
      settingsPages([
        {
          path: 'account',
          title: 'Your account',
          data: { withoutHandle: true, label: 'Account' },
          loadComponent: () => import('@/features/account/account.page').then((m) => m.AccountPage),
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
          data: { label: null },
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
          path: 'profiles/:id',
          title: 'Profile',
          canDeactivate: [unsavedChangesGuard],
          loadComponent: () => import('@/features/profile/profile.page').then((m) => m.ProfilePage),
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
              data: { label: 'General' },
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
              loadComponent: () =>
                import('@/features/workspace/members.page').then((m) => m.MembersPage),
            },
            {
              path: 'billing',
              title: 'Billing',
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
              path: 'settings/activity',
              title: 'Activity',
              data: { label: null },
              loadComponent: () =>
                import('@/features/workspace/activity.page').then((m) => m.ActivityPage),
            },
          ],
        },
      ]),
      {
        // saas-design.md 12.6 checkout entry point: ?product=&tier=&interval= (the sites' pricing pages link here).
        path: 'checkout',
        title: 'Checkout',
        loadComponent: () => import('@/features/billing/checkout.page').then((m) => m.CheckoutPage),
      },
      {
        path: 'operator',
        title: 'Instance access',
        canActivate: [operatorGuard],
        loadComponent: () =>
          import('@/features/operator/operator.page').then((m) => m.OperatorPage),
      },
      {
        path: 'moderation',
        title: 'Reports',
        canActivate: [operatorGuard],
        loadComponent: () => import('@/features/moderation/cases.page').then((m) => m.CasesPage),
      },
      {
        path: 'moderation/:id',
        title: 'Report',
        canActivate: [operatorGuard],
        loadComponent: () => import('@/features/moderation/case.page').then((m) => m.CasePage),
      },
      {
        path: 'marketplace',
        title: 'Marketplace',
        canMatch: [() => inject(APP_CONFIG).settings.marketplace],
        loadComponent: () =>
          import('@/features/marketplace/marketplace.page').then((m) => m.MarketplacePage),
      },
      {
        path: 'pricing',
        title: 'Plans',
        loadComponent: () => import('@/features/billing/pricing.page').then((m) => m.PricingPage),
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
