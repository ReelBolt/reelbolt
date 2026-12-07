import type {
  CreateInferenceModelRequest,
  InferenceProviderCapability,
  InferenceProviderKind,
} from '@/lib/types/inference-provider';

export interface ProviderPresetModel {
  modelCode: string;
  displayName: string;
  capabilities: InferenceProviderCapability[];
}

export interface ProviderPreset {
  id: string;
  name: string;
  kind: InferenceProviderKind;
  endpoint: string;
  keyUrl: string;
  models: ProviderPresetModel[];
}

export const PROVIDER_PRESETS: ProviderPreset[] = [
  {
    id: 'openai',
    name: 'OpenAI',
    kind: 'OpenAICompatible',
    endpoint: 'https://api.openai.com/v1',
    keyUrl: 'https://platform.openai.com/api-keys',
    models: [
      { modelCode: 'gpt-4.1', displayName: 'GPT-4.1', capabilities: ['Chat', 'Vision'] },
      { modelCode: 'whisper-1', displayName: 'Whisper', capabilities: ['Transcription'] },
      { modelCode: 'text-embedding-3-small', displayName: 'Embedding 3 small', capabilities: ['Embedding'] },
    ],
  },
  {
    id: 'anthropic',
    name: 'Anthropic',
    kind: 'Anthropic',
    endpoint: 'https://api.anthropic.com',
    keyUrl: 'https://console.anthropic.com/settings/keys',
    models: [{ modelCode: 'claude-sonnet-4-5', displayName: 'Claude Sonnet', capabilities: ['Chat', 'Vision'] }],
  },
  {
    id: 'gemini',
    name: 'Gemini',
    kind: 'Gemini',
    endpoint: 'https://generativelanguage.googleapis.com',
    keyUrl: 'https://aistudio.google.com/apikey',
    models: [{ modelCode: 'gemini-2.5-flash', displayName: 'Gemini Flash', capabilities: ['Chat', 'Vision'] }],
  },
  {
    id: 'deepseek',
    name: 'DeepSeek',
    kind: 'DeepSeek',
    endpoint: 'https://api.deepseek.com',
    keyUrl: 'https://platform.deepseek.com/api_keys',
    models: [{ modelCode: 'deepseek-chat', displayName: 'DeepSeek Chat', capabilities: ['Chat'] }],
  },
  {
    id: 'fal',
    name: 'fal.ai',
    kind: 'FalAi',
    endpoint: 'https://fal.run',
    keyUrl: 'https://fal.ai/dashboard/keys',
    models: [
      { modelCode: 'fal-ai/flux/dev', displayName: 'FLUX dev', capabilities: ['ImageGeneration'] },
      { modelCode: 'fal-ai/kling-video/v2/master/text-to-video', displayName: 'Kling video', capabilities: ['VideoGeneration'] },
    ],
  },
  {
    id: 'fish',
    name: 'Fish Audio',
    kind: 'FishAudio',
    endpoint: 'https://api.fish.audio',
    keyUrl: 'https://fish.audio/go-api/api-keys',
    models: [{ modelCode: 'speech-1.6', displayName: 'Fish speech', capabilities: ['SpeechSynthesis'] }],
  },
  {
    id: 'minimax',
    name: 'MiniMax',
    kind: 'MiniMax',
    endpoint: 'https://api.minimax.io',
    keyUrl: 'https://www.minimax.io/platform/user-center/basic-information/interface-key',
    models: [
      { modelCode: 'speech-02-hd', displayName: 'MiniMax speech', capabilities: ['SpeechSynthesis'] },
      { modelCode: 'image-01', displayName: 'MiniMax image', capabilities: ['ImageGeneration'] },
    ],
  },
];

export function presetModels(preset: ProviderPreset, heldDefaults: ReadonlySet<string> = new Set()): CreateInferenceModelRequest[] {
  const claimed = new Set(heldDefaults);
  return preset.models.map((m) => ({
    modelCode: m.modelCode,
    displayName: m.displayName,
    isEnabled: true,
    capabilities: m.capabilities.map((capability) => {
      const isDefault = !claimed.has(capability);
      claimed.add(capability);
      return { capability, isDefault, isEnabled: true };
    }),
  }));
}

export function heldDefaultCapabilities(providers: ReadonlyArray<{ models: ReadonlyArray<{ capabilities: ReadonlyArray<{ capability: string; isDefault: boolean }> }> }>): Set<string> {
  const held = new Set<string>();
  for (const provider of providers) for (const model of provider.models) for (const c of model.capabilities) if (c.isDefault) held.add(c.capability);
  return held;
}
