export interface LongFrameWatch {
  start(): void;
  stop(): void;
  overlaps(fromMs: number, toMs: number): boolean;
}

export type LongFrameObserverFactory = (onEntries: (entries: readonly { startTime: number; duration: number }[]) => void) => { disconnect(): void } | null;

const MAX_ENTRIES = 64;

export const browserLongFrameObserver: LongFrameObserverFactory = (onEntries) => {
  const Observer = (globalThis as { PerformanceObserver?: typeof PerformanceObserver }).PerformanceObserver;
  if (!Observer) return null;
  const supported = Observer.supportedEntryTypes ?? [];
  const type = supported.includes('long-animation-frame') ? 'long-animation-frame' : supported.includes('longtask') ? 'longtask' : null;
  if (!type) return null;
  try {
    const observer = new Observer((list) => onEntries(list.getEntries()));
    observer.observe({ type, buffered: false });
    return observer;
  } catch {
    return null;
  }
};

/** Remembers the recent long main-thread frames while playing, so the size governor can tell a stall from a fill-bound frame. */
export function createLongFrameWatch(factory: LongFrameObserverFactory = browserLongFrameObserver): LongFrameWatch {
  let observer: { disconnect(): void } | null = null;
  let entries: { startTime: number; duration: number }[] = [];
  return {
    start() {
      if (observer) return;
      observer = factory((incoming) => {
        for (const entry of incoming) entries.push({ startTime: entry.startTime, duration: entry.duration });
        if (entries.length > MAX_ENTRIES) entries = entries.slice(entries.length - MAX_ENTRIES);
      });
    },
    stop() {
      observer?.disconnect();
      observer = null;
      entries = [];
    },
    overlaps(fromMs, toMs) {
      return entries.some((entry) => entry.startTime <= toMs && entry.startTime + entry.duration >= fromMs);
    },
  };
}
