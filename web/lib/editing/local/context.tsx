'use client';

import { createContext, useCallback, useContext, useEffect, useMemo, useState, type ReactNode } from 'react';
import { capabilityOf, fetchLocalCapabilities, type CapabilityId, type LocalCapabilities, type LocalCapabilitiesError } from './capabilities';

export type CapabilityState =
  | { status: 'loading' }
  | { status: 'error'; error: LocalCapabilitiesError }
  | { status: 'ready'; capabilities: LocalCapabilities };

export type CapabilityAnswer =
  | { status: 'available' }
  | { status: 'unavailable'; reason?: string }
  | { status: 'loading' }
  | { status: 'error'; error: LocalCapabilitiesError };

interface CapabilityContextValue {
  state: CapabilityState | null;
  retry: () => void;
}

const HOSTED: CapabilityContextValue = { state: null, retry: () => undefined };

const CapabilityContext = createContext<CapabilityContextValue>(HOSTED);

export function LocalCapabilitiesProvider({ children }: { children: ReactNode }) {
  const [state, setState] = useState<CapabilityState>({ status: 'loading' });
  const [attempt, setAttempt] = useState(0);
  const retry = useCallback(() => {
    setState({ status: 'loading' });
    setAttempt((n) => n + 1);
  }, []);

  useEffect(() => {
    let cancelled = false;
    fetchLocalCapabilities().then(
      (capabilities) => {
        if (!cancelled) setState({ status: 'ready', capabilities });
      },
      (error: LocalCapabilitiesError) => {
        if (!cancelled) setState({ status: 'error', error });
      },
    );
    return () => {
      cancelled = true;
    };
  }, [attempt]);

  const value = useMemo(() => ({ state, retry }), [state, retry]);
  return <CapabilityContext.Provider value={value}>{children}</CapabilityContext.Provider>;
}

export function useCapabilityState(): CapabilityContextValue {
  return useContext(CapabilityContext);
}

export function useCapability(id: CapabilityId): CapabilityAnswer {
  const { state } = useContext(CapabilityContext);
  if (state === null) return { status: 'available' };
  if (state.status !== 'ready') return state.status === 'error' ? { status: 'error', error: state.error } : { status: 'loading' };
  const capability = capabilityOf(state.capabilities, id);
  return capability.available ? { status: 'available' } : { status: 'unavailable', reason: capability.reason };
}

export function useCapabilityOn(id: CapabilityId): boolean {
  return useCapability(id).status === 'available';
}
