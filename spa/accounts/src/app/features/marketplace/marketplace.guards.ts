import { inject } from '@angular/core';
import { CanActivateFn, CanMatchFn, ParamMap, Router } from '@angular/router';

/**
 * Whether an address of the Marketplace names a title to buy, and no order that was made of it. An app that links to the
 * purchases names only itself (`?product=&workspace=&return=`), and with `?view=` a creator comes from a title of their own.
 */
export function namesTitle(query: ParamMap): boolean {
  const other = query.has('order') || query.has('view');
  return !other && (query.has('resource') || query.has('offer'));
}

export const buysOneTitle: CanMatchFn = () => {
  const address = inject(Router).currentNavigation()?.extractedUrl;
  return !!address && namesTitle(address.queryParamMap);
};

/**
 * `/marketplace?view=sell` is where the apps and our emails send a seller, and `?view=payouts` a page of theirs: selling has
 * an address of its own.
 */
export const sellerAddress: CanActivateFn = ({ queryParamMap }) => {
  const view = queryParamMap.get('view');
  if (!view) return true;
  return inject(Router).createUrlTree(['/marketplace/selling'], {
    queryParams: view === 'sell' ? {} : { view },
  });
};
