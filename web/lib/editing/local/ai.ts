import { apiFetch } from '@/lib/api/client';

export type AiCapabilityKind = 'voice' | 'video';

export type AiMode = 'key' | 'cloud' | 'off';

export interface AiStatus {
  mode: AiMode;
  available: boolean;
  reason?: string | null;
  providerHost?: string | null;
  cloud?: boolean;
  consent: boolean;
  consentedAt?: string | null;
  consentedTo?: string | null;
  capUsd: number | null;
  resolutions?: string[] | null;
  aspectRatios?: string[] | null;
}

export interface VoiceParams {
  text: string;
  voiceId?: string;
  language?: string;
}

export interface VideoParams {
  prompt: string;
  durationSec: number;
  resolution: string;
  aspectRatio: string;
}

export type AiParams = VoiceParams | VideoParams;

export type AiEstimateKind = 'provider-usd' | 'credits';

export interface AiEstimate {
  estimate: { kind: AiEstimateKind; low: number | null; high: number | null; balanceCredits?: number } | null;
  affordable: boolean;
  code?: string;
  message?: string;
}

export type AiJobState = 'queued' | 'running' | 'succeeded' | 'failed' | 'cancelled';

export interface AiJob {
  jobId?: string;
  capability?: AiCapabilityKind;
  state: AiJobState;
  errorCode?: string | null;
  message?: string | null;
  fileId?: string | null;
}

export const AI_CAPABILITY_FEATURE = { voice: 'voice', video: 'video-generation' } as const;

export const AI_JOB_TERMINAL: readonly AiJobState[] = ['succeeded', 'failed', 'cancelled'];

export const CLOUD_DESTINATION = 'ReelBolt cloud';

const base = (projectId: string, cap: AiCapabilityKind): string => `/api/v1/projects/${encodeURIComponent(projectId)}/local/ai/${cap}`;
const jobPath = (projectId: string, jobId: string): string => `/api/v1/projects/${encodeURIComponent(projectId)}/local/ai/jobs/${encodeURIComponent(jobId)}`;
const json = (body: unknown): RequestInit => ({ method: 'POST', body: JSON.stringify(body) });

export const fetchAiStatus = (projectId: string, cap: AiCapabilityKind): Promise<AiStatus> => apiFetch<AiStatus>(base(projectId, cap));

export const grantAiConsent = (projectId: string, cap: AiCapabilityKind): Promise<AiStatus> => apiFetch<AiStatus>(`${base(projectId, cap)}/consent`, { method: 'PUT' });

export const revokeAiConsent = (projectId: string, cap: AiCapabilityKind): Promise<AiStatus> => apiFetch<AiStatus>(`${base(projectId, cap)}/consent`, { method: 'DELETE' });

export const estimateAi = (projectId: string, cap: AiCapabilityKind, params: AiParams): Promise<AiEstimate> => apiFetch<AiEstimate>(`${base(projectId, cap)}/estimate`, json({ params }));

export interface AcceptedEstimate {
  kind: AiEstimateKind;
  high: number;
}

export const startAi = (projectId: string, cap: AiCapabilityKind, params: AiParams, acceptedEstimate: AcceptedEstimate): Promise<{ jobId: string }> =>
  apiFetch<{ jobId: string }>(`${base(projectId, cap)}/start`, json({ params, acceptEstimate: true, acceptedEstimate }));

export const fetchAiJob = (projectId: string, jobId: string): Promise<AiJob> => apiFetch<AiJob>(jobPath(projectId, jobId));

export const cancelAiJob = (projectId: string, jobId: string): Promise<unknown> => apiFetch<unknown>(`${jobPath(projectId, jobId)}/cancel`, { method: 'POST' });

export const aiDestination = (status: AiStatus): string => (status.mode === 'cloud' || status.cloud === true ? CLOUD_DESTINATION : (status.providerHost ?? ''));

export type AiRefusalCode =
  | 'ai_not_configured'
  | 'ai_consent_required'
  | 'ai_not_signed_in'
  | 'ai_spend_cap_exceeded'
  | 'ai_estimate_changed'
  | 'ai_estimate_not_accepted'
  | 'ai_download_refused'
  | 'ai_busy'
  | 'ai_resolution_unsupported'
  | 'INSUFFICIENT_CREDITS'
  | 'PLAN_NOT_ENTITLED';

const REFUSAL_CODES: readonly string[] = ['ai_not_configured', 'ai_consent_required', 'ai_not_signed_in', 'ai_spend_cap_exceeded', 'ai_estimate_changed', 'ai_estimate_not_accepted', 'ai_download_refused', 'ai_busy', 'ai_resolution_unsupported', 'INSUFFICIENT_CREDITS', 'PLAN_NOT_ENTITLED'];

export const isAiRefusalCode = (code: string | null | undefined): code is AiRefusalCode => typeof code === 'string' && REFUSAL_CODES.includes(code);
