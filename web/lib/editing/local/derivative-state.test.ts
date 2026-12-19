import type { T } from '@/i18n/translator';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { ApiError } from '@/lib/api/client';
import type { MediaDerivativeProgressEvent } from '@/lib/hooks/use-media-derivatives';
import {
  ENGINE_UNREACHABLE_REASON,
  failureReason,
  LOCAL_DERIVATIVE_MAX_FAILED_POLLS,
  LOCAL_DERIVATIVE_MAX_WAIT_MS,
  WAIT_LIMIT_REASON,
  LOCAL_DERIVATIVE_POLL_MS,
  LocalDerivativeWatcher,
  NOT_STARTED_CODE,
  NOT_STARTED_REASON,
  proxyEvent,
  SOURCE_GONE_REASON,
  type LocalDerivativeKindState,
  type LocalDerivativeStateName,
  type LocalDerivativeStates,
} from './derivative-state';

const REF = 'file:11111111-1111-1111-1111-111111111111';

const kind = (state: LocalDerivativeStateName, code: string | null = null, message: string | null = null): LocalDerivativeKindState => ({
  state,
  code,
  message,
  updatedAt: state === 'idle' ? null : `2026-01-01T00:00:0${state.length}Z`,
});

const states = (proxy: LocalDerivativeKindState, waveformPeaks = kind('ready'), filmstrip = kind('ready')): LocalDerivativeStates => ({
  mediaRef: REF,
  kinds: { proxy, waveformPeaks, filmstrip },
});

function harness(answers: Array<LocalDerivativeStates | Error>) {
  const queue = [...answers];
  const seen = { fetches: 0, requests: 0 };
  const events: MediaDerivativeProgressEvent[] = [];
  const failures: string[] = [];
  const sidecars: string[] = [];
  const watcher = new LocalDerivativeWatcher(
    {
      fetchStates: async () => {
        seen.fetches += 1;
        const next = queue.length > 1 ? queue.shift()! : queue[0]!;
        if (next instanceof Error) throw next;
        return next;
      },
      requestKinds: async () => {
        seen.requests += 1;
      },
    },
    { progress: (e) => events.push(e), failed: (_ref, reason) => failures.push(reason), sidecarsReady: (ref) => sidecars.push(ref), changed: () => undefined },
  );
  return { watcher, seen, events, failures, sidecars };
}

const tick = async (ms = LOCAL_DERIVATIVE_POLL_MS) => {
  await vi.advanceTimersByTimeAsync(ms);
};

describe('the local derivative watcher', () => {
  beforeEach(() => vi.useFakeTimers());
  afterEach(() => vi.useRealTimers());

  it('follows a proxy from pending through running to ready, then stops asking', async () => {
    const h = harness([states(kind('pending'), kind('pending'), kind('pending')), states(kind('running'), kind('pending'), kind('pending')), states(kind('ready'), kind('running'), kind('pending')), states(kind('ready'))]);
    h.watcher.watch([REF]);
    await tick(0);
    await tick();
    await tick();
    await tick();

    expect(h.events.map((e) => e.stage)).toEqual(['Queued', 'Proxy', 'Done']);
    expect(h.watcher.isActive(REF)).toBe(false);
    const fetches = h.seen.fetches;
    await tick(LOCAL_DERIVATIVE_POLL_MS * 10);
    expect(h.seen.fetches).toBe(fetches);
  });

  it('asks the engine once for a source it has never been asked about, and says so when nothing starts', async () => {
    const h = harness([states(kind('idle'), kind('idle'), kind('idle'))]);
    h.watcher.watch([REF]);
    await tick(0);
    await tick();

    expect(h.seen.requests).toBe(1);
    expect(h.failures).toEqual([NOT_STARTED_REASON]);
    expect(h.watcher.isActive(REF)).toBe(false);
    expect(h.watcher.settledWithoutProxy(REF)).toBe(true);
  });

  it('turns a failed proxy into a named reason and ends the wait', async () => {
    const failed = kind('failed', 'DERIVATIVE_TOOL_FAILED', 'The file could not be converted. It may be damaged or in a format the engine cannot read.');
    const h = harness([states(kind('running'), kind('pending'), kind('pending')), states(failed, kind('ready'), kind('failed', 'DERIVATIVE_TOOL_FAILED', 'x'))]);
    h.watcher.watch([REF]);
    await tick(0);
    await tick();

    expect(h.failures).toEqual(['the file could not be converted. It may be damaged or in a format the engine cannot read (DERIVATIVE_TOOL_FAILED).']);
    expect(h.watcher.settledWithoutProxy(REF)).toBe(true);
    expect(h.watcher.isActive(REF)).toBe(false);
  });

  it('ends a not needed proxy as skipped so the badge goes away', async () => {
    const h = harness([states(kind('not_needed', 'STILL_IMAGE', 'A still image needs no lighter copy.'), kind('not_needed'), kind('not_needed'))]);
    h.watcher.watch([REF]);
    await tick(0);

    expect(h.events.map((e) => e.stage)).toEqual(['Skipped']);
    expect(h.watcher.settledWithoutProxy(REF)).toBe(true);
    expect(h.watcher.isActive(REF)).toBe(false);
  });

  it('reports the waveform and filmstrip once they are ready so the timeline reads them again', async () => {
    const h = harness([states(kind('ready'), kind('running'), kind('pending')), states(kind('ready'), kind('ready'), kind('running')), states(kind('ready'))]);
    h.watcher.watch([REF]);
    await tick(0);
    await tick();
    await tick();

    expect(h.sidecars.length).toBeGreaterThanOrEqual(2);
  });

  it('gives up with a named reason when the file is gone from the project', async () => {
    const h = harness([new ApiError('not found', 404)]);
    h.watcher.watch([REF]);
    await tick(0);

    expect(h.failures).toEqual([SOURCE_GONE_REASON]);
    expect(h.watcher.isActive(REF)).toBe(false);
  });

  it('gives up with a named reason after repeated failed polls instead of waiting for ever', async () => {
    const h = harness([new Error('network')]);
    h.watcher.watch([REF]);
    await tick(0);
    for (let i = 1; i < LOCAL_DERIVATIVE_MAX_FAILED_POLLS; i += 1) await tick();

    expect(h.failures).toEqual([ENGINE_UNREACHABLE_REASON]);
    expect(h.watcher.isActive(REF)).toBe(false);
  });

  it('polls again after an explicit retry', async () => {
    const failed = kind('failed', 'DERIVATIVE_TIMEOUT', 'Making the lighter copy took longer than the engine allows.');
    const h = harness([states(failed, kind('ready'), kind('ready')), states(kind('pending'), kind('ready'), kind('ready')), states(kind('ready'))]);
    h.watcher.watch([REF]);
    await tick(0);
    expect(h.watcher.settledWithoutProxy(REF)).toBe(true);

    h.watcher.rewatch([REF]);
    await tick(0);
    await tick();

    expect(h.watcher.settledWithoutProxy(REF)).toBe(false);
    expect(h.events.map((e) => e.stage)).toContain('Done');
  });

  it('ends a source that stays pending or running too long in a named state', async () => {
    const h = harness([states(kind('running'), kind('pending'), kind('pending'))]);
    h.watcher.watch([REF]);
    await tick(0);
    await tick(LOCAL_DERIVATIVE_MAX_WAIT_MS + LOCAL_DERIVATIVE_POLL_MS * 2);

    expect(h.failures).toEqual([WAIT_LIMIT_REASON]);
    expect(h.failures[0]).toMatch(/\(EDITOR_PREPARE_TIMEOUT\)\.$/);
    expect(h.watcher.isActive(REF)).toBe(false);
    expect(h.watcher.settledWithoutProxy(REF)).toBe(true);
  });

  it('gives every final state of its own a code like the engine does', () => {
    for (const reason of [SOURCE_GONE_REASON, NOT_STARTED_REASON, ENGINE_UNREACHABLE_REASON, WAIT_LIMIT_REASON]) {
      expect(reason).toMatch(/\(EDITOR_[A-Z_]+\)\.$/);
    }
  });

  it('ignores sources that are not project files', async () => {
    const h = harness([states(kind('ready'))]);
    h.watcher.watch(['step_result:1']);
    await tick(LOCAL_DERIVATIVE_POLL_MS);

    expect(h.seen.fetches).toBe(0);
  });
});

describe('derivative state texts', () => {
  it('names the code in the reason and keeps one sentence', () => {
    expect(failureReason(kind('failed', 'DERIVATIVE_TIMEOUT', 'Making the lighter copy took longer than the engine allows.'))).toBe(
      'making the lighter copy took longer than the engine allows (DERIVATIVE_TIMEOUT).',
    );
    expect(failureReason(kind('failed'))).toBe('the lighter copy could not be made.');
  });

  it('maps only states that carry an event', () => {
    expect(proxyEvent(REF, kind('idle'))).toBeNull();
    expect(proxyEvent(REF, kind('failed'))).toBeNull();
    expect(proxyEvent(REF, undefined)).toBeNull();
    expect(proxyEvent(REF, kind('running'))?.stage).toBe('Proxy');
  });
});

describe('derivative state texts follow the translator', () => {
  const tagged = ((key: string, values?: Record<string, unknown>) => `[${key}${values ? ` ${JSON.stringify(values)}` : ''}]`) as unknown as T;

  it('words the engine-silent reasons through the translator', async () => {
    const failures: string[] = [];
    const watcher = new LocalDerivativeWatcher(
      { fetchStates: async () => states(kind('idle'), kind('idle'), kind('idle')), requestKinds: async () => undefined },
      { progress: () => undefined, failed: (_ref, reason) => failures.push(reason), sidecarsReady: () => undefined, changed: () => undefined },
      LOCAL_DERIVATIVE_POLL_MS,
      tagged,
    );
    vi.useFakeTimers();
    watcher.watch([REF]);
    await tick(0);
    await tick();
    vi.useRealTimers();
    expect(failures).toHaveLength(1);
    expect(failures[0]).toContain('libLabels.localDerivative.notStarted');
    expect(failures[0]).toContain(NOT_STARTED_CODE);
  });

  it('words the fallback failure sentence through the translator', () => {
    expect(failureReason(kind('failed'), tagged)).toContain('libLabels.localDerivative.copyFailed');
  });
});
