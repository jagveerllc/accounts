import { signInReturnUrl } from '@jagveerllc/platform/auth';

const key = 'oidc.invitation.account-center';
const lifetime = 5 * 60 * 1000;

/**
 * Call before a sign-out that should come back to an invitation as someone else. The provider only redirects to `/`,
 * where the guard picks it up. It stays in this tab, never in the logout URI.
 */
export function rememberInvitation(url: string): void {
  try {
    sessionStorage.removeItem(key);
    if (isInvitation(url)) {
      sessionStorage.setItem(key, JSON.stringify({ url, expires: Date.now() + lifetime }));
    }
  } catch {
    // Storage may be unavailable. Signing out must still work.
  }
}

export function consumeInvitation(): string | null {
  try {
    const value = sessionStorage.getItem(key);
    sessionStorage.removeItem(key);
    if (!value) return null;
    const { url, expires } = JSON.parse(value);
    return typeof expires === 'number' && expires > Date.now() && isInvitation(url) ? url : null;
  } catch {
    return null;
  }
}

function isInvitation(url: unknown): url is string {
  return (
    typeof url === 'string' &&
    signInReturnUrl(url) === url &&
    /^\/(?:invitations\/accept\?|join\/[a-zA-Z0-9_-]+(?:\?|$))/.test(url)
  );
}
