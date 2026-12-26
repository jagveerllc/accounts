import { Component, inject } from '@angular/core';
import { APP_CONFIG } from '@/core/config/app-config';

/** A page outside the account center's layout: one card under the logo, for people who may not be signed in. */
@Component({
  selector: 'app-standalone-page',
  template: `
    <main class="flex min-h-screen items-center justify-center px-4 py-16">
      <div class="card w-full max-w-md p-8 text-center">
        <img [src]="logo" alt="" class="mx-auto mb-6 h-11 w-11" />
        <ng-content />
      </div>
    </main>
  `,
})
export class StandalonePageComponent {
  readonly logo = inject(APP_CONFIG).customization.branding.logo ?? 'favicon.svg';
}
