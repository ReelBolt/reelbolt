import { useEffect, useState } from "react";
import { Button, PasswordInput, TextInput } from "@mantine/core";
import type { Bridge } from "../shell/bridge";
import { EMPTY_AI_KEYS, applyAIKeysAction, performAIKeysAction } from "../shell/aikeys";
import type { AIKeysAction, AIKeysDoc, AIKeysForm } from "../shell/aikeys";
import { Notice, Row, Section, Surface } from "../ui/kit";

export interface AIKeysViewProps {
  doc: AIKeysDoc;
  form: AIKeysForm;
  busy: boolean;
  message: { ok: boolean; text: string } | null;
  onForm: (next: AIKeysForm) => void;
  onAction: (action: AIKeysAction) => void;
}

export function AIKeysView(p: AIKeysViewProps) {
  const { doc, form } = p;
  const keyNote = doc.keySaved
    ? "Saved" + (doc.keyHint ? " (" + doc.keyHint + ")" : "") + ". Paste a new one to replace it."
    : "Not saved yet.";
  return (
    <Section
      id="ai-keys"
      title="AI keys"
      lead="Use your own account with a transcription provider. The key stays on this computer."
    >
      <Surface>
        {!doc.available ? (
          <div style={{ padding: "16px 20px" }}>
            <Notice tone="plain">AI keys aren&apos;t available in this window.</Notice>
          </div>
        ) : (
          <Row label="Transcription" stack>
            <div style={{ display: "flex", flexDirection: "column", gap: 12, marginTop: 8 }}>
              <TextInput
                label="Provider address"
                placeholder="https://api.openai.com/v1"
                value={form.endpoint}
                onChange={(e) => p.onForm({ ...form, endpoint: e.currentTarget.value })}
                autoCapitalize="off"
              />
              <TextInput
                label="Model"
                placeholder="whisper-1"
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
              {doc.keyError ? <Notice tone="bad">{doc.keyError}</Notice> : null}
              <div style={{ display: "flex", gap: 8, flexWrap: "wrap" }}>
                <Button size="sm" loading={p.busy} onClick={() => p.onAction("save")}>
                  Save
                </Button>
                <Button variant="default" size="sm" disabled={p.busy} onClick={() => p.onAction("test")}>
                  Test
                </Button>
                <Button
                  variant="default" size="sm" disabled={p.busy || !doc.keySaved}
                  onClick={() => p.onAction("remove")}
                >
                  Remove key
                </Button>
              </div>
            </div>
          </Row>
        )}
      </Surface>
      <div aria-live="polite" style={{ marginTop: 12 }}>
        {p.message ? <Notice tone={p.message.ok ? "ok" : "bad"}>{p.message.text}</Notice> : null}
      </div>
    </Section>
  );
}

export function AIKeysSection({ bridge }: { bridge: Bridge }) {
  const [doc, setDoc] = useState<AIKeysDoc>(EMPTY_AI_KEYS);
  const [form, setForm] = useState<AIKeysForm>({ endpoint: "", model: "", apiKey: "" });
  const [busy, setBusy] = useState(false);
  const [message, setMessage] = useState<{ ok: boolean; text: string } | null>(null);

  useEffect(() => {
    let live = true;
    bridge.aiKeys().then((d) => {
      if (live) {
        setDoc(d);
        setForm({ endpoint: d.endpoint, model: d.model, apiKey: "" });
      }
    }).catch(() => undefined);
    return () => {
      live = false;
    };
  }, [bridge]);

  const onAction = async (action: AIKeysAction) => {
    setBusy(true);
    const out = await performAIKeysAction(bridge, action, form);
    if (out.result) {
      const result = out.result;
      setDoc(result.doc);
      setForm((f) => applyAIKeysAction(f, result.doc, action, result.ok, out.clearKey));
      setMessage(result.message ? { ok: result.ok, text: result.message } : null);
    } else if (out.error) {
      setMessage({ ok: false, text: out.error });
    }
    setBusy(false);
  };

  return (
    <AIKeysView
      doc={doc} form={form} busy={busy} message={message}
      onForm={setForm} onAction={(a) => void onAction(a)}
    />
  );
}
