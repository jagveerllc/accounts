import { Injectable } from '@angular/core';
import { ActivatedRouteSnapshot, BaseRouteReuseStrategy } from '@angular/router';

/**
 * Another workspace, report, invitation or join link in the address is another page: it starts fresh. So a page only
 * ever knows one of them, and an answer that arrives after the person has moved on has nothing left to change.
 */
@Injectable({ providedIn: 'root' })
export class FreshPageForEachPath extends BaseRouteReuseStrategy {
  override shouldReuseRoute(
    future: ActivatedRouteSnapshot,
    current: ActivatedRouteSnapshot
  ): boolean {
    return (
      super.shouldReuseRoute(future, current) &&
      JSON.stringify(future.params) === JSON.stringify(current.params) &&
      future.queryParams['token'] === current.queryParams['token']
    );
  }
}
