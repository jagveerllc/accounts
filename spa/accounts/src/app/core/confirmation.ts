import { signal } from '@angular/core';
import { errorMessage } from '@jagveerllc/platform/http';
import { OneAtATime } from './one-at-a-time';

/**
 * An action that asks first, for `<app-confirm-dialog>`: what it is about while its dialog is open. The dialog closes
 * once the action is done. When it fails, the dialog stays open and says why.
 */
export class Confirmation<T = true> {
  private readonly requests: OneAtATime;
  readonly target = signal<T | null>(null);
  readonly busy: OneAtATime['busy'];
  readonly error: OneAtATime['message'];

  /** @param failure Says what went wrong, and may react to it. The server's own words by default. */
  constructor(failure: (error: unknown) => string = errorMessage) {
    this.requests = new OneAtATime(failure);
    this.busy = this.requests.busy;
    this.error = this.requests.message;
  }

  ask(target: T): void {
    if (this.busy()) return;
    this.error.set('');
    this.target.set(target);
  }

  cancel(): void {
    if (!this.busy()) this.target.set(null);
  }

  /** Whether the action was done: not when nothing was asked, it is already running, or it failed. */
  async confirm(work: (target: T) => Promise<void>): Promise<boolean> {
    const target = this.target();
    if (target === null || !(await this.requests.run(() => work(target)))) return false;
    this.target.set(null);
    return true;
  }
}
