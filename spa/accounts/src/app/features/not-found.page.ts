import { Component } from '@angular/core';
import { RouterLink } from '@angular/router';
import { StandalonePageComponent } from '@/shared/standalone-page';

@Component({
  selector: 'app-not-found',
  imports: [RouterLink, StandalonePageComponent],
  template: `
    <app-standalone-page>
      <h1 class="font-display text-xl font-semibold text-fg">Page not found</h1>
      <p class="mt-2 text-sm text-fg-2">Check the address or return to your account.</p>
      <a routerLink="/" class="btn btn-primary mt-6">Account home</a>
    </app-standalone-page>
  `,
})
export class NotFoundPage {}
