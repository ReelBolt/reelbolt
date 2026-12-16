import { useCallback, useEffect, useState } from "react";
import { Button, PasswordInput, SegmentedControl, Select, TextInput } from "@mantine/core";
import type { Bridge } from "../shell/bridge";
import {
  AI_KINDS_WITH_ENDPOINT, AI_KIND_LABELS, EMPTY_AI_SETTINGS, EMPTY_CLOUD_ACCOUNT,
  formFromDoc, formatCredits, performAISettingsAction,
} from "../shell/aisettings";
import type {
  AICapability, AICapabilityDoc, AIMode, AISettingsAction, AISettingsDoc, AISettingsForm, CloudAccountDoc,
} from "../shell/aisettings";
import { Notice, Row, Section, Surface } from "../ui/kit";

const CAPABILITY_LABELS: Record<AICapability, string> = { voice: "Voice-over", video: "Video generation", image: "Image generation" };

const MODE_OPTIONS = [
  { value: "off", label: "Off" },
  { value: "key", label: "My own key" },
  { value: "cloud", label: "ReelBolt cloud" },
];

export function CloudAccountRow({ account }: { account: CloudAccountDoc }) {
  if (!account.signedIn) {
    return (
      <Row label="ReelBolt cloud" stack>
        <Notice tone="plain">{account.message ?? "Sign in to ReelBolt in This computer to use the cloud."}</Notice>
      </Row>
    );
  }
  if (!account.ok) {
    return (
      <Row label="ReelBolt cloud" stack>
        <Notice tone="bad">{account.message ?? "Couldn't read your ReelBolt account."}</Notice>
      </Row>
    );
  }
  return (
    <Row label="ReelBolt cloud" stack>
      <div style={{ display: "flex", flexDirection: "column", gap: 4 }}>
        <span>Plan: {account.planName}</span>
        {account.billingEnabled ? <span>Balance: {formatCredits(account.balanceCredits)}</span> : null}
        <span>
          Voice-over {account.voice ? "included" : "not in your plan"}. Video generation{" "}
          {account.videoGeneration ? "included" : "not in your plan"}. Image generation{" "}
          {account.imageGeneration ? "included" : "not in your plan"}.
        </span>
      </div>
    </Row>
  );
}

export interface CapabilityCardProps {
  capability: AICapability;
  doc: AICapabilityDoc;
  form: AISettingsForm;
  busy: boolean;
  onForm: (next: AISettingsForm) => void;
  onAction: (action: AISettingsAction) => void;
}

export function CapabilityCard(p: CapabilityCardProps) {
  const { doc, form } = p;
  const keyNote = doc.keySaved
    ? "Saved" + (doc.keyHint ? " (" + doc.keyHint + ")" : "") + ". Paste a new one to replace it."
    : "Not saved yet.";
  const needsEndpoint = AI_KINDS_WITH_ENDPOINT.includes(form.kind);
  return (
    <Row label={CAPABILITY_LABELS[p.capability]} stack>
      <div style={{ display: "flex", flexDirection: "column", gap: 12, marginTop: 8 }}>
        <SegmentedControl
          data={MODE_OPTIONS}
          value={form.mode}
          onChange={(v) => p.onForm({ ...form, mode: v as AIMode })}
          aria-label={CAPABILITY_LABELS[p.capability] + " source"}
        />
        {form.mode === "cloud" && doc.cloudNotice ? <Notice tone="bad">{doc.cloudNotice}</Notice> : null}
        {form.mode === "key" ? (
          <>
            <Select
              label="Provider"
              data={doc.kinds.map((k) => ({ value: k, label: AI_KIND_LABELS[k] ?? k }))}
              value={form.kind}
              onChange={(v) => p.onForm({ ...form, kind: v ?? form.kind })}
              allowDeselect={false}
            />
            {needsEndpoint ? (
              <TextInput
                label="Provider address"
                placeholder="https://api.openai.com/v1"
                value={form.endpoint}
                onChange={(e) => p.onForm({ ...form, endpoint: e.currentTarget.value })}
                autoCapitalize="off"
              />
            ) : null}
            <TextInput
              label="Model"
              value={form.model}
              onChange={(e) => p.onForm({ ...form, model: e.currentTarget.value })}
              autoCapitalize="off"
            />
            <PasswordInput
              label="API key"
              description={keyNote}
              value={form.apiKey}
              onChange={(e) => p.onForm({ ...form, apiKey: e.currentTarget.value })}
              autoComplete="off"
            />
            <TextInput
              label="Most to spend on one action (USD)"
              description="Leave empty for no limit. At most 1000. An estimate above it is refused."
              value={form.capUsd}
              onChange={(e) => p.onForm({ ...form, capUsd: e.currentTarget.value })}
              inputMode="decimal"
            />
            {doc.keyError ? <Notice tone="bad">{doc.keyError}</Notice> : null}
          </>
        ) : null}
        <div style={{ display: "flex", gap: 8, flexWrap: "wrap" }}>
          <Button size="sm" loading={p.busy} onClick={() => p.onAction("save")}>
            Save
          </Button>
          {form.mode === "key" ? (
            <>
              <Button variant="default" size="sm" disabled={p.busy} onClick={() => p.onAction("test")}>
                Test
              </Button>
              <Button
                variant="default" size="sm" disabled={p.busy || !doc.keySaved}
                onClick={() => p.onAction("remove")}
              >
                Remove key
              </Button>
            </>
          ) : null}
        </div>
      </div>
    </Row>
  );
}

export interface AISettingsViewProps {
  doc: AISettingsDoc;
  account: CloudAccountDoc;
  forms: Record<AICapability, AISettingsForm>;
  busy: AICapability | null;
  message: { ok: boolean; text: string } | null;
  onForm: (capability: AICapability, next: AISettingsForm) => void;
  onAction: (capability: AICapability, action: AISettingsAction) => void;
}

export function AISettingsView(p: AISettingsViewProps) {
  return (
    <Section
      id="ai-settings"
      title="Voice and video"
      lead="Choose, for each, whether the editor uses your own provider key or your ReelBolt account. Each action shows its price first. Changes apply the next time the editor engine starts: quit and reopen the ReelBolt app to apply them now."
    >
      <Surface>
        {!p.doc.available ? (
          <div style={{ padding: "16px 20px" }}>
            <Notice tone="plain">These settings aren&apos;t available in this window.</Notice>
          </div>
        ) : (
          <>
            <CloudAccountRow account={p.account} />
            {(["voice", "video", "image"] as AICapability[]).map((c) => (
              <CapabilityCard
                key={c}
                capability={c}
                doc={p.doc[c]}
                form={p.forms[c]}
                busy={p.busy === c}
                onForm={(next) => p.onForm(c, next)}
                onAction={(a) => p.onAction(c, a)}
              />
            ))}
          </>
        )}
      </Surface>
      <div aria-live="polite" style={{ marginTop: 12 }}>
        {p.message ? <Notice tone={p.message.ok ? "ok" : "bad"}>{p.message.text}</Notice> : null}
      </div>
    </Section>
  );
}

export function AISettingsSection({ bridge }: { bridge: Bridge }) {
  const [doc, setDoc] = useState<AISettingsDoc>(EMPTY_AI_SETTINGS);
  const [account, setAccount] = useState<CloudAccountDoc>(EMPTY_CLOUD_ACCOUNT);
  const [forms, setForms] = useState<Record<AICapability, AISettingsForm>>({
    voice: formFromDoc(EMPTY_AI_SETTINGS.voice),
    video: formFromDoc(EMPTY_AI_SETTINGS.video),
    image: formFromDoc(EMPTY_AI_SETTINGS.image),
  });
  const [busy, setBusy] = useState<AICapability | null>(null);
  const [message, setMessage] = useState<{ ok: boolean; text: string } | null>(null);

  const adopt = useCallback((d: AISettingsDoc, keepKeyFor: AICapability | null) => {
    setDoc(d);
    setForms((f) => ({
      voice: { ...formFromDoc(d.voice), apiKey: keepKeyFor === "voice" ? f.voice.apiKey : "" },
      video: { ...formFromDoc(d.video), apiKey: keepKeyFor === "video" ? f.video.apiKey : "" },
      image: { ...formFromDoc(d.image), apiKey: keepKeyFor === "image" ? f.image.apiKey : "" },
    }));
  }, []);

  useEffect(() => {
    let live = true;
    bridge.aiSettings().then((d) => live && adopt(d, null)).catch(() => undefined);
    bridge.cloudAccount().then((a) => live && setAccount(a)).catch(() => undefined);
    return () => {
      live = false;
    };
  }, [bridge, adopt]);

  const onAction = async (capability: AICapability, action: AISettingsAction) => {
    setBusy(capability);
    const out = await performAISettingsAction(bridge, capability, action, forms[capability]);
    if (out.result) {
      adopt(out.result.doc, out.clearKey ? null : capability);
      setMessage(out.result.message ? { ok: out.result.ok, text: out.result.message } : null);
      if (action === "save") bridge.cloudAccount().then(setAccount).catch(() => undefined);
    } else if (out.error) {
      setMessage({ ok: false, text: out.error });
    }
    setBusy(null);
  };

  return (
    <AISettingsView
      doc={doc} account={account} forms={forms} busy={busy} message={message}
      onForm={(c, next) => setForms((f) => ({ ...f, [c]: next }))}
      onAction={(c, a) => void onAction(c, a)}
    />
  );
}
