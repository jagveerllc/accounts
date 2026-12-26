import {
  Component,
  computed,
  effect,
  inject,
  input,
  output,
  signal,
  untracked,
} from '@angular/core';
import { firstValueFrom } from 'rxjs';
import { type DateValue, formatDate } from '@jagveerllc/platform/i18n';
import { LoadMore, pagedList } from '@jagveerllc/platform/lists';
import { LoadErrorComponent } from '@jagveerllc/platform/ui';
import { OneAtATime } from '@/core/one-at-a-time';
import { LinkedProfile, Profile, ProfileList, ProfilesApi } from '@/core/services/profiles-api';
import { LoadingComponent } from '@/shared/loading';

/** Who follows a profile, and whom it follows and blocks. A follow or block that ends here ends in every app. */
@Component({
  selector: 'app-profile-lists',
  imports: [LoadErrorComponent, LoadMore, LoadingComponent],
  template: `
    <section class="card mt-6" aria-labelledby="lists-title">
      <div class="flex flex-wrap items-center justify-between gap-3">
        <h2 id="lists-title" class="section-title">Follows and blocks</h2>
        <div class="segmented max-w-full overflow-x-auto" role="group" aria-label="Which list">
          @for (option of options; track option.list) {
            <button
              type="button"
              class="segment"
              [class.segment-active]="list() === option.list"
              [attr.aria-pressed]="list() === option.list"
              (click)="list.set(option.list)"
            >
              {{ option.label }} ({{ profile()[option.list] }})
            </button>
          }
        </div>
      </div>
      @if (message(); as why) {
        <p class="field-error" role="alert">{{ why }}</p>
      }
      @if (people.error(); as error) {
        <app-load-error
          compact
          class="mt-4 block"
          message="We couldn’t load this list."
          [detail]="error"
          (retry)="people.load()"
        />
      } @else if (people.loading()) {
        <app-loading />
      } @else {
        <ul #items class="mt-2 divide-y divide-line text-sm" data-testid="linked-profiles">
          @for (person of people.items(); track person.id) {
            <li class="flex items-center gap-3 py-3">
              <div class="min-w-0 flex-1">
                <p class="font-medium wrap-anywhere text-fg">
                  {{ nameOf(person) }}
                  @if (person.kind !== 'person') {
                    <span class="badge">{{ person.kind === 'team' ? 'Team' : 'Agent' }}</span>
                  }
                </p>
                <p class="hint wrap-anywhere">
                  @if (person.name && person.handle) {
                    &#64;{{ person.handle }} ·
                  }
                  Since {{ date(person.since) }}
                </p>
              </div>
              @if (list() !== 'followers') {
                <button
                  type="button"
                  class="btn btn-sm btn-ghost"
                  [disabled]="busy()"
                  (click)="end(person)"
                  [attr.aria-label]="endLabels[list()] + ' ' + nameOf(person)"
                >
                  {{ endLabels[list()] }}
                </button>
              }
            </li>
          } @empty {
            <li class="hint py-3">{{ emptyTexts[list()] }}</li>
          }
        </ul>
        <app-load-more [list]="people" [within]="items" [quiet]="true" />
      }
    </section>
  `,
})
export class ProfileListsSection {
  private readonly api = inject(ProfilesApi);
  private readonly requests = new OneAtATime();

  readonly profile = input.required<Profile>();
  /** A follow or a block of the profile ended. */
  readonly ended = output<'following' | 'blocked'>();
  private readonly id = computed(() => this.profile().id);

  readonly options: { list: ProfileList; label: string }[] = [
    { list: 'followers', label: 'Followers' },
    { list: 'following', label: 'Following' },
    { list: 'blocked', label: 'Blocked' },
  ];
  readonly endLabels = { followers: '', following: 'Unfollow', blocked: 'Unblock' };
  readonly emptyTexts = {
    followers: 'No followers yet.',
    following: 'Follows nobody yet.',
    blocked: 'Nobody is blocked.',
  };
  readonly list = signal<ProfileList>('followers');
  readonly people = pagedList<LinkedProfile>({
    fetch: (cursor) => firstValueFrom(this.api.list(this.id(), this.list(), cursor)),
    noun: ['profile', 'profiles'],
  });
  readonly busy = this.requests.busy;
  readonly message = this.requests.message;
  readonly date = (value: DateValue) => formatDate(value, 'date');

  constructor() {
    effect(() => {
      this.id();
      this.list();
      untracked(() => void this.people.load());
    });
  }

  nameOf(person: LinkedProfile): string {
    return person.name || (person.handle ? `@${person.handle}` : 'Someone without a handle');
  }

  async end(person: LinkedProfile): Promise<void> {
    const list = this.list();
    if (list === 'followers') return;
    await this.requests.run(async () => {
      await firstValueFrom(this.api.end(this.id(), list, person.id));
      this.ended.emit(list);
      if (this.list() === list) this.people.replace(person.id, null);
    });
  }
}
