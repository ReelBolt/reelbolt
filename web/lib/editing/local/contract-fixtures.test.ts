/** @vitest-environment node */
import { readdirSync, readFileSync, statSync } from 'node:fs';
import type { AddressInfo } from 'node:net';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import Ajv2020 from 'ajv/dist/2020';
import { afterEach, describe, expect, it } from 'vitest';
import { assertInvariants } from '../engine/apply';
import { ANALYSIS_KINDS } from '../api/media-analysis';
import { DERIVATIVE_KINDS, MEDIA_CATEGORIES, MEDIA_KINDS } from '../media/types';
import { isEditTimelineSeedWarning } from '../sync/api';
import type { EditTimeline } from '../types';
import { isAiRefusalCode } from './ai';
import { fetchLocalCapabilities, LOCAL_CAPABILITIES_UNAVAILABLE, parseLocalCapabilities, TRANSCRIPTION_KEY_UNAVAILABLE_REASON, type CapabilityId } from './capabilities';
import { createContractStub, FIXTURE_DIR, parseRange, TOKEN_COOKIE } from '../../../scripts/local-contract-stub.mjs';

const SCHEMA_PATH = fileURLToPath(new URL('../../../../inference/src/ReelBolt.Engine.Core/Editing/EditTimeline.schema.json', import.meta.url));

const ALL_CAPABILITY_IDS: Record<CapabilityId, true> = {
  'ai-helpers': true,
  billing: true,
  avatars: true,
  'object-effects': true,
  objects: true,
  anchors: true,
  'hub-links': true,
  transcription: true,
  voice: true,
  'video-generation': true,
  'image-generation': true,
};

const LEGACY_CAPABILITY_IDS = Object.keys(ALL_CAPABILITY_IDS).filter((id) => id !== 'voice' && id !== 'video-generation' && id !== 'image-generation');

const load = (name: string): unknown => JSON.parse(readFileSync(path.join(FIXTURE_DIR, `${name}.json`), 'utf8'));
const isRecord = (value: unknown): value is Record<string, unknown> => typeof value === 'object' && value !== null && !Array.isArray(value);
const record = (value: unknown): Record<string, unknown> => {
  if (!isRecord(value)) throw new Error('not an object');
  return value;
};
const list = (value: unknown): unknown[] => {
  if (!Array.isArray(value)) throw new Error('not an array');
  return value;
};
const text = (value: unknown, label: string): string => {
  if (typeof value !== 'string' || value === '') throw new Error(`${label} is not a non-empty string`);
  return value;
};
const nullableText = (value: unknown, label: string): string | null => (value === null ? null : text(value, label));
const whole = (value: unknown, label: string): number => {
  if (typeof value !== 'number' || !Number.isInteger(value)) throw new Error(`${label} is not an integer`);
  return value;
};

const FRAMES = 60;
const validateDocument = new Ajv2020({ strict: false, allErrors: true, logger: false }).compile(JSON.parse(readFileSync(SCHEMA_PATH, 'utf8')));

function checkTimelineResponse(value: unknown): void {
  const response = record(value);
  text(response.id, 'id');
  text(response.projectId, 'projectId');
  text(response.name, 'name');
  whole(response.revision, 'revision');
  nullableText(response.seedStepResultId, 'seedStepResultId');
  text(response.createdAt, 'createdAt');
  text(response.updatedAt, 'updatedAt');
  expect(typeof response.canEdit).toBe('boolean');
  list(response.unplacedAnchors);
  if (response.seedWarning !== undefined && response.seedWarning !== null) expect(isEditTimelineSeedWarning(response.seedWarning)).toBe(true);
  const document = record(response.document);
  expect(document.id).toBe(response.id);
  expect(document.projectId).toBe(response.projectId);
  expect(validateDocument(document), JSON.stringify(validateDocument.errors)).toBe(true);
  const durations: Record<string, number> = {};
  for (const track of list(document.tracks)) {
    for (const item of list(record(track).items)) {
      const ref = record(record(item).assetRef);
      if (typeof ref.projectFileId === 'string') durations[ref.projectFileId] = FRAMES;
    }
  }
  assertInvariants(structuredClone(document) as unknown as EditTimeline, { sourceDurations: durations });
}

function checkRenderRow(value: unknown): void {
  const row = record(value);
  for (const key of ['executionId', 'workflowId', 'timelineId', 'status', 'preset', 'outputFileName']) text(row[key], key);
  expect(typeof row.hasOutput).toBe('boolean');
  expect(['Queued', 'Running', 'Passed', 'Failed', 'Cancelled']).toContain(row.status);
}

const mediaSizes = new Map(readdirSync(path.join(FIXTURE_DIR, 'media')).map((name) => [name, statSync(path.join(FIXTURE_DIR, 'media', name)).size]));

const validators: Record<string, () => void> = {
  'capabilities.available': () => {
    const parsed = parseLocalCapabilities(load('capabilities.available'));
    expect(Object.keys(parsed.features).sort()).toEqual([...LEGACY_CAPABILITY_IDS].sort());
    expect(Object.values(parsed.features).every((feature) => feature.available)).toBe(true);
  },
  'capabilities.unavailable': () => {
    const parsed = parseLocalCapabilities(load('capabilities.unavailable'));
    expect(Object.keys(parsed.features).sort()).toEqual([...LEGACY_CAPABILITY_IDS].sort());
    expect(Object.values(parsed.features).every((feature) => !feature.available && typeof feature.reason === 'string')).toBe(true);
    expect(parsed.features.transcription.reason).toBe('Add a transcription key in the ReelBolt app: Settings > AI keys.');
  },
  'capabilities.transcription-key-unavailable': () => {
    const parsed = parseLocalCapabilities(load('capabilities.transcription-key-unavailable'));
    expect(parsed.features.transcription).toEqual({ available: false, reason: TRANSCRIPTION_KEY_UNAVAILABLE_REASON });
  },
  'capabilities.malformed': () => {
    expect(() => parseLocalCapabilities(load('capabilities.malformed'))).toThrow(LOCAL_CAPABILITIES_UNAVAILABLE);
  },
  'edit-timeline': () => checkTimelineResponse(load('edit-timeline')),
  'edit-timelines': () => {
    const rows = list(load('edit-timelines'));
    expect(rows.length).toBeGreaterThan(0);
    for (const row of rows) {
      text(record(row).id, 'id');
      text(record(row).name, 'name');
      whole(record(row).revision, 'revision');
    }
    expect(record(rows[0]).id).toBe(record(load('edit-timeline')).id);
  },
  'edit-timeline-history': () => {
    const history = record(load('edit-timeline-history'));
    text(history.id, 'id');
    whole(history.currentRevision, 'currentRevision');
    list(history.entries);
    list(history.restorableRevisions).forEach((revision) => whole(revision, 'restorableRevision'));
  },
  'edit-timeline-versions': () => {
    const versions = list(record(load('edit-timeline-versions')).versions);
    for (const version of versions) {
      whole(record(version).revision, 'revision');
      text(record(version).cause, 'cause');
      text(record(version).createdAt, 'createdAt');
    }
  },
  'edit-timeline-renders': () => list(load('edit-timeline-renders')).forEach(checkRenderRow),
  'render-accepted': () => {
    const accepted = record(load('render-accepted'));
    for (const key of ['executionId', 'workflowId', 'timelineId', 'preset', 'outputFileName']) text(accepted[key], key);
    whole(accepted.revision, 'revision');
  },
  'render-passed': () => checkRenderRow(load('render-passed')),
  'patch-conflict': () => expect(whole(record(load('patch-conflict')).currentRevision, 'currentRevision')).toBeGreaterThan(0),
  'feature-refused': () => {
    const refused = record(load('feature-refused'));
    expect(refused.code).toBe('not_available_locally');
    expect(Object.keys(ALL_CAPABILITY_IDS)).toContain(refused.feature);
    text(refused.message, 'message');
  },
  'media-pool': () => {
    const pool = list(load('media-pool'));
    const files = list(load('files'));
    expect(pool).toHaveLength(files.length);
    for (const entry of pool) {
      const item = record(entry);
      expect(text(item.mediaRef, 'mediaRef')).toMatch(/^file:[0-9a-f-]{36}$/);
      expect(MEDIA_KINDS as readonly string[]).toContain(item.kind);
      expect(MEDIA_CATEGORIES as readonly string[]).toContain(item.category);
      expect(mediaSizes.get(text(item.fileName, 'fileName'))).toBe(item.sizeBytes);
      expect(item.filmstripUrl).toBe(`/api/v1/projects/${record(load('edit-timeline')).projectId}/media/${item.mediaRef}/filmstrip`);
      const probe = record(item.probe);
      for (const key of ['durationSec', 'fpsNum', 'fpsDen', 'width', 'height']) expect(typeof probe[key]).toBe('number');
      expect(typeof probe.videoCodec).toBe('string');
    }
  },
  files: () => {
    for (const entry of list(load('files'))) {
      const file = record(entry);
      expect(mediaSizes.get(text(file.fileName, 'fileName'))).toBe(file.sizeBytes);
      text(file.id, 'id');
    }
  },
  'media-derivatives': () => list(load('media-derivatives')),
  'media-filmstrip': () => list(record(record(load('media-filmstrip')).filmstrip).densities),
  transcription: () => {
    const status = record(load('transcription'));
    expect(typeof status.configured).toBe('boolean');
    text(status.providerHost, 'providerHost');
    text(status.model, 'model');
    expect(typeof status.consent).toBe('boolean');
    expect(status.consentedAt).toBeNull();
    expect(status.consentedHost === null || typeof status.consentedHost === 'string').toBe(true);
    expect('consentedHost' in status).toBe(true);
    expect(typeof status.keyUnavailable).toBe('boolean');
  },
  'ai-status': () => {
    const status = record(load('ai-status'));
    expect(['key', 'cloud', 'off']).toContain(status.mode);
    expect(typeof status.available).toBe('boolean');
    expect(status.reason).toBeNull();
    text(status.providerHost, 'providerHost');
    expect(status.cloud).toBe(false);
    expect(status.consent).toBe(false);
    expect(status.consentedAt).toBeNull();
    expect(status.consentedTo).toBeNull();
    expect(typeof status.capUsd).toBe('number');
  },
  'ai-status-video': () => {
    const status = record(load('ai-status-video'));
    expect(status.mode).toBe('key');
    text(status.providerHost, 'providerHost');
    for (const key of ['resolutions', 'aspectRatios']) {
      const labels = list(status[key]);
      expect(labels.length).toBeGreaterThan(0);
      for (const label of labels) text(label, key);
    }
  },
  'ai-estimate': () => {
    const answer = record(load('ai-estimate'));
    const estimate = record(answer.estimate);
    expect(estimate.kind).toBe('provider-usd');
    expect(typeof estimate.low).toBe('number');
    expect(typeof estimate.high).toBe('number');
    expect(answer.affordable).toBe(true);
  },
  'ai-estimate-cloud-refused': () => {
    const answer = record(load('ai-estimate-cloud-refused'));
    const estimate = record(answer.estimate);
    expect(estimate.kind).toBe('credits');
    expect(typeof estimate.balanceCredits).toBe('number');
    expect(answer.affordable).toBe(false);
    expect(isAiRefusalCode(text(answer.code, 'code'))).toBe(true);
    text(answer.message, 'message');
  },
  'ai-estimate-refused': () => {
    const answer = record(load('ai-estimate-refused'));
    expect(answer.estimate).toBeNull();
    expect(answer.affordable).toBe(false);
    expect(isAiRefusalCode(text(answer.code, 'code'))).toBe(true);
    text(answer.message, 'message');
  },
  'ai-start': () => {
    text(record(load('ai-start')).jobId, 'jobId');
  },
  'ai-start-request': () => {
    const request = record(load('ai-start-request'));
    record(request.params);
    expect(request.acceptEstimate).toBe(true);
    const accepted = record(request.acceptedEstimate);
    expect(['provider-usd', 'credits']).toContain(accepted.kind);
    expect(typeof accepted.high).toBe('number');
  },
  'ai-image-start-request': () => {
    const request = record(load('ai-image-start-request'));
    const params = record(request.params);
    expect(params.mode).toBe('generate');
    text(params.prompt, 'prompt');
    expect(params.sourceFileId).toBeUndefined();
    expect(request.acceptEstimate).toBe(true);
  },
  'ai-image-edit-start-request': () => {
    const request = record(load('ai-image-edit-start-request'));
    const params = record(request.params);
    expect(params.mode).toBe('edit');
    text(params.prompt, 'prompt');
    text(params.sourceFileId, 'sourceFileId');
    expect(request.acceptEstimate).toBe(true);
  },
  'ai-image-status': () => {
    const status = record(load('ai-image-status'));
    expect(status.mode).toBe('key');
    text(status.providerHost, 'providerHost');
    expect(status.aspectRatios).toBeNull();
  },
  'ai-image-status-cloud': () => {
    const status = record(load('ai-image-status-cloud'));
    expect(status.mode).toBe('cloud');
    expect(status.cloud).toBe(true);
    expect(status.providerHost).toBeNull();
  },
  'ai-image-estimate-unpriced': () => {
    const answer = record(load('ai-image-estimate-unpriced'));
    const estimate = record(answer.estimate);
    expect(estimate.low).toBeNull();
    expect(estimate.high).toBeNull();
  },
  'ai-image-job': () => {
    const job = record(load('ai-image-job'));
    expect(job.capability).toBe('image');
    expect(job.state).toBe('succeeded');
    text(job.fileId, 'fileId');
  },
  'ai-image-job-unrecognised': () => {
    const job = record(load('ai-image-job-unrecognised'));
    expect(job.capability).toBe('image');
    expect(job.state).toBe('succeeded');
    expect(job.errorCode).toBeNull();
    expect(job.messageCode).toBe('ai_result_format_unrecognised');
    text(job.message, 'message');
    text(job.fileId, 'fileId');
  },
  'ai-image-source-invalid': () => {
    const refusal = record(load('ai-image-source-invalid'));
    expect(isAiRefusalCode(text(refusal.code, 'code'))).toBe(true);
    text(refusal.message, 'message');
  },
  'ai-image-source-too-large': () => {
    const refusal = record(load('ai-image-source-too-large'));
    expect(isAiRefusalCode(text(refusal.code, 'code'))).toBe(true);
    text(refusal.message, 'message');
  },
  'capabilities.ai-image-available': () => {
    const parsed = parseLocalCapabilities({ engine: 'test', features: load('capabilities.ai-image-available') });
    expect(parsed.features['image-generation']).toEqual({ available: true, mode: 'key' });
  },
  'capabilities.ai-image-unavailable': () => {
    const parsed = parseLocalCapabilities({ engine: 'test', features: load('capabilities.ai-image-unavailable') });
    expect(parsed.features['image-generation']?.available).toBe(false);
    text(parsed.features['image-generation']?.reason, 'reason');
  },
  'ai-estimate-changed': () => {
    const refusal = record(load('ai-estimate-changed'));
    expect(text(refusal.code, 'code')).toBe('ai_estimate_changed');
    expect(isAiRefusalCode('ai_estimate_changed')).toBe(true);
    text(refusal.message, 'message');
    const estimate = record(refusal.estimate);
    expect(['provider-usd', 'credits']).toContain(estimate.kind);
    expect(typeof estimate.high).toBe('number');
  },
  'ai-job': () => {
    const job = record(load('ai-job'));
    text(job.jobId, 'jobId');
    expect(['voice', 'video']).toContain(job.capability);
    expect(job.state).toBe('succeeded');
    expect(job.errorCode).toBeNull();
    expect(job.message).toBeNull();
    text(job.fileId, 'fileId');
  },
  'ai-refusal': () => {
    const refusal = record(load('ai-refusal'));
    expect(isAiRefusalCode(text(refusal.code, 'code'))).toBe(true);
    text(refusal.message, 'message');
  },
  'capabilities.ai-available': () => {
    const parsed = parseLocalCapabilities({ engine: 'test', features: load('capabilities.ai-available') });
    expect(parsed.features.voice).toEqual({ available: true, mode: 'key' });
    expect(parsed.features['video-generation']).toEqual({ available: true, mode: 'cloud' });
  },
  'capabilities.ai-unavailable': () => {
    const parsed = parseLocalCapabilities({ engine: 'test', features: load('capabilities.ai-unavailable') });
    for (const feature of Object.values(parsed.features)) {
      expect(feature.available).toBe(false);
      expect(feature.mode).toBe('off');
      text(feature.reason, 'reason');
    }
  },
  'media-analysis': () => {
    const status = record(load('media-analysis'));
    text(status.mediaRef, 'mediaRef');
    expect(Object.keys(record(status.kinds)).sort()).toEqual([...ANALYSIS_KINDS].sort());
    for (const kind of Object.values(record(status.kinds))) expect(['none', 'queued', 'running', 'ready', 'failed', 'not_applicable']).toContain(record(kind).state);
  },
  'derivatives-request': () => {
    const answer = record(load('derivatives-request'));
    text(answer.mediaRef, 'mediaRef');
    for (const kind of list(answer.kinds)) expect(DERIVATIVE_KINDS as readonly unknown[]).toContain(kind);
    text(answer.requestedBy, 'requestedBy');
  },
  'media-bins': () => list(load('media-bins')),
  'media-annotations': () => list(load('media-annotations')),
  'editor-preferences': () => {
    const preferences = record(load('editor-preferences'));
    record(preferences.keymap);
    list(preferences.layouts);
  },
};

describe('the contract fixtures', () => {
  const names = readdirSync(FIXTURE_DIR)
    .filter((file) => file.endsWith('.json'))
    .map((file) => file.replace(/\.json$/, ''))
    .sort();

  it('are all covered by a validator and every validator has a fixture', () => {
    expect(names).toEqual(Object.keys(validators).sort());
  });

  it.each(Object.keys(validators))('%s matches the editor types and validators', (name) => {
    validators[name]();
  });

  it('keep the media fixtures small enough to commit', () => {
    for (const size of mediaSizes.values()) expect(size).toBeLessThan(200 * 1024);
  });
});

describe('the contract stub', () => {
  let close: (() => Promise<void>) | null = null;

  async function start(options: Parameters<typeof createContractStub>[0] = {}): Promise<string> {
    const { server } = createContractStub(options);
    await new Promise<void>((resolve) => server.listen(0, '127.0.0.1', resolve));
    close = () => new Promise<void>((resolve) => server.close(() => resolve()));
    return `http://127.0.0.1:${(server.address() as AddressInfo).port}`;
  }

  afterEach(async () => {
    await close?.();
    close = null;
  });

  const timeline = record(load('edit-timeline'));
  const projectPath = `/api/v1/projects/${timeline.projectId}`;
  const timelinePath = `${projectPath}/edit-timelines/${timeline.id}`;
  const capabilitiesVia = (origin: string): typeof fetch => (input, init) => fetch(`${origin}${String(input)}`, init);

  it('answers the capability modes the editor distinguishes', async () => {
    const available = await start({ capabilities: 'available' });
    expect((await fetchLocalCapabilities(capabilitiesVia(available))).features['ai-helpers'].available).toBe(true);
    await close?.();
    const unavailable = await start({ capabilities: 'unavailable' });
    expect((await fetchLocalCapabilities(capabilitiesVia(unavailable))).features['ai-helpers'].available).toBe(false);
    await close?.();
    for (const mode of ['malformed', 'down', 'not-json'] as const) {
      const origin = await start({ capabilities: mode });
      await expect(fetchLocalCapabilities(capabilitiesVia(origin))).rejects.toMatchObject({ code: LOCAL_CAPABILITIES_UNAVAILABLE });
      await close?.();
    }
  });

  it('refuses a stale baseRevision with 409 and a current revision, and advances on a good one', async () => {
    const origin = await start();
    const document = record(timeline.document);
    const patch = (baseRevision: number) =>
      fetch(`${origin}${timelinePath}`, { method: 'PATCH', headers: { 'content-type': 'application/json' }, body: JSON.stringify({ baseRevision, ops: [], document }) });
    const stale = await patch(0);
    expect(stale.status).toBe(409);
    expect(await stale.json()).toEqual({ currentRevision: 1 });
    const saved = await patch(1);
    expect(saved.status).toBe(200);
    expect(record(await saved.json()).revision).toBe(2);
    expect(record(await (await fetch(`${origin}${timelinePath}`)).json()).revision).toBe(2);
    expect(record(await (await fetch(`${origin}${timelinePath}/history`)).json()).currentRevision).toBe(2);
  });

  it('serves media with Range as 206 and an unsatisfiable range as 416', async () => {
    const origin = await start();
    const file = record(list(load('files'))[0]);
    const url = `${origin}${projectPath}/files/${file.id}/media`;
    const full = await fetch(url);
    expect(full.status).toBe(200);
    expect(full.headers.get('accept-ranges')).toBe('bytes');
    const part = await fetch(url, { headers: { Range: 'bytes=0-99' } });
    expect(part.status).toBe(206);
    expect(part.headers.get('content-range')).toBe(`bytes 0-99/${file.sizeBytes}`);
    expect((await part.arrayBuffer()).byteLength).toBe(100);
    const tail = await fetch(url, { headers: { Range: 'bytes=-10' } });
    expect(tail.headers.get('content-range')).toBe(`bytes ${Number(file.sizeBytes) - 10}-${Number(file.sizeBytes) - 1}/${file.sizeBytes}`);
    expect((await fetch(url, { headers: { Range: `bytes=${file.sizeBytes}-` } })).status).toBe(416);
    expect(parseRange('bytes=5-', 10)).toEqual({ start: 5, end: 9 });
    expect(parseRange('bytes=0-1,5-9', 10)).toEqual({ unsatisfiable: true });
    expect(parseRange('bytes=4-3', 10)).toEqual({ unsatisfiable: true });
    expect(parseRange('bytes=-0', 10)).toEqual({ unsatisfiable: true });
    expect(parseRange('bytes=-50', 10)).toEqual({ start: 0, end: 9 });
    expect(parseRange('items=0-3', 10)).toBeNull();
  });

  it('accepts only the token cookie when a token is set', async () => {
    const origin = await start({ token: 'secret' });
    expect((await fetch(`${origin}/api/v1/local/capabilities`)).status).toBe(401);
    expect((await fetch(`${origin}/api/v1/local/capabilities`, { headers: { Authorization: 'Bearer secret' } })).status).toBe(401);
    expect((await fetch(`${origin}/api/v1/local/capabilities`, { headers: { Cookie: `${TOKEN_COOKIE}=secret` } })).status).toBe(200);
  });

  it('answers a refused feature with the named code', async () => {
    const origin = await start();
    const refused = await fetch(`${origin}${timelinePath}/feature`);
    expect(refused.status).toBe(404);
    expect(record(await refused.json()).code).toBe('not_available_locally');
  });
});
