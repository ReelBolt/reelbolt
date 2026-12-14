import { readFileSync } from 'node:fs';
import path from 'node:path';
import { afterEach, describe, expect, it } from 'vitest';
import { EditJournal, JOURNAL_VERSION, type JournalEntry } from '../sync/journal';
import { queueKey } from '../sync/offline-queue';
import { ANONYMOUS_SCOPE, userScopeFromEmail } from '../sync/user-scope';
import { adoptUnsignedWork } from './adopt-unsigned-work';
import { LOCAL_EDITOR_USER, readLocalUser } from './identity';

const web = path.resolve(__dirname, '..', '..', '..');
const read = (relative: string) => readFileSync(path.join(web, relative), 'utf8');
const owner = userScopeFromEmail(LOCAL_EDITOR_USER.email);
const journal = () => new EditJournal({ idb: null });
const entry = (userId: string, savedAt: number, tabId: string) =>
  ({ version: JOURNAL_VERSION, userId, timelineId: 't1', projectId: 'p1', savedAt, tabId, baseRevision: 3, baseDoc: {}, localDoc: {}, ops: [] }) as unknown as JournalEntry;

afterEach(() => window.localStorage.clear());

describe('the local editor identity', () => {
  it('is a readable account, never the anonymous one', () => {
    expect(userScopeFromEmail(readLocalUser().email)).not.toBe(ANONYMOUS_SCOPE);
  });

  it('replaces the cookie reader in the local build only', () => {
    expect(read('local-editor/overlays/lib/auth/user-cookie.ts')).toContain("export { readLocalUser as readUserCookie } from '../editing/local/identity';");
    expect(read('lib/auth/user-cookie.ts')).not.toContain('editing/local');
  });
});

describe('the local build overlays', () => {
  it('re-read the save state after subscribing, so an early recovery offer is not missed', () => {
    expect(read('local-editor/overlays/components/editor/workspace/useWorkspaceCore.ts')).toContain('setSave(sync.getState());');
  });

  it('never ask a server who the local account is', () => {
    expect(read('local-editor/overlays/lib/hooks/use-auth.ts')).toContain('useSWR<boolean>(null, fetchVerifiedPlatformAdmin)');
  });
});

describe('work stored without an account', () => {
  it('moves to the local identity', async () => {
    await journal().write(entry(ANONYMOUS_SCOPE, Date.now(), 'old'));
    window.localStorage.setItem(queueKey(ANONYMOUS_SCOPE, 't1'), 'queued');
    await adoptUnsignedWork('t1', journal());
    expect((await journal().read(owner, 't1'))?.tabId).toBe('old');
    expect(await journal().read(ANONYMOUS_SCOPE, 't1')).toBeNull();
    expect(window.localStorage.getItem(queueKey(owner, 't1'))).toBe('queued');
    expect(window.localStorage.getItem(queueKey(ANONYMOUS_SCOPE, 't1'))).toBeNull();
  });

  it('does not replace newer work of the local identity', async () => {
    await journal().write(entry(ANONYMOUS_SCOPE, Date.now() - 1000, 'old'));
    await journal().write(entry(owner, Date.now(), 'new'));
    await adoptUnsignedWork('t1', journal());
    expect((await journal().read(owner, 't1'))?.tabId).toBe('new');
  });
});
