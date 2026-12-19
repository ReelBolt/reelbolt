import { createElement } from "react";
import { renderToStaticMarkup } from "react-dom/server";
import { MantineProvider } from "@mantine/core";
import { describe, expect, it } from "vitest";
import { AISettingsView } from "../screens/AISettings";
import type { AISettingsViewProps } from "../screens/AISettings";
import {
  EMPTY_AI_SETTINGS, EMPTY_CLOUD_ACCOUNT, formFromDoc, isFormDirty, parseCapUsd, performAISettingsAction,
  applyActionResult, cardText, withKind,
} from "./aisettings";
import type {
  AICapabilityDoc, AISettingsDoc, AISettingsForm, AISettingsPatch, AISettingsResult, CloudAccountDoc,
} from "./aisettings";

const noop = () => {};

function capability(over: Partial<AICapabilityDoc> = {}): AICapabilityDoc {
  return { mode: "off", capUsd: 0, kinds: ["openai-compatible", "fish-audio"], keySaved: false, ...over };
}

function settings(over: Partial<AISettingsDoc> = {}): AISettingsDoc {
  return { available: true, signedIn: true, voice: capability(), video: capability({ kinds: ["minimax", "comfyui"] }), image: capability({ kinds: ["openai-compatible", "fal"] }), ...over };
}

function html(over: Partial<AISettingsViewProps> = {}): string {
  const doc = over.doc ?? settings();
  const props: AISettingsViewProps = {
    doc, account: EMPTY_CLOUD_ACCOUNT,
    forms: { voice: formFromDoc(doc.voice), video: formFromDoc(doc.video), image: formFromDoc(doc.image) },
    busy: null, message: null, onForm: noop, onAction: noop, ...over,
  };
  return renderToStaticMarkup(createElement(MantineProvider, null, createElement(AISettingsView, props)));
}

function calls(result: Partial<AISettingsResult> = {}) {
  const seen: { save: AISettingsPatch[]; test: string[]; remove: string[] } = { save: [], test: [], remove: [] };
  const full: AISettingsResult = { ok: true, doc: settings(), ...result };
  return {
    seen,
    aiSettingsSave: async (p: AISettingsPatch) => { seen.save.push(p); return full; },
    aiSettingsTest: async (c: string) => { seen.test.push(c); return full; },
    aiSettingsRemoveKey: async (c: string) => { seen.remove.push(c); return full; },
  };
}

const form = { mode: "key" as const, kind: "openai-compatible", endpoint: "https://tts.example.com/v1", model: "tts-1", capUsd: "2.50", apiKey: "k".repeat(20) };

describe("voice and video settings view", () => {
  it("tells the user which action applies the changes", () => {
    expect(html({})).toContain("quit and reopen the ReelBolt app");
  });

  it("states the 1000 dollar spend limit", () => {
    const out = html({ doc: settings({ voice: capability({ mode: "key", kind: "openai-compatible" }) }) });
    expect(out).toContain("At most 1000");
  });

  it("lists both capabilities with the three sources", () => {
    const out = html();
    expect(out).toContain("Voice-over");
    expect(out).toContain("Video generation");
    expect(out).toContain("My own key");
    expect(out).toContain("ReelBolt cloud");
  });

  it("shows the key fields and the spend cap only in key mode", () => {
    expect(html()).not.toContain("API key");
    const out = html({ doc: settings({ voice: capability({ mode: "key", kind: "openai-compatible", keySaved: true, keyHint: "...1234" }) }) });
    expect(out).toContain("API key");
    expect(out).toContain("Most to spend on one action");
    expect(out).toContain("Saved (...1234)");
    expect(out).not.toContain("kkkkkkkk");
  });

  it("shows the sign-in notice for cloud mode when signed out", () => {
    const notice = "Sign in to ReelBolt to use the ReelBolt cloud: Settings > This computer.";
    const out = html({ doc: settings({ signedIn: false, voice: capability({ mode: "cloud", cloudNotice: notice }) }) });
    expect(out).toContain("Sign in to ReelBolt to use the ReelBolt cloud");
  });

  it("shows plan and balance when signed in, and the sentence when not", () => {
    const account: CloudAccountDoc = { signedIn: true, ok: true, billingEnabled: true, planName: "Pro", balanceCredits: 120.5, voice: true, videoGeneration: false, imageGeneration: true };
    const signedIn = html({ account });
    expect(signedIn).toContain("Plan: Pro");
    expect(signedIn).toContain("120.5 credits");
    expect(signedIn).toContain("Video generation not in your plan");
    expect(signedIn).toContain("Image generation included");
    expect(html({ doc: settings() })).toContain("Image generation");
    const out = html({ account: { ...EMPTY_CLOUD_ACCOUNT, message: "Sign in to ReelBolt to use the ReelBolt cloud." } });
    expect(out).toContain("Sign in to ReelBolt to use the ReelBolt cloud.");
  });

  it("shows the unavailable state", () => {
    expect(html({ doc: EMPTY_AI_SETTINGS })).toContain("aren&#x27;t available");
  });
});

describe("voice and video settings actions", () => {
  it("save sends the capability, cap as a number and the typed key", async () => {
    const c = calls();
    const out = await performAISettingsAction(c, "voice", "save", form);
    expect(c.seen.save).toEqual([{
      capability: "voice", mode: "key", kind: "openai-compatible", endpoint: form.endpoint,
      model: "tts-1", capUsd: 2.5, apiKey: form.apiKey,
    }]);
    expect(out.clearKey).toBe(true);
  });

  it("an empty cap means no cap and an empty key leaves the stored one", async () => {
    const c = calls();
    await performAISettingsAction(c, "video", "save", { ...form, capUsd: "", apiKey: "" });
    expect(c.seen.save[0].capUsd).toBe(0);
    expect(c.seen.save[0].apiKey).toBeUndefined();
  });

  it("a failed save keeps what was typed", async () => {
    const c = calls({ ok: false, message: "No." });
    expect((await performAISettingsAction(c, "voice", "save", form)).clearKey).toBe(false);
  });

  it("test and remove address the capability", async () => {
    const c = calls();
    await performAISettingsAction(c, "video", "test", form);
    await performAISettingsAction(c, "voice", "remove", form);
    expect(c.seen.test).toEqual(["video"]);
    expect(c.seen.remove).toEqual(["voice"]);
  });

  it("turns a transport failure into a sentence", async () => {
    const c = { ...calls(), aiSettingsTest: async () => { throw new Error("offline"); } };
    const out = await performAISettingsAction(c, "voice", "test", form);
    expect(out.result).toBeNull();
    expect(out.error).toBe("offline");
  });
});

describe("switching the provider clears the address it does not own", () => {
  const base: AISettingsForm = { mode: "key", kind: "openai-compatible", endpoint: "https://api.openai.com/v1", model: "m", capUsd: "", apiKey: "" };

  it("clears the hidden address when switching to a default-address provider", () => {
    const next = withKind(base, "fal");
    expect(next.kind).toBe("fal");
    expect(next.endpoint).toBe("");
    expect(withKind(base, "minimax").endpoint).toBe("");
    expect(withKind(base, "higgsfield").endpoint).toBe("");
  });

  it("keeps the address when switching between providers that need one", () => {
    const next = withKind(base, "comfyui");
    expect(next.kind).toBe("comfyui");
    expect(next.endpoint).toBe("https://api.openai.com/v1");
  });
});

describe("parseCapUsd", () => {
  it("accepts a comma as the decimal separator", () => {
    expect(parseCapUsd("5,50")).toEqual({ ok: true, value: 5.5 });
    expect(parseCapUsd("5.50")).toEqual({ ok: true, value: 5.5 });
  });

  it("refuses unreadable text instead of a silent no-cap", () => {
    expect(parseCapUsd("$5").ok).toBe(false);
    expect(parseCapUsd("1,000").ok).toBe(false);
    expect(parseCapUsd("abc").ok).toBe(false);
  });

  it("refuses a positive value that rounds to zero", () => {
    expect(parseCapUsd("0.001").ok).toBe(false);
    expect(parseCapUsd("0.004").ok).toBe(false);
  });

  it("keeps empty and exact zero as no cap, and whole dollars as themselves", () => {
    expect(parseCapUsd("")).toEqual({ ok: true, value: 0 });
    expect(parseCapUsd("0")).toEqual({ ok: true, value: 0 });
    expect(parseCapUsd("1000")).toEqual({ ok: true, value: 1000 });
  });
});

describe("a save with a cap that is not a dollar amount", () => {
  it("is refused before it is sent", async () => {
    const c = calls();
    const out = await performAISettingsAction(c, "voice", "save", { ...form, capUsd: "$5" });
    expect(c.seen.save).toEqual([]);
    expect(out.result).toBeNull();
    expect(out.error).toContain("spend cap");
  });
});

describe("applyActionResult rebuilds only the acted card on success", () => {
  const doc = settings();

  it("keeps the other cards' edits when one card is saved", () => {
    const prev = {
      voice: { ...formFromDoc(doc.voice), model: "typed-voice" },
      video: { ...formFromDoc(doc.video), model: "typed-video" },
      image: formFromDoc(doc.image),
    };
    const next = applyActionResult(prev, doc, "video", "save", true);
    expect(next.video).toEqual(formFromDoc(doc.video));
    expect(next.video.model).not.toBe("typed-video");
    expect(next.voice).toEqual(prev.voice);
    expect(next.image).toEqual(prev.image);
  });

  it("keeps the typed values when a save fails", () => {
    const prev = {
      voice: { ...formFromDoc(doc.voice), model: "typed-voice", capUsd: "9.99" },
      video: formFromDoc(doc.video),
      image: formFromDoc(doc.image),
    };
    expect(applyActionResult(prev, doc, "voice", "save", false)).toBe(prev);
  });

  it("leaves the form alone after a test", () => {
    const prev = { voice: { ...formFromDoc(doc.voice), model: "typed" }, video: formFromDoc(doc.video), image: formFromDoc(doc.image) };
    expect(applyActionResult(prev, doc, "voice", "test", true)).toBe(prev);
  });
});

describe("isFormDirty", () => {
  it("is false for a fresh form and true once an editable field differs", () => {
    const doc = capability({ mode: "key", kind: "openai-compatible", endpoint: "https://x.example/v1", model: "m", capUsd: 2.5 });
    const fresh = formFromDoc(doc);
    expect(isFormDirty(fresh, doc)).toBe(false);
    expect(isFormDirty({ ...fresh, model: "m2" }, doc)).toBe(true);
    expect(isFormDirty({ ...fresh, capUsd: "3.00" }, doc)).toBe(true);
    expect(isFormDirty({ ...fresh, endpoint: "https://y.example/v1" }, doc)).toBe(true);
    expect(isFormDirty({ ...fresh, mode: "cloud" }, doc)).toBe(true);
  });
});

describe("the Test button", () => {
  const testBtn = /<button[^>]*>(?:(?!<\/button>).)*Test/s;
  const testBtnDisabled = /<button[^>]*disabled[^>]*>(?:(?!<\/button>).)*Test/s;

  it("is hidden for providers that can't be tested here", () => {
    const doc = settings({ voice: capability({ mode: "key", kind: "fish-audio" }) });
    expect(html({ doc })).not.toMatch(testBtn);
  });

  it("is shown and enabled for a clean openai-compatible form", () => {
    const doc = settings({ voice: capability({ mode: "key", kind: "openai-compatible" }) });
    const out = html({ doc });
    expect(out).toMatch(testBtn);
    expect(out).not.toMatch(testBtnDisabled);
  });

  it("is disabled while the form is dirty", () => {
    const doc = settings({ voice: capability({ mode: "key", kind: "openai-compatible" }) });
    const forms = { voice: { ...formFromDoc(doc.voice), model: "changed" }, video: formFromDoc(doc.video), image: formFromDoc(doc.image) };
    expect(html({ doc, forms })).toMatch(testBtnDisabled);
  });
});

describe("section identity", () => {
  it("titles the section for all three capabilities", () => {
    expect(html({})).toContain("AI providers");
  });

  it("no longer titles it after only voice and video", () => {
    expect(html({})).not.toContain("Voice and video");
  });
});

describe("cardText names the card in a message", () => {
  it("prepends the card label", () => {
    expect(cardText("video", "Saved.")).toBe("Video generation: Saved.");
    expect(cardText("image", "Add the API key first.")).toBe("Image generation: Add the API key first.");
  });
});
