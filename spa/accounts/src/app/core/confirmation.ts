import { signal } from '@angular/core';
import { OneAtATime } from './one-at-a-time';

/**
 * An action that asks first, for `<app-confirm-dialog>`: what it is about while its dialog is open. The dialog closes
 * once the action is done. When it fails, the dialog stays open and says why.
 */
export class Confirmation<T = true> {
  private readonly requests = new OneAtATime();
  readonly target = signal<T | null>(null);
  readonly busy = this.requests.busy;
  readonly error = this.requests.message;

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
