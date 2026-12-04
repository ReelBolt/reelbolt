import type { ExecutionStreamEvent } from '@/lib/hooks/use-execution-stream';

export type TeamEventKind = 'turn' | 'board' | 'note' | 'directionAck' | 'question' | 'preview';

/** One line of the team's live conversation, as the relay projected it: names and prose, never ids. */
export interface TeamLine {
  sequence: number;
  kind: TeamEventKind;
  author: string;
  text: string;
  title: string;
  fromCustomer: boolean;
}

const KINDS: ReadonlySet<string> = new Set(['turn', 'board', 'note', 'directionAck', 'question', 'preview']);

function str(payload: Record<string, unknown>, key: string): string {
  const value = payload[key];
  return typeof value === 'string' ? value : '';
}

/**
 * The conversation so far, oldest first, from the stream's `team.event` events (newest first there). A repeated sequence
 * (a reconnect) keeps one line; an event of an unknown kind or without a sequence is skipped.
 */
export function teamLines(events: readonly ExecutionStreamEvent[]): TeamLine[] {
  const bySequence = new Map<number, TeamLine>();
  for (const event of events) {
    if (event.type !== 'team.event') continue;
    const sequence = event.payload.sequence;
    const kind = str(event.payload, 'kind');
    if (typeof sequence !== 'number' || !Number.isFinite(sequence) || !KINDS.has(kind)) continue;
    if (bySequence.has(sequence)) continue;
    bySequence.set(sequence, {
      sequence,
      kind: kind as TeamEventKind,
      author: str(event.payload, 'author'),
      text: str(event.payload, 'text'),
      title: str(event.payload, 'title'),
      fromCustomer: event.payload.fromCustomer === true,
    });
  }
  return [...bySequence.values()].sort((a, b) => a.sequence - b.sequence);
}

/** The latest open question the team asked, if any: shown on the run page so a later answer can be sent. */
export function openQuestion(lines: readonly TeamLine[]): TeamLine | null {
  for (let i = lines.length - 1; i >= 0; i--) {
    if (lines[i]!.kind === 'question') return lines[i]!;
  }
  return null;
}

/**
 * The note shown with "Stop here": the warning while the run has no finished version yet (absent counts as none), the normal text
 * once it has one. A key of the `teamSteering` namespace.
 */
export function stopHereNoteKey(hasCleanRender: boolean | undefined): 'stopNoCleanRender' | 'stopping' {
  return hasCleanRender === true ? 'stopping' : 'stopNoCleanRender';
}
