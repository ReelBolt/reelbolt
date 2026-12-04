import { describe, expect, it } from 'vitest';
import type { ExecutionStreamEvent } from '@/lib/hooks/use-execution-stream';
import { openQuestion, stopHereNoteKey, teamLines } from './team-steering-events';

function ev(payload: Record<string, unknown>, type: ExecutionStreamEvent['type'] = 'team.event'): ExecutionStreamEvent {
  return { id: String(Math.random()), type, executionId: 'e', timestamp: '2026-11-27T00:00:00Z', payload };
}

describe('teamLines', () => {
  it('orders by sequence, de-duplicates a replay and skips what it cannot read', () => {
    const lines = teamLines([
      ev({ sequence: 3, kind: 'question', author: 'Maya', text: 'Warmer or cooler?' }),
      ev({ sequence: 1, kind: 'turn', author: 'Sam', text: 'Cut the intro' }),
      ev({ sequence: 1, kind: 'turn', author: 'Sam', text: 'duplicate' }),
      ev({ sequence: 2, kind: 'secret', text: 'unknown kind' }),
      ev({ kind: 'note', text: 'no sequence' }),
      ev({ sequence: 9, kind: 'note', text: 'wrong event type' }, 'step.chat-turn'),
    ]);
    expect(lines.map((l) => l.sequence)).toEqual([1, 3]);
    expect(lines[0]!.text).toBe('Cut the intro');
  });

  it('finds the latest question and nothing else', () => {
    const lines = teamLines([
      ev({ sequence: 1, kind: 'question', text: 'first' }),
      ev({ sequence: 2, kind: 'directionAck', text: 'ok', fromCustomer: true }),
      ev({ sequence: 4, kind: 'question', text: 'second' }),
    ]);
    expect(openQuestion(lines)?.text).toBe('second');
    expect(openQuestion(lines.slice(1, 2))).toBeNull();
  });
});

describe('stopHereNoteKey', () => {
  it('warns while there is no finished version, including when the server says nothing', () => {
    expect(stopHereNoteKey(false)).toBe('stopNoCleanRender');
    expect(stopHereNoteKey(undefined)).toBe('stopNoCleanRender');
  });

  it('shows the normal text once a finished version exists', () => {
    expect(stopHereNoteKey(true)).toBe('stopping');
  });
});
