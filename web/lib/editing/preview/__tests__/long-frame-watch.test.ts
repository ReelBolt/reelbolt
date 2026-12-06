/** @vitest-environment node */
import { describe, expect, it } from 'vitest';
import { createLongFrameWatch, type LongFrameObserverFactory } from '../long-frame-watch';

interface Entry {
  startTime: number;
  duration: number;
}

function fakeObserver() {
  let deliver: ((entries: readonly Entry[]) => void) | null = null;
  let disconnected = 0;
  const factory: LongFrameObserverFactory = (onEntries) => {
    deliver = onEntries;
    return { disconnect: () => (disconnected += 1) };
  };
  return { factory, push: (...entries: Entry[]) => deliver?.(entries), disconnected: () => disconnected, started: () => deliver !== null };
}

describe('long frame watch', () => {
  it('reports an overlap with a long frame inside the window and none outside it', () => {
    const o = fakeObserver();
    const watch = createLongFrameWatch(o.factory);
    watch.start();
    o.push({ startTime: 100, duration: 80 });
    expect(watch.overlaps(150, 200)).toBe(true);
    expect(watch.overlaps(60, 110)).toBe(true);
    expect(watch.overlaps(0, 99)).toBe(false);
    expect(watch.overlaps(181, 300)).toBe(false);
  });

  it('forgets old entries and keeps a bounded list', () => {
    const o = fakeObserver();
    const watch = createLongFrameWatch(o.factory);
    watch.start();
    for (let i = 0; i < 500; i++) o.push({ startTime: i * 100, duration: 60 });
    expect(watch.overlaps(0, 50)).toBe(false);
    expect(watch.overlaps(49_950, 49_960)).toBe(true);
  });

  it('stops observing and drops what it saw, and a second start does not stack observers', () => {
    const o = fakeObserver();
    const watch = createLongFrameWatch(o.factory);
    watch.start();
    watch.start();
    o.push({ startTime: 10, duration: 70 });
    watch.stop();
    expect(o.disconnected()).toBe(1);
    expect(watch.overlaps(0, 1000)).toBe(false);
  });

  it('says no overlap when nothing can be observed', () => {
    const watch = createLongFrameWatch(() => null);
    watch.start();
    expect(watch.overlaps(0, 1000)).toBe(false);
  });
});
