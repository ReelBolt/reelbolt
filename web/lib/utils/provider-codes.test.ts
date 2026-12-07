import { describe, expect, it } from 'vitest';
import { providerCodeCapability } from './provider-codes';

describe('providerCodeCapability', () => {
  it.each([
    ['NO_CHAT_PROVIDER', 'chat'],
    ['no_chat_provider', 'chat'],
    ['NO_VISION_PROVIDER', 'vision'],
    ['NO_TRANSCRIPTION_PROVIDER', 'transcription'],
    ['NO_EMBEDDING_PROVIDER', 'embedding'],
    ['NO_IMAGE_PROVIDER', 'image'],
    ['NO_AUDIO_PROVIDER', 'voice'],
    ['no_speech_provider', 'voice'],
    ['NO_AUDIO_ISOLATION_PROVIDER', 'audioIsolation'],
    ['NO_VIDEO_ENHANCE_PROVIDER', 'videoEnhance'],
    ['SEGMENTATION_NO_PROVIDER', 'segmentation'],
    ['IMAGE_ERASE_PROVIDER_UNAVAILABLE', 'image'],
    ['IMAGE_UPSCALE_NO_PROVIDER', 'image'],
  ])('maps %s to %s', (code, capability) => {
    expect(providerCodeCapability(code)).toBe(capability);
  });

  it('ignores any other code', () => {
    expect(providerCodeCapability('INPUT_MISSING')).toBeNull();
    expect(providerCodeCapability(null)).toBeNull();
  });
});
