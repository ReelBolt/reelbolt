import { apiFetch, ApiError } from '@/lib/api/client';

/** One thing the customer said to the running team (never an id or a time beyond the anchor the page built). */
export interface TeamMessage {
  id: string;
  sequence: number;
  kind: 'direction' | 'answer';
  text: string;
  anchorItemId: string | null;
  anchorRevision: number | null;
  status: string;
  mine: boolean;
  /** The author's display name, never an id or an email. */
  authorName: string;
  createdAt: string;
}

export interface TeamMessageList {
  messages: TeamMessage[];
  lastSequence: number;
  /** True once the run has a finished version to keep; absent or false means stopping now gives no film. */
  hasCleanRender?: boolean;
}

export interface TeamAnchor {
  itemId: string;
  revision?: number;
}

export interface TeamExtensionQuote {
  billingEnabled: boolean;
  /** The quoted figure in credits, rounded up to 2 decimals; null when nothing is charged. */
  credits?: number | null;
  creditsMillis: number | null;
  availableMillis: number | null;
  affordable: boolean;
}

function base(projectId: string, executionId: string): string {
  return `/api/v1/projects/${projectId}/executions/${executionId}/team`;
}

/**
 * The team routes answer a bare 404 while the `TeamSteering` switch is off (or for a run the caller cannot see): the panel treats
 * that as "not available" and renders nothing. Resolves null in that case, never throws for it.
 */
export async function listTeamMessages(projectId: string, executionId: string, afterSequence = 0): Promise<TeamMessageList | null> {
  try {
    return await apiFetch<TeamMessageList>(`${base(projectId, executionId)}/messages?afterSequence=${afterSequence}`);
  } catch (error) {
    if (error instanceof ApiError && error.status === 404) return null;
    throw error;
  }
}

export function postTeamMessage(
  projectId: string,
  executionId: string,
  body: { text: string; anchor?: TeamAnchor; kind?: 'direction' | 'answer' },
): Promise<TeamMessage> {
  return apiFetch<TeamMessage>(`${base(projectId, executionId)}/messages`, { method: 'POST', body: JSON.stringify(body) });
}

export function pauseTeam(projectId: string, executionId: string): Promise<unknown> {
  return apiFetch<unknown>(`${base(projectId, executionId)}/pause`, { method: 'POST' });
}

export function finishTeam(projectId: string, executionId: string): Promise<unknown> {
  return apiFetch<unknown>(`${base(projectId, executionId)}/finish`, { method: 'POST' });
}

export function getTeamExtensionQuote(projectId: string, executionId: string): Promise<TeamExtensionQuote> {
  return apiFetch<TeamExtensionQuote>(`${base(projectId, executionId)}/extend`);
}

/** Extends the session ceiling; the click on the quoted figure sends that figure back as `acceptEstimateCredits` (0 when nothing is charged). */
export function extendTeam(projectId: string, executionId: string, acceptEstimateCredits: number): Promise<unknown> {
  return apiFetch<unknown>(`${base(projectId, executionId)}/extend`, {
    method: 'POST',
    body: JSON.stringify({ acceptEstimateCredits }),
  });
}
