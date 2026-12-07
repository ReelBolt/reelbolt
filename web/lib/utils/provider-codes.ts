export const CONNECT_PROVIDERS_HREF = '/org/inference-providers';

export type ConnectCapability =
  | 'chat'
  | 'vision'
  | 'transcription'
  | 'embedding'
  | 'image'
  | 'voice'
  | 'audioIsolation'
  | 'videoEnhance'
  | 'segmentation';

const CODE_CAPABILITY: Record<string, ConnectCapability> = {
  NO_CHAT_PROVIDER: 'chat',
  NO_VISION_PROVIDER: 'vision',
  NO_TRANSCRIPTION_PROVIDER: 'transcription',
  NO_EMBEDDING_PROVIDER: 'embedding',
  NO_IMAGE_PROVIDER: 'image',
  NO_AUDIO_PROVIDER: 'voice',
  NO_AUDIO_ISOLATION_PROVIDER: 'audioIsolation',
  NO_VIDEO_ENHANCE_PROVIDER: 'videoEnhance',
  SEGMENTATION_NO_PROVIDER: 'segmentation',
  NO_SPEECH_PROVIDER: 'voice',
};

const IMAGE_PROVIDER_CODE = /^IMAGE_[A-Z_]+_(?:PROVIDER_UNAVAILABLE|NO_PROVIDER)$/;

/** The capability a "no provider" refusal code is about, or null when the code is something else. */
export function providerCodeCapability(code: string | null | undefined): ConnectCapability | null {
  if (!code) return null;
  const key = code.trim().toUpperCase();
  if (IMAGE_PROVIDER_CODE.test(key)) return 'image';
  return CODE_CAPABILITY[key] ?? null;
}
