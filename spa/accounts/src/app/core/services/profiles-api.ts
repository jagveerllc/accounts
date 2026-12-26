import { HttpClient } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { inlineErrors } from '@jagveerllc/platform/http';
import { Page } from '@jagveerllc/platform/lists';
import { Observable } from 'rxjs';

export type ProfileKind = 'person' | 'team' | 'agent';

/** What everyone may know about a person, a Team or an agent, in every app (saas-design.md 12.19). */
export interface Profile {
  /** The Personal workspace, the Team or the agent. */
  id: string;
  kind: ProfileKind;
  /** An agent's Team. */
  teamId: string | null;
  /** Null until one is chosen. */
  handle: string | null;
  /** They lead here. */
  oldHandles: string[];
  /** Set while the handle can't change. */
  handleFixedUntil: string | null;
  /** A person's only when they chose to show one. */
  name: string | null;
  bio: string | null;
  links: string[];
  /** A JPEG in base64. */
  picture: string | null;
  /** A moderator hid it. */
  hidden: boolean;
  followers: number;
  following: number;
  blocked: number;
}

export type ProfileList = 'followers' | 'following' | 'blocked';

/** Someone who follows the profile, or whom it follows or blocks. */
export interface LinkedProfile {
  id: string;
  kind: ProfileKind;
  handle: string | null;
  name: string | null;
  since: string;
}

export type ProfilePart = 'name' | 'picture' | 'bio' | 'links';

/** Handles and profiles (docs/api.md, "Profiles"). The pages show their errors themselves. */
@Injectable({ providedIn: 'root' })
export class ProfilesApi {
  private readonly http = inject(HttpClient);
  private readonly silent = inlineErrors();

  profile(id: string): Observable<Profile> {
    return this.http.get<Profile>(url(id), this.silent);
  }

  edit(
    id: string,
    changes: { name: string | null; bio: string | null; links: string[] }
  ): Observable<Profile> {
    return this.http.put<Profile>(url(id), changes, this.silent);
  }

  changeHandle(id: string, handle: string): Observable<Profile> {
    return this.http.put<Profile>(url(id, 'handle'), { handle }, this.silent);
  }

  /** @param jpeg In base64, from {@link PictureEditor}. Null takes the picture away. */
  setPicture(id: string, jpeg: string | null): Observable<Profile> {
    return jpeg === null
      ? this.http.delete<Profile>(url(id, 'picture'), this.silent)
      : this.http.put<Profile>(url(id, 'picture'), { data: jpeg }, this.silent);
  }

  list(id: string, list: ProfileList, cursor?: string): Observable<Page<LinkedProfile>> {
    return this.http.get<Page<LinkedProfile>>(url(id, list), {
      ...this.silent,
      params: { ...(cursor && { cursor }) },
    });
  }

  /** Ends a follow or a block, in every app. */
  end(id: string, list: 'following' | 'blocked', target: string): Observable<void> {
    return this.http.delete<void>(url(id, list, target), this.silent);
  }

  /** @param profileId Whom it is for, or null for a new Team. */
  checkHandle(
    handle: string,
    profileId: string | null
  ): Observable<{ available: boolean; reason: string | null }> {
    return this.http.get<{ available: boolean; reason: string | null }>(
      `/api/handles/${encodeURIComponent(handle)}`,
      { ...this.silent, params: { ...(profileId && { profileId }) } }
    );
  }

  /** For moderators: anyone's profile. */
  profileToModerate(id: string): Observable<Profile> {
    return this.http.get<Profile>(
      `/api/moderation/profiles/${encodeURIComponent(id)}`,
      this.silent
    );
  }

  /** For moderators: takes these parts and handles away. The owner gets an email with the reason. */
  clear(id: string, parts: ProfilePart[], handles: string[], reason: string): Observable<Profile> {
    return this.http.post<Profile>(
      `/api/moderation/profiles/${encodeURIComponent(id)}/clear`,
      { parts, handles, reason },
      this.silent
    );
  }
}

const url = (...path: string[]) => ['/api/profiles', ...path.map(encodeURIComponent)].join('/');
