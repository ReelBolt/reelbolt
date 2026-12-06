'use client';

import { useEffect, useRef } from 'react';
import { frameToX, type PaintTheme, type Viewport } from './paint';

export interface TimelinePlayhead {
  get: () => number;
  subscribe: (listener: (frame: number) => void) => () => void;
}

export const PLAYHEAD_LINE_MAX_HZ = 30;
const MIN_GAP_MS = 1000 / PLAYHEAD_LINE_MAX_HZ;

export function playheadLineX(frame: number, viewport: Viewport): number {
  return Math.round(frameToX(frame, viewport)) + 0.5;
}

export function PlayheadLine({ playhead, viewport, theme }: { playhead: TimelinePlayhead; viewport: Viewport; theme: PaintTheme }) {
  const lineRef = useRef<HTMLDivElement | null>(null);
  const viewportRef = useRef(viewport);

  useEffect(() => {
    viewportRef.current = viewport;
    place(lineRef.current, playhead.get(), viewport);
  }, [playhead, viewport]);

  useEffect(() => {
    let lastAt = Number.NEGATIVE_INFINITY;
    let pending: number | null = null;
    const flush = () => {
      pending = null;
      lastAt = performance.now();
      place(lineRef.current, playhead.get(), viewportRef.current);
    };
    const unsubscribe = playhead.subscribe(() => {
      const wait = lastAt + MIN_GAP_MS - performance.now();
      if (wait <= 0) {
        if (pending !== null) window.clearTimeout(pending);
        flush();
      } else if (pending === null) {
        pending = window.setTimeout(flush, wait);
      }
    });
    return () => {
      unsubscribe();
      if (pending !== null) window.clearTimeout(pending);
    };
  }, [playhead]);

  return (
    <div
      ref={lineRef}
      data-testid="timeline-playhead"
      aria-hidden
      style={{ position: 'absolute', left: 0, top: 0, bottom: 0, width: 0, pointerEvents: 'none', willChange: 'transform' }}
    >
      <div style={{ position: 'absolute', left: -0.75, top: 0, bottom: 0, width: 1.5, background: theme.playhead }} />
      <div style={{ position: 'absolute', left: -5, top: 0, width: 10, height: 8, background: theme.playhead }} />
    </div>
  );
}

function place(el: HTMLDivElement | null, frame: number, viewport: Viewport): void {
  if (!el) return;
  const x = playheadLineX(frame, viewport);
  const visible = x >= -1 && x <= viewport.width + 1;
  el.style.display = visible ? 'block' : 'none';
  el.style.transform = `translateX(${x}px)`;
  el.dataset.x = String(x);
}
