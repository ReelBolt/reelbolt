'use client';

import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { useT } from '@/i18n';
import { fetchLocalDerivativeStates, LocalDerivativeWatcher, requestLocalDerivatives, type LocalDerivativeSink } from './derivative-state';

export interface LocalDerivativeTargets {
  readiness: {
    apply(event: { mediaRef: string | null; stage: string; percentComplete: number | null }): void;
    fail(ref: string, reason: string): void;
    progressOf(ref: string | null): { stage: string } | undefined;
    subscribe(listener: () => void): () => void;
  };
  resolver: { request(refs: string[], options?: { refresh?: boolean }): void };
  art?: { refresh(ref: string): void };
}

export interface LocalDerivatives {
  version: number;
  settledWithoutProxy(ref: string | null): boolean;
}

/**
 * Follows the local engine's derivative states for `refs`: the viewer's preparing line, its named failure and the timeline's
 * waveform and filmstrip all come from the engine's own answer, and polling stops once every kind of a source is settled.
 */
export function useLocalDerivatives(projectId: string | null | undefined, refs: readonly string[], targets: LocalDerivativeTargets): LocalDerivatives {
  const t = useT();
  const [version, setVersion] = useState(0);
  const latest = useRef(targets);
  const watcherRef = useRef<LocalDerivativeWatcher | null>(null);
  const key = [...refs].sort().join('\n');
  useEffect(() => {
    latest.current = targets;
  });
  useEffect(() => {
    if (!projectId) return;
    const sink: LocalDerivativeSink = {
      progress: (event) => {
        latest.current.readiness.apply(event);
        if (event.mediaRef && event.stage === 'Done') latest.current.resolver.request([event.mediaRef], { refresh: true });
      },
      failed: (ref, reason) => latest.current.readiness.fail(ref, reason),
      sidecarsReady: (ref) => latest.current.art?.refresh(ref),
      changed: () => setVersion((v) => v + 1),
    };
    const watcher = new LocalDerivativeWatcher({ fetchStates: (ref) => fetchLocalDerivativeStates(projectId, ref), requestKinds: (ref) => requestLocalDerivatives(projectId, ref) }, sink, undefined, t);
    watcherRef.current = watcher;
    return () => {
      watcher.stop();
      watcherRef.current = null;
    };
  }, [projectId, t]);
  useEffect(() => {
    watcherRef.current?.watch(key === '' ? [] : key.split('\n'));
  }, [projectId, key]);
  useEffect(() => {
    if (!projectId) return;
    return latest.current.readiness.subscribe(() => {
      const watcher = watcherRef.current;
      if (!watcher) return;
      const readiness = latest.current.readiness;
      const asked = (key === '' ? [] : key.split('\n')).filter((ref) => !watcher.isActive(ref) && readiness.progressOf(ref)?.stage === 'Queued');
      if (asked.length > 0) watcher.rewatch(asked);
    });
  }, [projectId, key]);
  const settledWithoutProxy = useCallback((ref: string | null) => watcherRef.current?.settledWithoutProxy(ref) ?? false, []);
  return useMemo(() => ({ version, settledWithoutProxy }), [version, settledWithoutProxy]);
}
