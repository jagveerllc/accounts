import { Component } from '@angular/core';
import { StandalonePageComponent } from '@/shared/standalone-page';

/** `/account-deleted`: where the account center goes after the person deleted their account (signed out). */
@Component({
  selector: 'app-account-deleted-page',
  imports: [StandalonePageComponent],
  template: `
    <app-standalone-page>
      <div role="status" data-testid="account-deleted">
        <h1 class="font-display text-xl font-semibold text-fg">Your account was deleted</h1>
        <p class="mt-2 text-sm text-fg-2">
          You're signed out, and the products are erasing what they kept about you. You can create a
          new account with the same email at any time.
        </p>
      </div>
    </app-standalone-page>
  `,
})
export class AccountDeletedPage {}
