import { Component, computed, inject, signal } from '@angular/core';
import { MenuKeysDirective } from '@jagveerllc/platform/ui';
import { InstanceDirectory } from '@/core/navigation/instance-directory';
import { IconComponent } from '@/shared/icon';

/** The apps that this person can use, one click away. Without any there is no button. */
@Component({
  selector: 'app-apps-menu',
  imports: [IconComponent, MenuKeysDirective],
  host: { class: 'contents' },
  template: `
    @if (apps().length) {
      <div class="relative shrink-0">
        <button
          #opener
          type="button"
          class="btn btn-ghost btn-sm btn-icon"
          title="Apps"
          aria-label="Apps"
          aria-haspopup="menu"
          [attr.aria-expanded]="open()"
          [attr.aria-controls]="open() ? 'apps-menu' : null"
          data-testid="apps-menu"
          (click)="open.set(!open())"
          (keydown.arrowdown)="open.set(true); $event.preventDefault()"
        >
          <svg appIcon="apps" class="size-4" />
        </button>
        @if (open()) {
          <div
            id="apps-menu"
            class="menu right-0 mt-2 max-h-[calc(100dvh-5rem)] w-60 max-w-[calc(100vw-2rem)] overflow-y-auto max-sm:fixed! max-sm:top-14 max-sm:right-4"
            role="menu"
            aria-label="Apps"
            [appMenuKeys]="opener"
            (closeMenu)="open.set(false)"
          >
            <p class="menu-label">Open an app</p>
            @for (app of apps(); track app.key) {
              <a
                role="menuitem"
                class="menu-item"
                [href]="app.url"
                referrerpolicy="no-referrer"
                [attr.data-product]="app.productId"
                (click)="open.set(false)"
              >
                <span class="min-w-0">
                  <span class="block truncate text-fg">{{ app.name }}</span>
                  <span class="block truncate text-xs text-fg-3">{{ app.host }}</span>
                </span>
              </a>
            }
          </div>
        }
      </div>
    }
  `,
})
export class AppsMenu {
  private readonly directory = inject(InstanceDirectory);
  readonly apps = computed(() => this.directory.current() ?? []);
  readonly open = signal(false);
}
