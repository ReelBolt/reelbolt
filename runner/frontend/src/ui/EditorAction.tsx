import { IconMovie } from "@tabler/icons-react";
import type { EditorView } from "../shell/types";

interface Props {
  editor: EditorView;
  busy: boolean;
  onOpen: () => void;
  onRefused: (reason: string) => void;
}

export function EditorAction({ editor, busy, onOpen, onRefused }: Props) {
  const refusal = editor.enabled ? null : (editor.reason ?? editor.status);
  return (
    <div className="rb-editor">
      <button
        type="button"
        className="rb-editor-button"
        aria-disabled={refusal ? true : undefined}
        aria-busy={busy || undefined}
        aria-describedby={editor.reason ? "rb-editor-reason" : undefined}
        aria-label="Open editor"
        title={editor.reason ?? "Open editor"}
        onClick={() => (refusal ? onRefused(refusal) : onOpen())}
      >
        <IconMovie size={18} stroke={1.6} aria-hidden />
        <span className="rb-nav-label">Open editor</span>
      </button>
      {editor.reason ? (
        <p className="rb-editor-reason" id="rb-editor-reason">
          {editor.reason}
        </p>
      ) : null}
    </div>
  );
}
