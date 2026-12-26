import { Component, DOCUMENT, inject, input, signal } from '@angular/core';
import { Router, RouterLink } from '@angular/router';
import { firstValueFrom } from 'rxjs';
import { injectWayBack } from '@/core/navigation/way-back';
import { OneAtATime } from '@/core/one-at-a-time';
import { ProfilesApi } from '@/core/services/profiles-api';
import { WorkspaceStore } from '@/core/services/workspace.store';
import { BackToProductComponent } from '@/shared/back-to-product';
import { HandleFieldComponent } from './handle-field';

/**
 * `/welcome?product=&return=`: the first thing after signing up, the handle. The account center sends people here who have
 * none (`?next=`, one of its own pages), and the apps do before someone publishes. Afterwards they go on where they were.
 */
@Component({
  selector: 'app-welcome-page',
  imports: [RouterLink, BackToProductComponent, HandleFieldComponent],
  template: `
    <div class="page">
      <div class="page-narrow max-w-lg">
        @if (store.me()?.handle; as chosen) {
          <div class="page-header">
            <div>
              <h1 class="page-title wrap-anywhere">You're &#64;{{ chosen }}</h1>
              <p class="page-subtitle">That's your name in every app.</p>
            </div>
          </div>
          <div class="flex flex-wrap gap-2">
            <app-back-to-product [primary]="true" />
            <a [routerLink]="['/profiles', store.personal()!.id]" class="btn btn-secondary"
              >Edit your profile</a
            >
          </div>
        } @else {
          <div class="page-header">
            <div>
              <h1 class="page-title">Choose your handle</h1>
              <p class="page-subtitle">
                It's your name in every app, shown with what you publish. Your real name and your
                email address aren't.
              </p>
            </div>
          </div>
          <form class="card" (submit)="save($event)">
            <app-handle-field
              [handle]="handle()"
              (handleChange)="change($event)"
              [profileId]="store.personal()?.id ?? null"
              [disabled]="busy()"
              [error]="error()"
            >
              3 to 40 lowercase letters, digits or hyphens. You can change it later.
            </app-handle-field>
            <div class="mt-4 flex justify-end">
              <button type="submit" class="btn btn-primary" [disabled]="busy() || !handle()">
                @if (busy()) {
                  <span class="spinner spinner-sm"></span>
                  Saving…
                } @else {
                  Continue
                }
              </button>
            </div>
          </form>
        }
      </div>
    </div>
  `,
})
export class WelcomePage {
  private readonly api = inject(ProfilesApi);
  private readonly router = inject(Router);
  private readonly document = inject(DOCUMENT);
  private readonly wayBack = injectWayBack();
  readonly store = inject(WorkspaceStore);

  /** The account center's own page that the person was on the way to (component input binding). */
  readonly next = input<string | undefined>();

  readonly handle = signal('');
  private readonly saving = new OneAtATime();
  readonly busy = this.saving.busy;
  readonly error = this.saving.message;

  change(handle: string): void {
    this.handle.set(handle);
    this.error.set('');
  }

  async save(event: Event): Promise<void> {
    event.preventDefault();
    const personal = this.store.personal();
    if (!personal || !this.handle()) return;
    await this.saving.run(async () => {
      await firstValueFrom(this.api.changeHandle(personal.id, this.handle()));
      const app = this.wayBack();
      if (app && !this.next()) {
        this.document.location.assign(app.url);
        return;
      }
      await this.store.refresh();
      // Only ever a page of the account center: the router can't leave it.
      await this.router.navigateByUrl(this.next()?.startsWith('/') ? this.next()! : '/');
    });
  }
}
