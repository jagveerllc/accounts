import { Component } from '@angular/core';

/** A page or section that is still loading. */
@Component({
  selector: 'app-loading',
  host: { class: 'flex justify-center py-12' },
  template: `
    <div role="status">
      <div class="spinner text-accent-fg" aria-hidden="true"></div>
      <span class="sr-only">Loading…</span>
    </div>
  `,
})
export class LoadingComponent {}
