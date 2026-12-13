import { describe, expect, it } from 'vitest';
import {
  capabilityOf,
  fetchLocalCapabilities,
  LOCAL_CAPABILITIES_PATH,
  LOCAL_CAPABILITIES_UNAVAILABLE,
  LocalCapabilitiesError,
  parseLocalCapabilities,
} from './capabilities';

const good = { engine: 'local-1', features: { billing: { available: false, reason: 'Needs ReelBolt cloud' }, anchors: { available: true } } };

const answer = (body: unknown, init?: ResponseInit): typeof fetch => async () => new Response(JSON.stringify(body), init);

describe('fetchLocalCapabilities', () => {
  it('reads the capability list from the engine', async () => {
    let asked = '';
    const fake: typeof fetch = async (input) => {
      asked = String(input);
      return new Response(JSON.stringify(good));
    };
    const caps = await fetchLocalCapabilities(fake);
    expect(asked).toBe(LOCAL_CAPABILITIES_PATH);
    expect(caps.engine).toBe('local-1');
    expect(capabilityOf(caps, 'billing')).toEqual({ available: false, reason: 'Needs ReelBolt cloud' });
    expect(capabilityOf(caps, 'anchors')).toEqual({ available: true });
  });

  it('names a missing endpoint', async () => {
    const error = await fetchLocalCapabilities(answer({}, { status: 404 })).catch((e: unknown) => e);
    expect(error).toBeInstanceOf(LocalCapabilitiesError);
    expect((error as LocalCapabilitiesError).code).toBe(LOCAL_CAPABILITIES_UNAVAILABLE);
  });

  it('names a network failure', async () => {
    const down: typeof fetch = async () => {
      throw new TypeError('offline');
    };
    await expect(fetchLocalCapabilities(down)).rejects.toThrow(LOCAL_CAPABILITIES_UNAVAILABLE);
  });

  it('names a body that is not JSON', async () => {
    const html: typeof fetch = async () => new Response('<html></html>');
    await expect(fetchLocalCapabilities(html)).rejects.toThrow(LOCAL_CAPABILITIES_UNAVAILABLE);
  });

  it.each([
    ['not an object', []],
    ['no engine', { features: {} }],
    ['no features', { engine: 'x' }],
    ['a feature without a boolean', { engine: 'x', features: { billing: { available: 'no' } } }],
    ['a reason that is not text', { engine: 'x', features: { billing: { available: false, reason: 3 } } }],
  ])('rejects a bad shape: %s', (_name, body) => {
    expect(() => parseLocalCapabilities(body)).toThrow(LocalCapabilitiesError);
  });
});

describe('capabilityOf', () => {
  it('treats a feature the engine did not list as unavailable', () => {
    expect(capabilityOf(parseLocalCapabilities(good), 'avatars')).toEqual({ available: false });
  });
});
