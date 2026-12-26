import { signal } from '@angular/core';
import { errorMessage } from '@jagveerllc/platform/http';

/**
 * Runs one request at a time and keeps the status line beside it: a second click while the first request is in flight
 * is ignored, and a failure becomes the message. For pages that show their errors themselves (`inlineErrors()`).
 */
export class OneAtATime {
  readonly busy = signal(false);
  readonly message = signal('');

  /** @param failure Says what went wrong, and may react to it. The server's own words by default. */
  constructor(private readonly failure: (error: unknown) => string = errorMessage) {}

  /** Whether the work was done: not when another was running or it failed. */
  async run(work: () => Promise<void>): Promise<boolean> {
    if (this.busy()) return false;
    this.busy.set(true);
    this.message.set('');
    try {
      await work();
      return true;
    } catch (error) {
      this.message.set(this.failure(error));
      return false;
    } finally {
      this.busy.set(false);
    }
  }
}
