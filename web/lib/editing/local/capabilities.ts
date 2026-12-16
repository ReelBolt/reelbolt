export const LOCAL_CAPABILITIES_PATH = '/api/v1/local/capabilities';
export const LOCAL_CAPABILITIES_UNAVAILABLE = 'LOCAL_CAPABILITIES_UNAVAILABLE';

export type CapabilityId =
  | 'ai-helpers'
  | 'billing'
  | 'avatars'
  | 'object-effects'
  | 'objects'
  | 'anchors'
  | 'hub-links'
  | 'transcription'
  | 'voice'
  | 'video-generation'
  | 'image-generation';

export const TRANSCRIPTION_KEY_UNAVAILABLE_REASON =
  "The ReelBolt app could not read your saved key from the computer's credential store. Open Settings > AI keys and enter it again.";

export type CapabilityMode = 'key' | 'cloud' | 'off';

export interface Capability {
  available: boolean;
  reason?: string;
  mode?: CapabilityMode;
}

export interface LocalCapabilities {
  engine: string;
  features: Record<string, Capability>;
}

export class LocalCapabilitiesError extends Error {
  readonly code = LOCAL_CAPABILITIES_UNAVAILABLE;

  constructor(detail: string) {
    super(`${LOCAL_CAPABILITIES_UNAVAILABLE}: ${detail}`);
    this.name = 'LocalCapabilitiesError';
  }
}

const isRecord = (value: unknown): value is Record<string, unknown> =>
  typeof value === 'object' && value !== null && !Array.isArray(value);

export function parseLocalCapabilities(raw: unknown): LocalCapabilities {
  if (!isRecord(raw)) throw new LocalCapabilitiesError('the answer is not an object');
  if (typeof raw.engine !== 'string') throw new LocalCapabilitiesError('"engine" is missing');
  if (!isRecord(raw.features)) throw new LocalCapabilitiesError('"features" is missing');
  const features: Record<string, Capability> = {};
  for (const [id, value] of Object.entries(raw.features)) {
    if (!isRecord(value) || typeof value.available !== 'boolean') {
      throw new LocalCapabilitiesError(`feature "${id}" has no boolean "available"`);
    }
    if (value.reason !== undefined && typeof value.reason !== 'string') {
      throw new LocalCapabilitiesError(`feature "${id}" has a non-text "reason"`);
    }
    const mode = value.mode === 'key' || value.mode === 'cloud' || value.mode === 'off' ? value.mode : undefined;
    features[id] = {
      available: value.available,
      ...(value.reason === undefined ? {} : { reason: value.reason }),
      ...(mode === undefined ? {} : { mode }),
    };
  }
  return { engine: raw.engine, features };
}

export async function fetchLocalCapabilities(fetchImpl: typeof fetch = fetch): Promise<LocalCapabilities> {
  let response: Response;
  try {
    response = await fetchImpl(LOCAL_CAPABILITIES_PATH, { headers: { Accept: 'application/json' } });
  } catch (error) {
    throw new LocalCapabilitiesError(error instanceof Error ? error.message : 'the request failed');
  }
  if (!response.ok) throw new LocalCapabilitiesError(`the engine answered ${response.status}`);
  let body: unknown;
  try {
    body = await response.json();
  } catch {
    throw new LocalCapabilitiesError('the answer is not JSON');
  }
  return parseLocalCapabilities(body);
}

export function capabilityOf(capabilities: LocalCapabilities, id: CapabilityId): Capability {
  return capabilities.features[id] ?? { available: false };
}
