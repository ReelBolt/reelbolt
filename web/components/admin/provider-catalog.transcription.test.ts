import { describe, it, expect } from 'vitest';
import {
  CAPABILITIES_SERVED_BY_KIND,
  capabilityOptionsForKind,
  modelPlaceholderFor,
  modelSuggestions,
} from './provider-catalog';

describe('Scribe v2 transcription in the provider catalogue (mirrors InferenceProvidersController.IsUnsupportedCombination)', () => {
  it('offers Transcription for FalAi and refuses it for kinds without a speech-to-text API', () => {
    expect(CAPABILITIES_SERVED_BY_KIND.FalAi).toContain('Transcription');
    expect(capabilityOptionsForKind('FalAi').map((o) => o.value)).toContain('Transcription');
    expect(capabilityOptionsForKind('Anthropic').map((o) => o.value)).not.toContain('Transcription');
    expect(capabilityOptionsForKind('FalAi').map((o) => o.value)).not.toContain('Chat');
  });

  it('suggests and prefills the Scribe v2 endpoint for a FalAi transcription row', () => {
    expect(modelSuggestions('FalAi', 'Transcription')).toEqual(['fal-ai/elevenlabs/speech-to-text/scribe-v2']);
    expect(modelPlaceholderFor('FalAi', 'Transcription')).toBe('fal-ai/elevenlabs/speech-to-text/scribe-v2');
  });
});
