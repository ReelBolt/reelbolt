export type AICapability = "voice" | "video" | "image";
export type AIMode = "off" | "key" | "cloud";

export interface AICapabilityDoc {
  mode: AIMode;
  kind?: string;
  endpoint?: string;
  model?: string;
  capUsd: number;
  kinds: string[];
  keySaved: boolean;
  keyHint?: string;
  keyError?: string;
  cloudNotice?: string;
}

export interface AISettingsDoc {
  available: boolean;
  signedIn: boolean;
  voice: AICapabilityDoc;
  video: AICapabilityDoc;
  image: AICapabilityDoc;
}

export interface AISettingsPatch {
  capability: AICapability;
  mode: AIMode;
  kind: string;
  endpoint: string;
  model: string;
  capUsd: number;
  apiKey?: string;
}

export interface AISettingsResult {
  ok: boolean;
  message?: string;
  doc: AISettingsDoc;
}

export interface CloudAccountDoc {
  signedIn: boolean;
  ok: boolean;
  message?: string;
  billingEnabled: boolean;
  planName?: string;
  balanceCredits: number;
  voice: boolean;
  videoGeneration: boolean;
  imageGeneration: boolean;
}

const EMPTY_CAPABILITY: AICapabilityDoc = { mode: "off", capUsd: 0, kinds: [], keySaved: false };

export const EMPTY_AI_SETTINGS: AISettingsDoc = {
  available: false, signedIn: false, voice: EMPTY_CAPABILITY, video: EMPTY_CAPABILITY, image: EMPTY_CAPABILITY,
};

export const EMPTY_CLOUD_ACCOUNT: CloudAccountDoc = {
  signedIn: false, ok: false, billingEnabled: false, balanceCredits: 0, voice: false, videoGeneration: false, imageGeneration: false,
};

export const AI_KIND_LABELS: Record<string, string> = {
  "openai-compatible": "OpenAI-compatible",
  "fish-audio": "Fish Audio",
  fal: "fal",
  minimax: "MiniMax",
  higgsfield: "Higgsfield",
  comfyui: "ComfyUI (your own server)",
};

export const AI_KINDS_WITH_ENDPOINT = ["openai-compatible", "comfyui"];

export type AISettingsAction = "save" | "test" | "remove";

export interface AISettingsForm {
  mode: AIMode;
  kind: string;
  endpoint: string;
  model: string;
  capUsd: string;
  apiKey: string;
}

export function formFromDoc(doc: AICapabilityDoc): AISettingsForm {
  return {
    mode: doc.mode,
    kind: doc.kind ?? doc.kinds[0] ?? "",
    endpoint: doc.endpoint ?? "",
    model: doc.model ?? "",
    capUsd: doc.capUsd > 0 ? String(doc.capUsd) : "",
    apiKey: "",
  };
}

export function parseCapUsd(raw: string): number {
  const n = Number(raw.trim());
  return raw.trim() === "" || !Number.isFinite(n) ? 0 : n;
}

interface AISettingsCalls {
  aiSettingsSave(patch: AISettingsPatch): Promise<AISettingsResult>;
  aiSettingsTest(capability: AICapability): Promise<AISettingsResult>;
  aiSettingsRemoveKey(capability: AICapability): Promise<AISettingsResult>;
}

export interface AISettingsOutcome {
  result: AISettingsResult | null;
  error: string | null;
  clearKey: boolean;
}

export async function performAISettingsAction(
  calls: AISettingsCalls, capability: AICapability, action: AISettingsAction, form: AISettingsForm,
): Promise<AISettingsOutcome> {
  try {
    let result: AISettingsResult;
    if (action === "save") {
      result = await calls.aiSettingsSave({
        capability, mode: form.mode, kind: form.kind, endpoint: form.endpoint, model: form.model,
        capUsd: parseCapUsd(form.capUsd), apiKey: form.apiKey || undefined,
      });
    } else if (action === "test") {
      result = await calls.aiSettingsTest(capability);
    } else {
      result = await calls.aiSettingsRemoveKey(capability);
    }
    return { result, error: null, clearKey: result.ok && action !== "test" };
  } catch (err) {
    return { result: null, error: err instanceof Error ? err.message : String(err), clearKey: false };
  }
}

export function formatCredits(n: number): string {
  return Math.round(n * 100) / 100 + " credits";
}
