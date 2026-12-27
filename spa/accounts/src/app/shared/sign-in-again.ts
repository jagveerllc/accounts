import { Component, inject, signal } from '@angular/core';
import { Router } from '@angular/router';
import { AuthService } from '@jagveerllc/platform/auth';
import { problemCode } from '@jagveerllc/platform/http';
import { ConfirmDialogComponent } from '@jagveerllc/platform/ui';

/**
 * Asks for a new sign-in when the server wants a recent one (`sign-in-needed`), and comes back to this page. A page puts it
 * into its template and gives it what was refused.
 */
@Component({
  selector: 'app-sign-in-again',
  imports: [ConfirmDialogComponent],
  template: `
    @if (needed()) {
      <app-confirm-dialog
        title="Sign in again first"
        message="For this change you need to have signed in within the last 15 minutes. You’ll come back here."
        confirmLabel="Sign in again"
        [destructive]="false"
        (confirmed)="signIn()"
        (cancelled)="needed.set(false)"
      />
    }
  `,
})
export class SignInAgain {
  private readonly auth = inject(AuthService);
  private readonly router = inject(Router);
  readonly needed = signal(false);

  /** Whether that is why the server refused. If so, it asks. */
  after(refusal: unknown): boolean {
    const needed = problemCode(refusal) === 'sign-in-needed';
    if (needed) this.needed.set(true);
    return needed;
  }

  signIn(): void {
    void this.auth.login(this.router.url, { reauthenticate: true });
  }
}
