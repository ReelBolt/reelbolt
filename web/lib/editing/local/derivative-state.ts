import { ApiError, apiFetch } from '@/lib/api/client';
import type { T } from '@/i18n/translator';
import { enT } from '@/lib/i18n-default';
import type { MediaDerivativeProgressEvent } from '@/lib/hooks/use-media-derivatives';

export const LOCAL_DERIVATIVE_POLL_MS = 1500;
export const LOCAL_DERIVATIVE_MAX_FAILED_POLLS = 5;
export const LOCAL_DERIVATIVE_KINDS = ['proxy', 'waveformPeaks', 'filmstrip'] as const;
export const LOCAL_DERIVATIVE_REQUESTER = 'local-editor';

export type LocalDerivativeKind = (typeof LOCAL_DERIVATIVE_KINDS)[number];
export type LocalDerivativeStateName = 'idle' | 'pending' | 'running' | 'ready' | 'failed' | 'not_needed';

export interface LocalDerivativeKindState {
  state: LocalDerivativeStateName;
  code: string | null;
  message: string | null;
  updatedAt: string | null;
}

export interface LocalDerivativeStates {
  mediaRef: string;
  kinds: Partial<Record<LocalDerivativeKind, LocalDerivativeKindState>>;
}

export const LOCAL_DERIVATIVE_MAX_WAIT_MS = 30 * 60 * 1000;

export const SOURCE_GONE_CODE = 'EDITOR_SOURCE_GONE';
export const NOT_STARTED_CODE = 'EDITOR_NOT_STARTED';
export const ENGINE_UNREACHABLE_CODE = 'EDITOR_ENGINE_UNREACHABLE';
export const WAIT_LIMIT_CODE = 'EDITOR_PREPARE_TIMEOUT';

const named = (t: T, key: string, code: string): string => t('libLabels.localDerivative.withCode', { sentence: t(key), code });

export const sourceGoneReason = (t: T): string => named(t, 'libLabels.localDerivative.sourceGone', SOURCE_GONE_CODE);
export const notStartedReason = (t: T): string => named(t, 'libLabels.localDerivative.notStarted', NOT_STARTED_CODE);
export const engineUnreachableReason = (t: T): string => named(t, 'libLabels.localDerivative.engineUnreachable', ENGINE_UNREACHABLE_CODE);
export const waitLimitReason = (t: T): string => named(t, 'libLabels.localDerivative.waitLimit', WAIT_LIMIT_CODE);

export const SOURCE_GONE_REASON = sourceGoneReason(enT);
export const NOT_STARTED_REASON = notStartedReason(enT);
export const ENGINE_UNREACHABLE_REASON = engineUnreachableReason(enT);
export const WAIT_LIMIT_REASON = waitLimitReason(enT);

export const derivativeStatePath = (projectId: string, mediaRef: string): string => `/api/v1/projects/${projectId}/media/${mediaRef}/derivatives/state`;

export const fetchLocalDerivativeStates = (projectId: string, mediaRef: string): Promise<LocalDerivativeStates> =>
  apiFetch<LocalDerivativeStates>(derivativeStatePath(projectId, mediaRef));

export const requestLocalDerivatives = (projectId: string, mediaRef: string): Promise<unknown> =>
  apiFetch<unknown>(`/api/v1/projects/${projectId}/media/derivatives/request`, {
    method: 'POST',
    body: JSON.stringify({ mediaRef, kinds: [...LOCAL_DERIVATIVE_KINDS], requestedBy: LOCAL_DERIVATIVE_REQUESTER }),
  });

const isSettled = (state: LocalDerivativeStateName | undefined): boolean => state === 'ready' || state === 'failed' || state === 'not_needed';

export function failureReason(state: LocalDerivativeKindState, t: T = enT): string {
  const sentence = (state.message ?? t('libLabels.localDerivative.copyFailed')).replace(/\.$/, '');
  const lowered = sentence.charAt(0).toLowerCase() + sentence.slice(1);
  return state.code ? `${lowered} (${state.code}).` : `${lowered}.`;
}

export function proxyEvent(mediaRef: string, state: LocalDerivativeKindState | undefined): MediaDerivativeProgressEvent | null {
  switch (state?.state) {
    case 'pending':
      return { mediaRef, stage: 'Queued', percentComplete: null };
    case 'running':
      return { mediaRef, stage: 'Proxy', percentComplete: null };
    case 'ready':
      return { mediaRef, stage: 'Done', percentComplete: null };
    case 'not_needed':
      return { mediaRef, stage: 'Skipped', percentComplete: null };
    default:
      return null;
  }
}

export interface LocalDerivativeSink {
  progress(event: MediaDerivativeProgressEvent): void;
  failed(mediaRef: string, reason: string): void;
  sidecarsReady(mediaRef: string): void;
  changed(): void;
}

export interface LocalDerivativeDeps {
  fetchStates(mediaRef: string): Promise<LocalDerivativeStates>;
  requestKinds(mediaRef: string): Promise<unknown>;
}

interface Watched {
  asked: boolean;
  since: number;
  lastProxy: string;
  sidecarsSeen: string;
  failedPolls: number;
}

/**
 * Follows the local engine's derivative states for the sources an editor shows until every kind of each is ready, failed with a named
 * code or not needed, then stops polling. It turns the proxy's state into the same progress events the hosted pipeline sends.
 */
export class LocalDerivativeWatcher {
  private readonly watched = new Map<string, Watched>();
  private readonly settledNoProxy = new Set<string>();
  private readonly seen = new Set<string>();
  private timer: ReturnType<typeof setTimeout> | null = null;
  private running = false;
  private stopped = false;

  constructor(
    private readonly deps: LocalDerivativeDeps,
    private readonly sink: LocalDerivativeSink,
    private readonly pollMs: number = LOCAL_DERIVATIVE_POLL_MS,
    private readonly t: T = enT,
  ) {}

  watch(refs: Iterable<string>): void {
    let added = false;
    for (const ref of refs) {
      if (!ref.startsWith('file:') || this.watched.has(ref) || this.settledNoProxy.has(ref) || this.seen.has(ref)) continue;
      this.seen.add(ref);
      this.watched.set(ref, { asked: false, since: Date.now(), lastProxy: '', sidecarsSeen: '', failedPolls: 0 });
      added = true;
    }
    if (added) this.schedule(0);
  }

  rewatch(refs: Iterable<string>): void {
    for (const ref of refs) {
      this.seen.delete(ref);
      if (this.settledNoProxy.delete(ref)) this.sink.changed();
    }
    this.watch(refs);
  }

  isActive(ref: string): boolean {
    return this.watched.has(ref);
  }

  settledWithoutProxy(ref: string | null): boolean {
    return !!ref && this.settledNoProxy.has(ref);
  }

  stop(): void {
    this.stopped = true;
    if (this.timer) clearTimeout(this.timer);
    this.timer = null;
    this.watched.clear();
  }

  private schedule(delay: number): void {
    if (this.stopped || this.timer || this.running || this.watched.size === 0) return;
    this.timer = setTimeout(() => {
      this.timer = null;
      void this.poll();
    }, delay);
  }

  private async poll(): Promise<void> {
    this.running = true;
    try {
      for (const ref of [...this.watched.keys()]) {
        if (this.stopped) return;
        await this.pollOne(ref);
      }
    } finally {
      this.running = false;
    }
    this.schedule(this.pollMs);
  }

  private async pollOne(ref: string): Promise<void> {
    const entry = this.watched.get(ref);
    if (!entry) return;
    let states: LocalDerivativeStates;
    try {
      states = await this.deps.fetchStates(ref);
    } catch (error) {
      this.onFetchFailed(ref, entry, error);
      return;
    }
    entry.failedPolls = 0;
    const proxy = states.kinds.proxy;
    if (Date.now() - entry.since > LOCAL_DERIVATIVE_MAX_WAIT_MS && !LOCAL_DERIVATIVE_KINDS.every((kind) => isSettled(states.kinds[kind]?.state))) {
      this.give(ref, waitLimitReason(this.t));
      return;
    }
    if (proxy?.state === 'idle') {
      await this.askOnce(ref, entry);
      return;
    }
    this.report(ref, entry, proxy);
    this.reportSidecars(ref, entry, states);
    if (LOCAL_DERIVATIVE_KINDS.every((kind) => isSettled(states.kinds[kind]?.state))) this.watched.delete(ref);
  }

  private async askOnce(ref: string, entry: Watched): Promise<void> {
    if (entry.asked) {
      this.give(ref, notStartedReason(this.t));
      return;
    }
    entry.asked = true;
    try {
      await this.deps.requestKinds(ref);
    } catch (error) {
      this.onFetchFailed(ref, entry, error);
    }
  }

  private give(ref: string, reason: string): void {
    this.watched.delete(ref);
    this.settledNoProxy.add(ref);
    this.sink.failed(ref, reason);
    this.sink.changed();
  }

  private report(ref: string, entry: Watched, proxy: LocalDerivativeKindState | undefined): void {
    const signature = `${proxy?.state ?? ''}|${proxy?.updatedAt ?? ''}`;
    if (signature === entry.lastProxy) return;
    entry.lastProxy = signature;
    if (proxy?.state === 'failed') {
      this.settledNoProxy.add(ref);
      this.sink.failed(ref, failureReason(proxy, this.t));
      this.sink.changed();
      return;
    }
    if (proxy?.state === 'not_needed') {
      this.settledNoProxy.add(ref);
      this.sink.changed();
    }
    const event = proxyEvent(ref, proxy);
    if (event) this.sink.progress(event);
  }

  private reportSidecars(ref: string, entry: Watched, states: LocalDerivativeStates): void {
    const signature = (['waveformPeaks', 'filmstrip'] as const).map((kind) => `${kind}:${states.kinds[kind]?.state ?? ''}:${states.kinds[kind]?.updatedAt ?? ''}`).join('|');
    if (signature === entry.sidecarsSeen) return;
    const hadAny = entry.sidecarsSeen !== '';
    entry.sidecarsSeen = signature;
    if (hadAny || signature.includes(':ready:')) this.sink.sidecarsReady(ref);
  }

  private onFetchFailed(ref: string, entry: Watched, error: unknown): void {
    if (error instanceof ApiError && error.status === 404) {
      this.give(ref, sourceGoneReason(this.t));
      return;
    }
    entry.failedPolls += 1;
    if (entry.failedPolls >= LOCAL_DERIVATIVE_MAX_FAILED_POLLS) this.give(ref, engineUnreachableReason(this.t));
  }
}
