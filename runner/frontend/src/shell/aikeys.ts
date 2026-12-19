export interface AIKeysDoc {
  available: boolean;
  endpoint: string;
  model: string;
  keySaved: boolean;
  keyHint?: string;
  keyError?: string;
}

export interface AIKeysPatch {
  endpoint: string;
  model: string;
  apiKey?: string;
}

export interface AIKeysResult {
  ok: boolean;
  message?: string;
  doc: AIKeysDoc;
}

export const EMPTY_AI_KEYS: AIKeysDoc = { available: false, endpoint: "", model: "whisper-1", keySaved: false };

export type AIKeysAction = "save" | "test" | "remove";

export interface AIKeysForm {
  endpoint: string;
  model: string;
  apiKey: string;
}

export interface AIKeysOutcome {
  result: AIKeysResult | null;
  error: string | null;
  clearKey: boolean;
}

interface AIKeysCalls {
  aiKeysSave(patch: AIKeysPatch): Promise<AIKeysResult>;
  aiKeysTest(): Promise<AIKeysResult>;
  aiKeysRemove(): Promise<AIKeysResult>;
}

export async function performAIKeysAction(
  calls: AIKeysCalls, action: AIKeysAction, form: AIKeysForm,
): Promise<AIKeysOutcome> {
  try {
    let result: AIKeysResult;
    if (action === "save") {
      result = await calls.aiKeysSave({
        endpoint: form.endpoint, model: form.model, apiKey: form.apiKey || undefined,
      });
    } else if (action === "test") {
      result = await calls.aiKeysTest();
    } else {
      result = await calls.aiKeysRemove();
    }
    return { result, error: null, clearKey: result.ok && action !== "test" };
  } catch (err) {
    return { result: null, error: err instanceof Error ? err.message : String(err), clearKey: false };
  }
}

export function applyAIKeysAction(
  prev: AIKeysForm,
  doc: AIKeysDoc,
  action: AIKeysAction,
  ok: boolean,
  clearKey: boolean,
): AIKeysForm {
  if (!ok || action === "test") {
    return prev;
  }
  const apiKey = clearKey ? "" : prev.apiKey;
  if (action === "save") {
    return { endpoint: doc.endpoint, model: doc.model, apiKey };
  }
  return { ...prev, apiKey };
}
