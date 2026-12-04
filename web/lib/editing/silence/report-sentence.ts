/**
 * The one sentence a silence trim's report becomes: the gaps touched, the time removed or muted,
 * and what the policy left alone. Pure, so it is testable without a component.
 */

import type { Format, T } from '@/i18n';
import type { SilenceTrimReport } from '../api/silence-trim';

const oneDecimal = { minimumFractionDigits: 0, maximumFractionDigits: 1 } as const;

const NOTHING_TO_TRIM = 'editor.panels.silenceTrim.reportNothingToTrim';
const NOTHING_CHANGED = 'editor.panels.silenceTrim.reportNothingChanged';
const SENTENCE = 'editor.panels.silenceTrim.reportSentence';

export function silenceReportSentence(t: T, f: Format, report: SilenceTrimReport): string {
  const considered = report.gapsConsidered;
  const touched = report.gapsTouched;
  const left = Math.max(0, considered - touched);
  const removed = f.number(report.secondsRemoved, oneDecimal);
  const muted = f.number(report.secondsMuted, oneDecimal);

  if (considered === 0) return t(NOTHING_TO_TRIM);
  if (touched === 0) return t(NOTHING_CHANGED, { considered });
  return t(SENTENCE, { touched, considered, removed, muted, left });
}
