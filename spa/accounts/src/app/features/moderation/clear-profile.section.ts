import { Component, computed, inject, input, linkedSignal, signal } from '@angular/core';
import { rxResource } from '@angular/core/rxjs-interop';
import { FormsModule } from '@angular/forms';
import { firstValueFrom } from 'rxjs';
import { errorMessage, isNotFound } from '@jagveerllc/platform/http';
import { LoadErrorComponent } from '@jagveerllc/platform/ui';
import { OneAtATime } from '@/core/one-at-a-time';
import { ProfilePart, ProfilesApi } from '@/core/services/profiles-api';

/** A checkbox: a handle or a part of the profile. */
interface Choice {
  key: string;
  handle?: string;
  part?: ProfilePart;
  label: string;
  value: string;
}

/**
 * The profile of who published a reported item, with a way to take parts of it away without suspending anyone. What it shows
 * comes from people: text and images only, links included.
 */
@Component({
  selector: 'app-clear-profile',
  imports: [FormsModule, LoadErrorComponent],
  template: `
    @if (failure(); as why) {
      <app-load-error
        compact
        class="mt-6 block"
        message="We couldn’t load their profile."
        [detail]="why"
        (retry)="profile.reload()"
      />
    } @else if (choices().length) {
      <section class="card mt-6" aria-labelledby="profile-title">
        <h2 class="section-title" id="profile-title">Their profile</h2>
        <form (ngSubmit)="clear()">
          <fieldset class="mt-3" [disabled]="requests.busy()">
            <legend class="text-sm text-fg-2">Choose what to take away.</legend>
            <ul class="mt-2 divide-y divide-line text-sm">
              @for (choice of choices(); track choice.key) {
                <li class="py-3">
                  <label class="flex items-start gap-3">
                    <input
                      type="checkbox"
                      class="checkbox mt-0.5"
                      [checked]="chosen().includes(choice.key)"
                      (change)="toggle(choice.key)"
                    />
                    <span class="min-w-0">
                      <span class="block text-fg-3">{{ choice.label }}</span>
                      @if (choice.part === 'picture') {
                        <img
                          class="mt-1 size-20 rounded-full border border-line"
                          [src]="'data:image/jpeg;base64,' + choice.value"
                          alt="Their picture"
                        />
                      } @else {
                        <span class="block wrap-anywhere whitespace-pre-wrap text-fg">{{
                          choice.value
                        }}</span>
                      }
                    </span>
                  </label>
                </li>
              }
            </ul>
            <div class="field mt-3">
              <label class="label" for="clear-reason">Reason</label>
              <textarea
                id="clear-reason"
                name="reason"
                class="textarea"
                rows="2"
                maxlength="1000"
                [(ngModel)]="reason"
                aria-describedby="clear-hint"
              ></textarea>
              <p class="hint" id="clear-hint">
                They get it by email. A handle that is taken away leads nowhere and stays taken.
                Without the current one they choose another.
              </p>
            </div>
            <button
              type="submit"
              class="btn btn-danger-subtle mt-4"
              [disabled]="!chosen().length || !reason().trim()"
            >
              Take away
            </button>
          </fieldset>
        </form>
        <p role="status" class="mt-3 text-sm">{{ requests.message() }}</p>
      </section>
    }
  `,
})
export class ClearProfileSection {
  private readonly api = inject(ProfilesApi);

  readonly profileId = input.required<string>();
  readonly profile = rxResource({
    params: () => this.profileId(),
    stream: ({ params: id }) => this.api.profileToModerate(id),
  });
  /** Without a profile, for example once the account is deleted, there is nothing to show. */
  readonly failure = computed(() => {
    const error = this.profile.error();
    return error && !isNotFound(error) ? errorMessage(error) : null;
  });
  readonly choices = computed(() => {
    const p = this.profile.hasValue() ? this.profile.value() : null;
    if (!p) return [];
    const handle = (name: string, label: string): Choice => ({
      key: `@${name}`,
      handle: name,
      label,
      value: `@${name}`,
    });
    const part = (key: ProfilePart, label: string, value: string | null): Choice[] =>
      value ? [{ key, part: key, label, value }] : [];
    return [
      ...(p.handle ? [handle(p.handle, 'Handle')] : []),
      ...p.oldHandles.map((name) => handle(name, 'Earlier handle')),
      // Of a Team and an agent it is the name they have everywhere, not a part of the profile.
      ...part('name', 'Name', p.kind === 'person' ? p.name : null),
      ...part('picture', 'Picture', p.picture),
      ...part('bio', 'Bio', p.bio),
      ...part('links', 'Links', p.links.join('\n')),
    ];
  });
  /** The keys of what goes. */
  readonly chosen = linkedSignal<string, string[]>({
    source: this.profileId,
    computation: () => [],
  });
  readonly reason = signal('');
  readonly requests = new OneAtATime();

  toggle(key: string): void {
    this.chosen.update((keys) =>
      keys.includes(key) ? keys.filter((k) => k !== key) : [...keys, key]
    );
  }

  async clear(): Promise<void> {
    const reason = this.reason().trim();
    const chosen = this.choices().filter((choice) => this.chosen().includes(choice.key));
    if (!chosen.length || !reason) return;
    const parts = chosen.flatMap((choice) => choice.part ?? []);
    const handles = chosen.flatMap((choice) => choice.handle ?? []);
    const done = await this.requests.run(async () =>
      this.profile.set(
        await firstValueFrom(this.api.clear(this.profileId(), parts, handles, reason))
      )
    );
    if (done) {
      this.chosen.set([]);
      this.reason.set('');
      this.requests.message.set('Taken away. The apps follow within a minute.');
    }
  }
}
