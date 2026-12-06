'use client';

import { useSyncExternalStore } from 'react';

let openId: string | null = null;
const listeners = new Set<() => void>();

function emit(): void {
  for (const listener of [...listeners]) listener();
}

/** Opens one phone drawer: any other drawer (dock sheet, action sheet, AI tools) closes with it. */
export function openPhoneSheet(id: string): void {
  if (openId === id) return;
  openId = id;
  emit();
}

/** Closes the open drawer, or only when `id` is the one open. */
export function closePhoneSheet(id?: string): void {
  if (openId === null) return;
  if (id !== undefined && openId !== id) return;
  openId = null;
  emit();
}

export function getOpenPhoneSheet(): string | null {
  return openId;
}

export function subscribePhoneSheet(listener: () => void): () => void {
  listeners.add(listener);
  return () => {
    listeners.delete(listener);
  };
}

export function useOpenPhoneSheet(): string | null {
  return useSyncExternalStore(subscribePhoneSheet, getOpenPhoneSheet, getOpenPhoneSheet);
}

export function resetPhoneSheet(): void {
  openId = null;
  emit();
}
