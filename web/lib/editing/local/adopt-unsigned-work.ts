import { displayPrefsKey } from '../display/display-prefs';
import { EditJournal } from '../sync/journal';
import { queueKey } from '../sync/offline-queue';
import { ANONYMOUS_SCOPE, userScopeFromEmail } from '../sync/user-scope';
import { LOCAL_EDITOR_USER } from './identity';

function moveKey(storage: Storage, from: string, to: string): void {
  const value = storage.getItem(from);
  if (value === null) return;
  if (storage.getItem(to) === null) storage.setItem(to, value);
  storage.removeItem(from);
}

/**
 * Hands the editor work stored on this device without an account to the local identity, so the usual
 * recovery checks can offer it. Rejects when storage refuses; the old entry is then left where it was.
 */
export async function adoptUnsignedWork(timelineId: string, journal: EditJournal = new EditJournal()): Promise<void> {
  const owner = userScopeFromEmail(LOCAL_EDITOR_USER.email);
  try {
    const unsigned = await journal.read(ANONYMOUS_SCOPE, timelineId);
    if (unsigned) {
      const own = await journal.read(owner, timelineId);
      if (!own || own.savedAt < unsigned.savedAt) await journal.write({ ...unsigned, userId: owner });
      await journal.clear(ANONYMOUS_SCOPE, timelineId);
    }
    moveKey(window.localStorage, queueKey(ANONYMOUS_SCOPE, timelineId), queueKey(owner, timelineId));
    moveKey(window.localStorage, displayPrefsKey(ANONYMOUS_SCOPE), displayPrefsKey(owner));
  } finally {
    journal.close();
  }
}
