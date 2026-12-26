import { Component, computed, inject, input, model } from '@angular/core';
import { rxResource } from '@angular/core/rxjs-interop';
import { switchMap, timer } from 'rxjs';
import { ProfilesApi } from '@/core/services/profiles-api';

/** How long typing has to pause before the handle is checked. */
const PAUSE_MS = 300;

/** The field for a handle. It says whether the handle can be had while the person types; saving has the last word. */
@Component({
  selector: 'app-handle-field',
  host: { class: 'field block' },
  template: `
    <label class="label" for="handle"
      >Handle
      @if (optional()) {
        <span class="font-normal text-fg-3">(optional)</span>
      }
    </label>
    <div class="relative">
      <span
        class="pointer-events-none absolute inset-y-0 left-3 grid place-items-center text-sm text-fg-3"
        aria-hidden="true"
        >&#64;</span
      >
      <input
        id="handle"
        name="handle"
        class="input pl-7 font-mono"
        [value]="handle()"
        (input)="handle.set(tidy($any($event.target).value))"
        [disabled]="disabled()"
        [required]="!optional()"
        [attr.aria-invalid]="refusal() || error() ? 'true' : null"
        aria-describedby="handle-hint handle-verdict"
        maxlength="40"
        autocomplete="off"
        autocapitalize="none"
        spellcheck="false"
      />
    </div>
    <p id="handle-hint" class="hint">
      <ng-content>3 to 40 lowercase letters, digits or hyphens.</ng-content>
    </p>
    <div id="handle-verdict" role="status" class="min-h-6 text-sm">
      @if (refusal() || error(); as message) {
        <p class="field-error">{{ message }}</p>
      } @else if (free()) {
        <p class="mt-1.5 text-success-fg">&#64;{{ handle() }} is free.</p>
      }
    </div>
  `,
})
export class HandleFieldComponent {
  private readonly api = inject(ProfilesApi);

  readonly handle = model.required<string>();
  /** Whom it is for, or null for a new Team. */
  readonly profileId = input<string | null>(null);
  /** The one it has now: nothing to check. */
  readonly current = input<string | null>(null);
  readonly optional = input(false);
  readonly disabled = input(false);
  /** Why saving was refused. */
  readonly error = input('');

  private readonly check = rxResource({
    params: () => {
      const handle = this.handle();
      return handle && handle !== this.current()
        ? { handle, profileId: this.profileId() }
        : undefined;
    },
    // A check that fails says nothing: saving tells.
    stream: ({ params: { handle, profileId } }) =>
      timer(PAUSE_MS).pipe(switchMap(() => this.api.checkHandle(handle, profileId))),
  });
  private readonly answer = computed(() => (this.check.hasValue() ? this.check.value() : null));
  readonly refusal = computed(() => this.answer()?.reason ?? null);
  readonly free = computed(() => this.answer()?.available === true);

  /** Handles have no capital letters, and people write "@ada". */
  tidy(typed: string): string {
    return typed.trim().replace(/^@/, '').toLowerCase();
  }
}
