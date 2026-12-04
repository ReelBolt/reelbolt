/**
 * The silence-trim route: `POST …/edit-timelines/{id}/silence-trim`. The server plans the policy on
 * the stored timeline through the shared planner and commits the result as one revision, so the
 * client only sends the policy and the revision it was made from, and reads back the planner's
 * report. This module is the one place the editor knows the wire shape (mirrors
 * `EditTimelineDto.cs`, camelCase).
 */

import { apiFetch } from '@/lib/api/client';
import { editTimelineKey } from '../sync/api';

/** How a silence gap becomes an edit; the names are the shared enum's (`SilenceTrimMode`). */
export type SilenceTrimMode = 'Remove' | 'Cap' | 'Pad' | 'Mute';

/** Which side of speech a gap must touch; the names are the shared enum's (`SilenceSides`). */
export type SilenceSides = 'Both' | 'Before' | 'After';

/**
 * The defaults the route applies to an absent bound (`SilenceTrimPolicyRequest.TryToPolicy`), mirrored
 * here so the dialog starts on the same policy the planner does. They are the route's numbers, not
 * the dialog's own.
 */
export const DEFAULT_SILENCE_POLICY = {
  mode: 'Remove',
  minSilenceMs: 300,
  padMs: 0,
  maxGapMs: 0,
  sides: 'Both',
} as const satisfies SilenceTrimPolicy;

export interface SilenceTrimPolicy {
  mode: SilenceTrimMode;
  minSilenceMs: number;
  padMs: number;
  maxGapMs: number;
  sides: SilenceSides;
}

export interface SilenceTrimScope {
  /** Source refs (`file:<id>` or `step_result:<id>`); empty means every source the timeline uses. */
  mediaRefs: string[];
}

export interface SilenceTrimRequest {
  /** The revision the trim is made from: the store's revision at Apply. */
  baseRevision: number;
  policy: SilenceTrimPolicy;
  scope?: SilenceTrimScope;
}

/** Where the planner's gaps came from (`SilenceGapSource`). */
export type SilenceGapSource = 'None' | 'ScribeSpacing' | 'AnalysisFallback';

/** Why a gap the policy considered produced no cut (`SilenceGapLeftAloneReason`). */
export type SilenceGapLeftAloneReason =
  | 'EmptyGap'
  | 'BelowMinSilence'
  | 'SideNotSelected'
  | 'CapNotConfigured'
  | 'CapNotReached'
  | 'PadConsumesGap'
  | 'WouldClipSpeech';

export interface SilenceGapLeftAlone {
  startSec: number;
  endSec: number;
  reason: SilenceGapLeftAloneReason;
}

/** The planner's honest report: what it touched, how much it removed or muted, what it left alone. */
export interface SilenceTrimReport {
  source: SilenceGapSource;
  gapsConsidered: number;
  gapsTouched: number;
  secondsRemoved: number;
  secondsMuted: number;
  leftAlone: SilenceGapLeftAlone[];
}

export interface SilenceTrimResponse {
  /** The revision the trim produced (the same revision when nothing changed). */
  revision: number;
  /** False when the policy left every gap alone; the document is then untouched. */
  applied: boolean;
  report: SilenceTrimReport;
}

export const silenceTrimKey = (projectId: string, timelineId: string): string =>
  `${editTimelineKey(projectId, timelineId)}/silence-trim`;

export const trimSilence = (
  projectId: string,
  timelineId: string,
  request: SilenceTrimRequest,
): Promise<SilenceTrimResponse> =>
  apiFetch<SilenceTrimResponse>(silenceTrimKey(projectId, timelineId), {
    method: 'POST',
    body: JSON.stringify(request),
  });

interface Violation {
  path?: unknown;
  message?: unknown;
}

/**
 * The route's 400 body is an array of `{path, message}` validator violations, not the `{errors}`
 * envelope `apiFetch` reads. Returns them as one sentence — verbatim, in the route's own words — or
 * null when the body is not that array.
 */
export function silenceTrimRefusal(body: unknown): string | null {
  if (!Array.isArray(body)) return null;
  const parts = body.flatMap((entry) => {
    if (typeof entry !== 'object' || entry === null) return [];
    const violation = entry as Violation;
    const message = typeof violation.message === 'string' ? violation.message.trim() : '';
    if (!message) return [];
    const path = typeof violation.path === 'string' ? violation.path.trim() : '';
    return [path ? `${path}: ${message}` : message];
  });
  return parts.length > 0 ? parts.join('; ') : null;
}
