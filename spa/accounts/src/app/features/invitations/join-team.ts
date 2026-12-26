import { Component, computed, inject, input, signal } from '@angular/core';
import { rxResource } from '@angular/core/rxjs-interop';
import { Router, RouterLink } from '@angular/router';
import { Observable, firstValueFrom, from, switchMap } from 'rxjs';
import { errorMessage, problemCode } from '@jagveerllc/platform/http';
import { LoadErrorComponent } from '@jagveerllc/platform/ui';
import { AuthService, rememberInvitation } from '@/core/auth';
import { formatDate } from '@jagveerllc/platform/i18n';
import { OneAtATime } from '@/core/one-at-a-time';
import { ROLE_LABELS, Workspace } from '@/core/services/api.types';
import { WorkspaceStore } from '@/core/services/workspace.store';
import { BackToProductComponent } from '@/shared/back-to-product';
import { LoadingComponent } from '@/shared/loading';
import { StandalonePageComponent } from '@/shared/standalone-page';

/** What a link into a Team offers, in its page's words. */
export interface TeamOffer {
  team: string;
  /** Who offers what. */
  summary: string;
  /** Why the link doesn't work any more. */
  closed: string | null;
  expiresAt: string;
  /** Who can use it, for someone who isn't signed in. */
  signIn: string;
}

/**
 * Joining a Team from a link: what it offers, before anyone signs in, and then the way in. Optional
 * `?product=&return=` adds "Back to <Product>". Another link is another page (FreshPageForEachPath).
 */
@Component({
  selector: 'app-join-team',
  imports: [
    BackToProductComponent,
    LoadErrorComponent,
    LoadingComponent,
    RouterLink,
    StandalonePageComponent,
  ],
  template: `
    <app-standalone-page>
      @if (joined(); as workspace) {
        <div data-testid="joined-team">
          <h1 class="font-display text-xl font-semibold text-fg">
            You joined {{ workspace.name }}
          </h1>
          <p class="mt-2 text-sm text-fg-2">Your role is {{ roleLabels[workspace.role] }}.</p>
          <div class="mt-8 flex flex-wrap justify-center gap-2">
            <app-back-to-product [primary]="true" />
            <a [routerLink]="['/w', workspace.slug, 'overview']" class="btn btn-secondary"
              >Open workspace</a
            >
          </div>
        </div>
      } @else if (missing(); as message) {
        <h1 class="font-display text-xl font-semibold text-fg">This link doesn't work</h1>
        <p class="mt-2 text-sm text-fg-2">{{ message }}</p>
        <a routerLink="/" class="btn btn-secondary mt-8">Go to your account</a>
      } @else if (offer.error(); as error) {
        <app-load-error
          message="We couldn't open this link."
          [detail]="problem(error)"
          (retry)="offer.reload()"
        />
      } @else if (offer.hasValue()) {
        @let link = offer.value();
        <h1 class="font-display text-xl font-semibold text-fg">Join {{ link.team }}</h1>
        <p class="mt-2 text-sm text-fg-2">{{ link.summary }}</p>
        @if (link.closed) {
          <p class="notice notice-danger mt-6" role="alert">{{ link.closed }}</p>
          <a routerLink="/" class="btn btn-secondary mt-6 w-full">Go to your account</a>
        } @else {
          <p class="mt-1 text-xs text-fg-3">The link works until {{ date(link.expiresAt) }}.</p>
          @if (requests.message(); as message) {
            <p class="notice notice-danger mt-6" role="alert">{{ message }}</p>
          }
          @if (auth.isAuthenticated()) {
            <p class="mt-6 text-sm text-fg-2">
              Signed in as <span class="font-medium text-fg">{{ auth.email() }}</span>.
            </p>
            <button
              type="button"
              class="btn btn-primary btn-lg mt-4 w-full"
              (click)="accept()"
              [disabled]="requests.busy()"
              data-testid="join-team"
            >
              @if (requests.busy()) {
                <span class="spinner spinner-sm" aria-hidden="true"></span>
              }
              Join {{ link.team }}
            </button>
            @if (wrongAccount()) {
              <button type="button" class="btn btn-ghost mt-2 w-full" (click)="switchAccount()">
                Use another account
              </button>
            }
          } @else {
            <p class="mt-6 text-sm text-fg-2">{{ link.signIn }}</p>
            <button type="button" class="btn btn-primary btn-lg mt-4 w-full" (click)="signIn()">
              Sign in to join
            </button>
          }
        }
      } @else {
        <app-loading />
      }
    </app-standalone-page>
  `,
})
export class JoinTeamComponent {
  readonly auth = inject(AuthService);
  private readonly store = inject(WorkspaceStore);
  private readonly router = inject(Router);

  readonly token = input.required<string | undefined>();
  readonly read = input.required<(token: string) => Observable<TeamOffer>>();
  readonly join = input.required<(token: string) => Observable<Workspace>>();

  /** Read once the session is restored, so that the page doesn't ask someone who is signed in to sign in. */
  readonly offer = rxResource({
    params: () => this.token() || undefined,
    stream: ({ params: token }) => from(this.auth.init()).pipe(switchMap(() => this.read()(token))),
  });
  /** Why there is nothing to join: the link is incomplete, or no such link exists. */
  readonly missing = computed(() => {
    if (!this.token()) return 'Part of it is missing. Open the whole link, or ask for a new one.';
    const error = this.offer.error();
    return (error as { status?: number } | undefined)?.status === 404 ? errorMessage(error) : null;
  });
  readonly joined = signal<Workspace | null>(null);
  readonly wrongAccount = signal(false);
  readonly requests = new OneAtATime((error) => this.refused(error));

  readonly roleLabels = ROLE_LABELS;
  readonly date = formatDate;
  readonly problem = errorMessage;

  async accept(): Promise<void> {
    this.wrongAccount.set(false);
    await this.requests.run(async () => {
      const workspace = await firstValueFrom(this.join()(this.token()!));
      await this.store.refresh();
      this.joined.set(workspace);
    });
  }

  signIn(): void {
    void this.auth.login(this.router.url);
  }

  switchAccount(): void {
    rememberInvitation(this.router.url);
    void this.auth.logout({ redirectTo: this.router.url });
  }

  private refused(error: unknown): string {
    const code = problemCode(error);
    this.wrongAccount.set(code === 'email-mismatch' || code === 'email-not-verified');
    return code === 'email-not-verified'
      ? "Your email address isn't verified yet. Verify it from the email you were sent, or sign in with another account."
      : errorMessage(error);
  }
}
