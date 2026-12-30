import { Component, computed, inject, input, linkedSignal } from '@angular/core';
import { rxResource } from '@angular/core/rxjs-interop';
import { FormsModule } from '@angular/forms';
import { Router, RouterLink } from '@angular/router';
import { APP_CONFIG } from '@/core/config/app-config';
import { Observable, firstValueFrom, map } from 'rxjs';
import { errorMessage } from '@jagveerllc/platform/http';
import { type DateValue, formatDate } from '@jagveerllc/platform/i18n';
import {
  LoadErrorComponent,
  ToastService,
  initial,
  trackUnsavedChanges,
} from '@jagveerllc/platform/ui';
import { OneAtATime } from '@/core/one-at-a-time';
import { Profile, ProfilesApi } from '@/core/services/profiles-api';
import { WorkspaceStore } from '@/core/services/workspace.store';
import { CurrentWorkspace } from '@/features/workspace/current-workspace';
import { LoadingComponent } from '@/shared/loading';
import { HandleFieldComponent } from './handle-field';
import { PictureEditor } from './picture-editor';
import { ProfileListsSection } from './profile-lists.section';

/**
 * What everyone sees of a person (`/profile`), a Team (`/w/:workspace/settings/profile`) or an agent (`/profiles/:id`) in
 * every app, for the people who may change it: the handle, the picture, a few words and links, and whom it follows and
 * blocks (saas-design.md 12.19).
 */
@Component({
  selector: 'app-profile-page',
  imports: [
    FormsModule,
    RouterLink,
    HandleFieldComponent,
    LoadErrorComponent,
    LoadingComponent,
    ProfileListsSection,
  ],
  template: `
    <div class="page">
      <div class="page-narrow">
        @if (!team) {
          <div class="page-header">
            <div>
              <h1 class="page-title wrap-anywhere">{{ title() }}</h1>
              <p class="page-subtitle">What people see in every app.</p>
            </div>
          </div>
        }

        @if (resource.error(); as error) {
          <app-load-error
            message="We couldn’t load this profile."
            [detail]="problem(error)"
            (retry)="resource.reload()"
          />
        } @else if (profile(); as p) {
          @if (p.hidden) {
            <p class="notice notice-warning mb-6" role="status">
              <span>
                A moderator hid this profile and everything it published.
                @if (supportOrigin) {
                  <a [href]="supportOrigin" rel="noreferrer" class="link">Open Support</a> to review
                  or appeal the decision.
                } @else {
                  <a routerLink="/decisions" class="link">Decisions about your content</a> says why.
                }
              </span>
            </p>
          }

          <section class="card" aria-label="Handle">
            <form (submit)="saveHandle($event, p)">
              <app-handle-field
                [handle]="handle()"
                (handleChange)="handle.set($event); handleSaving.message.set('')"
                [profileId]="p.id"
                [current]="p.handle"
                [disabled]="handleSaving.busy() || !!p.handleFixedUntil"
                [error]="handleSaving.message()"
              >
                @if (p.handleFixedUntil) {
                  It can change again on {{ date(p.handleFixedUntil) }}.
                } @else {
                  3 to 40 lowercase letters, digits or hyphens. After a change it stays for 30 days,
                  and the one before keeps leading here.
                  @if (p.kind !== 'agent') {
                    Links to pages of this workspace change with it.
                  }
                }
              </app-handle-field>
              @if (!p.handleFixedUntil) {
                <div class="mt-4 flex justify-end">
                  <button
                    type="submit"
                    class="btn btn-primary"
                    [disabled]="handleSaving.busy() || !handle() || handle() === p.handle"
                  >
                    {{ handleSaving.busy() ? 'Saving…' : 'Change handle' }}
                  </button>
                </div>
              }
            </form>
          </section>

          <section class="card mt-6" aria-labelledby="about-title">
            <h2 id="about-title" class="section-title">About</h2>
            <div class="mt-5 flex flex-wrap items-center gap-4">
              @if (p.picture) {
                <img
                  class="size-20 rounded-full border border-line"
                  [src]="'data:image/jpeg;base64,' + p.picture"
                  alt="The picture"
                />
              } @else {
                <span
                  class="grid size-20 place-items-center rounded-full bg-accent-soft text-2xl font-semibold text-accent-fg"
                  aria-hidden="true"
                  >{{ initial(p.name || p.handle || '?') }}</span
                >
              }
              <div class="flex flex-wrap gap-2">
                <input
                  #file
                  type="file"
                  accept="image/*"
                  class="hidden"
                  (change)="choosePicture(p, file)"
                />
                <button
                  type="button"
                  class="btn btn-secondary btn-sm"
                  [disabled]="pictureSaving.busy()"
                  (click)="file.click()"
                >
                  {{
                    pictureSaving.busy()
                      ? 'Saving…'
                      : p.picture
                        ? 'Change picture'
                        : 'Add a picture'
                  }}
                </button>
                @if (p.picture) {
                  <button
                    type="button"
                    class="btn btn-ghost btn-sm"
                    [disabled]="pictureSaving.busy()"
                    (click)="savePicture(p, null)"
                  >
                    Remove picture
                  </button>
                }
              </div>
            </div>
            @if (pictureSaving.message(); as message) {
              <p class="field-error" role="alert">{{ message }}</p>
            }

            <form class="mt-6" (ngSubmit)="saveAbout(p)">
              @if (p.kind === 'person') {
                <div class="field">
                  <label class="label" for="profile-name"
                    >Name <span class="font-normal text-fg-3">(optional)</span></label
                  >
                  <input
                    id="profile-name"
                    name="name"
                    class="input"
                    [(ngModel)]="name"
                    maxlength="80"
                    autocomplete="off"
                    aria-describedby="profile-name-hint"
                  />
                  <p id="profile-name-hint" class="hint">
                    Shown above your handle. Leave it empty to be known by the handle alone.
                  </p>
                </div>
              } @else if (p.name) {
                <div class="field">
                  <p class="label">Name</p>
                  <p class="text-sm wrap-anywhere text-fg">{{ p.name }}</p>
                  <p class="hint">
                    @if (p.kind === 'team') {
                      <a routerLink=".." class="link">Settings</a> changes the team's name.
                    } @else {
                      The app it works in changes its name.
                    }
                  </p>
                </div>
              }
              <div class="field">
                <label class="label" for="profile-bio">Bio</label>
                <textarea
                  id="profile-bio"
                  name="bio"
                  class="textarea"
                  rows="4"
                  [(ngModel)]="bio"
                  maxlength="500"
                ></textarea>
              </div>
              <div class="field">
                <label class="label" for="profile-links">Links</label>
                <textarea
                  id="profile-links"
                  name="links"
                  class="textarea"
                  rows="3"
                  [(ngModel)]="links"
                  placeholder="https://"
                  spellcheck="false"
                  aria-describedby="profile-links-hint"
                ></textarea>
                <p id="profile-links-hint" class="hint">
                  Up to four, one on each line. They start with https://.
                </p>
              </div>
              @if (aboutSaving.message(); as message) {
                <p class="field-error" role="alert">{{ message }}</p>
              }
              <div class="mt-5 flex justify-end">
                <button
                  type="submit"
                  class="btn btn-primary"
                  [disabled]="aboutSaving.busy() || !changed()"
                >
                  {{ aboutSaving.busy() ? 'Saving…' : 'Save' }}
                </button>
              </div>
            </form>
          </section>

          <app-profile-lists [profile]="p" (ended)="ended($event)" />
        } @else {
          <app-loading />
        }
      </div>
    </div>
  `,
})
export class ProfilePage {
  readonly supportOrigin = inject(APP_CONFIG).settings.supportOrigin;
  private readonly api = inject(ProfilesApi);
  private readonly pictures = inject(PictureEditor);
  private readonly store = inject(WorkspaceStore);
  private readonly toast = inject(ToastService);
  private readonly router = inject(Router);

  /** Route parameter: of an agent. */
  readonly id = input<string>();
  /** Around a Team's profile, with the page's name. */
  readonly team = inject(CurrentWorkspace, { optional: true });

  readonly resource = rxResource({
    params: () => this.id() ?? this.team?.id() ?? this.store.personal()?.id,
    stream: ({ params: id }) => this.api.profile(id),
  });
  readonly profile = computed(() => (this.resource.hasValue() ? this.resource.value() : null));
  readonly title = computed(() => {
    if (!this.id()) return 'Your profile';
    const name = this.profile()?.name;
    return name ? `Profile of ${name}` : 'Profile';
  });

  /** What is stored. Saving one thing doesn't undo what is typed in the other fields. */
  private readonly stored = {
    handle: computed(() => this.profile()?.handle ?? ''),
    name: computed(() => this.profile()?.name ?? ''),
    bio: computed(() => this.profile()?.bio ?? ''),
    links: computed(() => (this.profile()?.links ?? []).join('\n')),
  };
  readonly handle = linkedSignal(this.stored.handle);
  readonly name = linkedSignal(this.stored.name);
  readonly bio = linkedSignal(this.stored.bio);
  readonly links = linkedSignal(this.stored.links);
  readonly changed = computed(
    () =>
      this.name() !== this.stored.name() ||
      this.bio() !== this.stored.bio() ||
      this.links() !== this.stored.links()
  );

  readonly handleSaving = new OneAtATime();
  readonly pictureSaving = new OneAtATime((error) =>
    errorMessage(error, { other: 'Your browser can’t read this picture. Choose another one.' })
  );
  readonly aboutSaving = new OneAtATime();
  readonly initial = initial;
  readonly problem = errorMessage;
  readonly date = (value: DateValue) => formatDate(value, 'date');

  constructor() {
    trackUnsavedChanges(() => this.changed() || this.handle() !== this.stored.handle());
  }

  async saveHandle(event: Event, p: Profile): Promise<void> {
    event.preventDefault();
    if (!this.handle() || this.handle() === p.handle) return;
    await this.handleSaving.run(async () => {
      await this.keep(this.api.changeHandle(p.id, this.handle()));
      this.toast.success(`The handle is @${this.handle()} now.`);
      // It is the workspace's address too.
      await this.store.refresh();
      await this.follow();
    });
  }

  async choosePicture(p: Profile, field: HTMLInputElement): Promise<void> {
    const file = field.files?.[0];
    field.value = ''; // The same file can be chosen again.
    if (file) await this.savePicture(p, file);
  }

  async savePicture(p: Profile, file: Blob | null): Promise<void> {
    await this.pictureSaving.run(async () => {
      const jpeg = file && (await this.pictures.square(file));
      await this.keep(this.api.setPicture(p.id, jpeg));
    });
  }

  async saveAbout(p: Profile): Promise<void> {
    if (!this.changed()) return;
    await this.aboutSaving.run(async () => {
      await this.keep(
        this.api.edit(p.id, {
          name: p.kind === 'person' ? this.name().trim() || null : null,
          bio: this.bio().trim() || null,
          links: this.links()
            .split('\n')
            .map((link) => link.trim())
            .filter((link) => link),
        })
      );
      this.toast.success('Saved.');
      await this.follow();
    });
  }

  ended(list: 'following' | 'blocked'): void {
    this.resource.update((p) => p && { ...p, [list]: Math.max(0, p[list] - 1) });
  }

  /**
   * To a Team's page at its present address. Another address starts the page anew, so this waits while something typed
   * isn't saved.
   */
  private async follow(): Promise<void> {
    if (!this.team || this.changed()) return;
    await this.router.navigate(['/w', this.stored.handle(), 'settings', 'profile'], {
      replaceUrl: true,
    });
  }

  private async keep(request: Observable<Profile>): Promise<void> {
    this.resource.set(await firstValueFrom(request));
  }
}
