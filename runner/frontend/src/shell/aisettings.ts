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

export const CAPABILITY_LABELS: Record<AICapability, string> = {
  voice: "Voice-over",
  video: "Video generation",
  image: "Image generation",
};

export function cardText(capability: AICapability, message: string): string {
  return CAPABILITY_LABELS[capability] + ": " + message;
}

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

export const CAP_READABLE_ERROR = "That spend cap isn't a dollar amount. Use a number like 2.50, or leave it empty for no limit.";

const CAP_PATTERN = /^\d+(\.\d{0,2})?$/;

export type CapUsdParse = { ok: true; value: number } | { ok: false };

export function parseCapUsd(raw: string): CapUsdParse {
  const s = raw.trim();
  if (s === "") {
    return { ok: true, value: 0 };
  }
  const normalized = s.replace(",", ".");
  if (!CAP_PATTERN.test(normalized)) {
    return { ok: false };
  }
  const n = Number(normalized);
  if (!Number.isFinite(n) || n < 0 || (n > 0 && Math.round(n * 100) / 100 === 0)) {
    return { ok: false };
  }
  return { ok: true, value: Math.round(n * 100) / 100 };
}

export function withKind(form: AISettingsForm, kind: string): AISettingsForm {
  const endpoint = AI_KINDS_WITH_ENDPOINT.includes(kind) ? form.endpoint : "";
  return { ...form, kind, endpoint };
}

export function isFormDirty(form: AISettingsForm, doc: AICapabilityDoc): boolean {
  const fresh = formFromDoc(doc);
  if (form.mode !== fresh.mode) return true;
  if (form.kind !== fresh.kind) return true;
  if (form.endpoint !== fresh.endpoint) return true;
  if (form.model !== fresh.model) return true;
  const cap = parseCapUsd(form.capUsd);
  if (!cap.ok) return true;
  return cap.value !== doc.capUsd;
}

export function adoptAllForms(doc: AISettingsDoc): Record<AICapability, AISettingsForm> {
  return {
    voice: formFromDoc(doc.voice),
    video: formFromDoc(doc.video),
    image: formFromDoc(doc.image),
  };
}

export function applyActionResult(
  prev: Record<AICapability, AISettingsForm>,
  doc: AISettingsDoc,
  capability: AICapability,
  action: AISettingsAction,
  ok: boolean,
): Record<AICapability, AISettingsForm> {
  if (!ok || action === "test") {
    return prev;
  }
  return { ...prev, [capability]: formFromDoc(doc[capability]) };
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
      const cap = parseCapUsd(form.capUsd);
      if (!cap.ok) {
        return { result: null, error: CAP_READABLE_ERROR, clearKey: false };
      }
      result = await calls.aiSettingsSave({
        capability, mode: form.mode, kind: form.kind, endpoint: form.endpoint, model: form.model,
        capUsd: cap.value, apiKey: form.apiKey || undefined,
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
