/** Test data for profiles. Not imported by application code. */
import { Profile } from './profiles-api';

/** The profile of `testMe()`'s person. */
export const testProfile = (overrides: Partial<Profile> = {}): Profile => ({
  id: 'ws_personal',
  kind: 'person',
  teamId: null,
  handle: 'ada',
  oldHandles: [],
  handleFixedUntil: null,
  name: null,
  bio: 'Numbers',
  links: ['https://ada.example'],
  picture: null,
  hidden: false,
  followers: 2,
  following: 1,
  blocked: 0,
  ...overrides,
});
