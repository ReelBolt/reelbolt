import { createElement } from "react";
import { renderToStaticMarkup } from "react-dom/server";
import { MantineProvider } from "@mantine/core";
import { describe, expect, it } from "vitest";
import { AIKeysView } from "../screens/AIKeys";
import type { AIKeysViewProps } from "../screens/AIKeys";
import { EMPTY_AI_KEYS, performAIKeysAction, applyAIKeysAction } from "./aikeys";
import type { AIKeysDoc, AIKeysForm, AIKeysPatch, AIKeysResult } from "./aikeys";

const noop = () => {};

function doc(over: Partial<AIKeysDoc> = {}): AIKeysDoc {
  return { ...EMPTY_AI_KEYS, available: true, endpoint: "https://api.example.com/v1", ...over };
}

function html(over: Partial<AIKeysViewProps> = {}): string {
  const props: AIKeysViewProps = {
    doc: doc(), form: { endpoint: "https://api.example.com/v1", model: "whisper-1", apiKey: "" },
    busy: false, message: null, onForm: noop, onAction: noop, ...over,
  };
  return renderToStaticMarkup(createElement(MantineProvider, null, createElement(AIKeysView, props)));
}

function calls(result: Partial<AIKeysResult> = {}) {
  const seen: { save: AIKeysPatch[]; test: number; remove: number } = { save: [], test: 0, remove: 0 };
  const full: AIKeysResult = { ok: true, doc: doc({ keySaved: true }), ...result };
  return {
    seen,
    aiKeysSave: async (p: AIKeysPatch) => { seen.save.push(p); return full; },
    aiKeysTest: async () => { seen.test += 1; return full; },
    aiKeysRemove: async () => { seen.remove += 1; return full; },
  };
}

const form = { endpoint: "https://api.example.com/v1", model: "whisper-1", apiKey: "x".repeat(16) + "1234" };

describe("AI keys view", () => {
  it("shows the three controls and never the key text", () => {
    const out = html({ doc: doc({ keySaved: true, keyHint: "...1234" }) });
    expect(out).toContain("Save");
    expect(out).toContain("Test");
    expect(out).toContain("Remove key");
    expect(out).toContain("Saved (...1234)");
    expect(out).not.toContain("xxxxxxxx");
  });

  it("disables Remove key when no key is saved", () => {
    expect(html()).toMatch(/<button[^>]*disabled[^>]*>(?:(?!<\/button>).)*Remove key/s);
    expect(html({ doc: doc({ keySaved: true }) })).not.toMatch(/<button[^>]*disabled[^>]*>(?:(?!<\/button>).)*Remove key/s);
  });

  it("shows the key error notice when the credential store failed", () => {
    const msg = "Your saved key could not be read from this computer's credential store.";
    expect(html({ doc: doc({ keyError: msg }) })).toContain("could not be read from this computer");
    expect(html()).not.toContain("could not be read");
  });

  it("shows the shell's message and the unavailable state", () => {
    expect(html({ message: { ok: false, text: "The provider rejected the key." } })).toContain("The provider rejected the key.");
    expect(html({ doc: EMPTY_AI_KEYS })).toContain("aren&#x27;t available");
  });
});

describe("AI keys actions", () => {
  it("save sends the typed key and clears it once saved", async () => {
    const c = calls();
    const out = await performAIKeysAction(c, "save", form);
    expect(c.seen.save).toEqual([{ endpoint: form.endpoint, model: form.model, apiKey: form.apiKey }]);
    expect(out.clearKey).toBe(true);
  });

  it("save without a typed key leaves the stored one alone", async () => {
    const c = calls();
    await performAIKeysAction(c, "save", { ...form, apiKey: "" });
    expect(c.seen.save[0].apiKey).toBeUndefined();
  });

  it("a failed save keeps what was typed", async () => {
    const c = calls({ ok: false, message: "No." });
    expect((await performAIKeysAction(c, "save", form)).clearKey).toBe(false);
  });

  it("test calls the test route and keeps the typed key", async () => {
    const c = calls();
    const out = await performAIKeysAction(c, "test", form);
    expect(c.seen.test).toBe(1);
    expect(out.clearKey).toBe(false);
  });

  it("remove calls the remove route", async () => {
    const c = calls({ doc: doc() });
    const out = await performAIKeysAction(c, "remove", form);
    expect(c.seen.remove).toBe(1);
    expect(out.result?.doc.keySaved).toBe(false);
  });

  it("turns a transport failure into a sentence", async () => {
    const c = { ...calls(), aiKeysTest: async () => { throw new Error("offline"); } };
    const out = await performAIKeysAction(c, "test", form);
    expect(out.result).toBeNull();
    expect(out.error).toBe("offline");
  });
});

describe("applyAIKeysAction rebuilds the form only on a successful save", () => {
  const saved: AIKeysDoc = { available: true, endpoint: "https://saved.example.com/v1", model: "whisper-1", keySaved: true, keyHint: "...1234" };

  it("keeps the typed address and model when a save fails", () => {
    const prev: AIKeysForm = { endpoint: "https://typed.example.com/v1", model: "typed-model", apiKey: "secret" };
    expect(applyAIKeysAction(prev, saved, "save", false, false)).toBe(prev);
  });

  it("rebuilds the form from the saved doc on a successful save", () => {
    const prev: AIKeysForm = { endpoint: "https://typed.example.com/v1", model: "typed-model", apiKey: "secret" };
    expect(applyAIKeysAction(prev, saved, "save", true, true)).toEqual({ endpoint: "https://saved.example.com/v1", model: "whisper-1", apiKey: "" });
  });

  it("keeps the form after a test and clears the key on a remove", () => {
    const prev: AIKeysForm = { endpoint: "https://saved.example.com/v1", model: "whisper-1", apiKey: "secret" };
    expect(applyAIKeysAction(prev, saved, "test", true, false)).toBe(prev);
    expect(applyAIKeysAction(prev, saved, "remove", true, true)).toEqual({ endpoint: "https://saved.example.com/v1", model: "whisper-1", apiKey: "" });
  });
});
