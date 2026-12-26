import { Component, computed, inject, input, signal } from '@angular/core';
import { RouterLink } from '@angular/router';
import { firstValueFrom } from 'rxjs';
import { OneAtATime } from '@/core/one-at-a-time';
import { AccountsApi } from '@/core/services/accounts-api';
import { StandalonePageComponent } from '@/shared/standalone-page';

/**
 * `/unsubscribe?token=&kind=`: the link in an app's email or an invitation. It works without signing in. Opening it changes nothing,
 * because mail programs open links to check them; the button does.
 */
@Component({
  selector: 'app-unsubscribe-page',
  imports: [RouterLink, StandalonePageComponent],
  template: `
    <app-standalone-page>
      @if (done()) {
        <div role="status" data-testid="unsubscribed">
          <h1 class="font-display text-xl font-semibold text-fg">
            You won't get {{ what() }} any more
          </h1>
          <p class="mt-2 text-sm text-fg-2">
            {{
              invitations()
                ? 'This covers every app and every team. To get them again, ask support.'
                : 'This covers every app. You can turn them on again at any time.'
            }}
          </p>
        </div>
      } @else {
        <h1 class="font-display text-xl font-semibold text-fg">Turn off {{ what() }}?</h1>
        <p class="mt-2 text-sm text-fg-2">
          You won't get them from any app{{ invitations() ? ' or team' : '' }}.
        </p>
        @if (requests.message(); as message) {
          <p class="notice notice-danger mt-6" role="alert">{{ message }}</p>
        }
        <button
          type="button"
          class="btn btn-primary btn-lg mt-6 w-full"
          (click)="turnOff()"
          [disabled]="requests.busy()"
        >
          @if (requests.busy()) {
            <span class="spinner spinner-sm" aria-hidden="true"></span>
          }
          Turn them off
        </button>
      }
      @if (!invitations()) {
        <a routerLink="/email" class="btn btn-ghost mt-3 w-full">Choose which emails you get</a>
      }
    </app-standalone-page>
  `,
})
export class UnsubscribePage {
  private readonly api = inject(AccountsApi);

  /** The query parameters. */
  readonly token = input<string>();
  readonly kind = input<string>();

  /** Invitations go to an address, with or without an account, so the Email page doesn't have them. */
  readonly invitations = computed(() => this.kind() === 'invitation');
  readonly what = computed(() =>
    this.invitations()
      ? 'invitations'
      : this.kind() === 'digest'
        ? 'summaries'
        : 'messages about you'
  );
  readonly done = signal(false);
  readonly requests = new OneAtATime();

  async turnOff(): Promise<void> {
    await this.requests.run(async () => {
      await firstValueFrom(this.api.unsubscribe(this.token() ?? '', this.kind() ?? ''));
      this.done.set(true);
    });
  }
}
