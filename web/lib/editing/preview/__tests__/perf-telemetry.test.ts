/** @vitest-environment jsdom */
/**
 * T-008: sampled, allocation-free editor performance telemetry. The summary leaves the browser once
 * per session and carries only the fixed numeric schema; an unsampled, disabled or unconsented
 * session installs nothing.
 */

import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { standardDoc } from '../../__tests__/fixtures';
import { TELEMETRY_CONSENT_STORAGE_KEY } from '../../../telemetry/consent';
import {
  installPerfTelemetry,
  PERF_SUMMARY_EVENT,
  PerfAggregator,
  readPerfTelemetryRate,
  TELEMETRY_EVENTS_PATH,
  type EditorPerfMetrics,
} from '../perf-telemetry';

const EXPECTED_KEYS = Object.keys({
  sessionId: '',
  sampledFraction: 0,
  durationSec: 0,
  framesPresented: 0,
  framesDropped: 0,
  achievedFps: 0,
  frameTimeMsP50: 0,
  frameTimeMsP95: 0,
  layersVisibleAvg: 0,
  layersDrawnAvg: 0,
  decodePath: '',
  softwareGl: false,
  governorSteps: 0,
  governorStartScale: 0,
  governorEndScale: 0,
  seeks: 0,
  seekFailures: 0,
  seekLatencyMsP50: 0,
  seekLatencyMsP95: 0,
  e2eLagMsP50: 0,
  e2eLagMsP95: 0,
  tracks: 0,
  videoTracks: 0,
  audioTracks: 0,
  clips: 0,
  captionClips: 0,
}).sort();

function grant(): void {
  window.localStorage.setItem(TELEMETRY_CONSENT_STORAGE_KEY, 'granted');
}

function hidePage(): void {
  Object.defineProperty(document, 'visibilityState', { value: 'hidden', configurable: true });
  window.dispatchEvent(new Event('visibilitychange'));
}

async function blobText(blob: Blob): Promise<string> {
  if (typeof blob.text === 'function') return blob.text();
  return new Promise((resolve) => {
    const reader = new FileReader();
    reader.onload = () => resolve(String(reader.result));
    reader.readAsText(blob);
  });
}

const beacon = vi.fn(() => true);
const fetchMock = vi.fn(() => Promise.resolve({} as Response));

beforeEach(() => {
  window.localStorage.clear();
  Object.defineProperty(document, 'visibilityState', { value: 'visible', configurable: true });
  process.env.NEXT_PUBLIC_TELEMETRY_ENABLED = 'true';
  process.env.NEXT_PUBLIC_EDITOR_PERF_TELEMETRY_RATE = '0.05';
  beacon.mockClear();
  fetchMock.mockClear();
  Object.defineProperty(navigator, 'sendBeacon', { value: beacon, configurable: true, writable: true });
  vi.stubGlobal('fetch', fetchMock);
});

afterEach(() => {
  Reflect.deleteProperty(navigator, 'sendBeacon');
  delete process.env.NEXT_PUBLIC_TELEMETRY_ENABLED;
  delete process.env.NEXT_PUBLIC_EDITOR_PERF_TELEMETRY_RATE;
  vi.unstubAllGlobals();
});

describe('per-frame cost', () => {
  it('adds less than 0.01 ms per recorded frame over a no-op baseline', () => {
    const aggregator = new PerfAggregator({ doc: standardDoc(), softwareGl: false });
    const N = 100_000;
    const perFrame: number[] = [];
    for (let run = 0; run < 5; run += 1) {
      let sink = 0;
      const baselineStart = performance.now();
      for (let i = 0; i < N; i += 1) sink += i & 7;
      const baselineEnd = performance.now();
      const recordStart = performance.now();
      for (let i = 0; i < N; i += 1) aggregator.recordFrame(16.6, 8.2, 3, 3, 2);
      const recordEnd = performance.now();
      expect(sink).toBeGreaterThan(0);
      perFrame.push((recordEnd - recordStart - (baselineEnd - baselineStart)) / N);
    }
    perFrame.sort((a, b) => a - b);
    expect(perFrame[Math.floor(perFrame.length / 2)]).toBeLessThan(0.01);
    expect(aggregator.summary().framesPresented).toBe(N * 5);
  });
});

describe('first frame after play or seek', () => {
  it('counts the frame as presented but records no frame time for it', () => {
    const aggregator = new PerfAggregator({ doc: standardDoc(), softwareGl: false });
    for (let i = 0; i < 3; i += 1) aggregator.recordFrame(null, 5, 1, 1, 0);
    for (let i = 0; i < 2; i += 1) aggregator.recordFrame(33, 5, 1, 1, 0);
    const summary = aggregator.summary();
    expect(summary.framesPresented).toBe(5);
    expect(summary.frameTimeMsP50).toBeGreaterThan(16);
  });
});

describe('sampling gate', () => {
  it('installs nothing at rate 0', () => {
    grant();
    expect(installPerfTelemetry({ doc: standardDoc(), softwareGl: false, rate: 0 })).toBeNull();
    hidePage();
    expect(beacon).not.toHaveBeenCalled();
    expect(fetchMock).not.toHaveBeenCalled();
  });

  it('installs at rate 1 and carries the sampled fraction', async () => {
    grant();
    const handle = installPerfTelemetry({ doc: standardDoc(), softwareGl: false, rate: 1 });
    expect(handle).not.toBeNull();
    expect(handle!.sampledFraction).toBe(1);
    handle!.recordFrame(16, 8, 2, 2, 3);
    hidePage();

    expect(beacon).toHaveBeenCalledTimes(1);
    const [path, blob] = beacon.mock.calls[0] as unknown as [string, Blob];
    expect(path).toBe(TELEMETRY_EVENTS_PATH);
    const body = JSON.parse(await blobText(blob)) as { events: { name: string; metrics: EditorPerfMetrics }[] };
    expect(body.events).toHaveLength(1);
    expect(body.events[0]!.name).toBe(PERF_SUMMARY_EVENT);
    expect(body.events[0]!.metrics.sampledFraction).toBe(1);
  });

  it('reads the rate from the build-time variable with a 0.05 default and 0..1 clamp', () => {
    delete process.env.NEXT_PUBLIC_EDITOR_PERF_TELEMETRY_RATE;
    expect(readPerfTelemetryRate()).toBe(0.05);
    process.env.NEXT_PUBLIC_EDITOR_PERF_TELEMETRY_RATE = '2';
    expect(readPerfTelemetryRate()).toBe(1);
    process.env.NEXT_PUBLIC_EDITOR_PERF_TELEMETRY_RATE = '-1';
    expect(readPerfTelemetryRate()).toBe(0);
  });
});

describe('one summary per session', () => {
  it('sends once on hide, beacon once, and the payload keys are exactly the schema', async () => {
    grant();
    const handle = installPerfTelemetry({ doc: standardDoc(), softwareGl: true, rate: 1 })!;
    handle.recordFrame(16, 8, 3, 2, 1);
    handle.recordGovernorStep(0.75);
    handle.recordSeek(40, false);
    handle.setDecodePath('worker');

    hidePage();
    hidePage();
    window.dispatchEvent(new Event('pagehide'));

    expect(beacon).toHaveBeenCalledTimes(1);
    expect(fetchMock).not.toHaveBeenCalled();
    const blob = (beacon.mock.calls[0] as unknown as [string, Blob])[1];
    const parsed = JSON.parse(await blobText(blob)) as { events: { name: string; metrics: Record<string, unknown> }[] };
    const metrics = parsed.events[0]!.metrics;
    expect(Object.keys(metrics).sort()).toEqual(EXPECTED_KEYS);
    expect(metrics.softwareGl).toBe(true);
    expect(metrics.decodePath).toBe('worker');
    expect(metrics.tracks).toBe(4);
    expect(metrics.videoTracks).toBe(2);
    expect(metrics.audioTracks).toBe(2);
    expect(metrics.clips).toBe(6);
    expect(metrics.captionClips).toBe(0);
    expect(metrics.seeks).toBe(1);
    expect(metrics.governorSteps).toBe(1);
    expect(metrics.governorEndScale).toBe(0.75);
    expect(String(metrics.sessionId)).toMatch(/^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/);
  });

  it('sends once on dispose (unmount) and never again', async () => {
    grant();
    const handle = installPerfTelemetry({ doc: standardDoc(), softwareGl: false, rate: 1 })!;
    handle.dispose();
    handle.dispose();
    expect(beacon).toHaveBeenCalledTimes(1);
    const body = JSON.parse(await blobText((beacon.mock.calls[0] as unknown as [string, Blob])[1])) as { events: unknown[] };
    expect(body.events).toHaveLength(1);
  });

  it('falls back to keepalive fetch when beacon is unavailable', async () => {
    grant();
    Reflect.deleteProperty(navigator, 'sendBeacon');
    const handle = installPerfTelemetry({ doc: standardDoc(), softwareGl: false, rate: 1 })!;
    handle.recordFrame(16, 8, 1, 1, 0);
    hidePage();

    expect(beacon).not.toHaveBeenCalled();
    expect(fetchMock).toHaveBeenCalledTimes(1);
    const call = fetchMock.mock.calls[0] as unknown as [string, { keepalive?: boolean; body?: string }];
    expect(call[0]).toBe(TELEMETRY_EVENTS_PATH);
    expect(call[1].keepalive).toBe(true);
  });
});

describe('gates', () => {
  it('sends nothing when the build has telemetry off', () => {
    grant();
    process.env.NEXT_PUBLIC_TELEMETRY_ENABLED = 'false';
    expect(installPerfTelemetry({ doc: standardDoc(), softwareGl: false, rate: 1 })).toBeNull();
    hidePage();
    expect(beacon).not.toHaveBeenCalled();
    expect(fetchMock).not.toHaveBeenCalled();
  });

  it('sends nothing without consent', () => {
    expect(installPerfTelemetry({ doc: standardDoc(), softwareGl: false, rate: 1 })).toBeNull();
    hidePage();
    expect(beacon).not.toHaveBeenCalled();
    expect(fetchMock).not.toHaveBeenCalled();
  });
});
