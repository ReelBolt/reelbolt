import { apiFetch } from '@/lib/api/client';

export interface TranscriptionStatus {
  configured: boolean;
  providerHost: string | null;
  model: string | null;
  consent: boolean;
  consentedAt: string | null;
  consentedHost?: string | null;
  keyUnavailable?: boolean;
}

const statusPath = (projectId: string): string => `/api/v1/projects/${encodeURIComponent(projectId)}/local/transcription`;
const consentPath = (projectId: string): string => `/api/v1/projects/${encodeURIComponent(projectId)}/local/transcription-consent`;

export const fetchTranscriptionStatus = (projectId: string): Promise<TranscriptionStatus> => apiFetch<TranscriptionStatus>(statusPath(projectId));

export const grantTranscriptionConsent = (projectId: string): Promise<TranscriptionStatus> => apiFetch<TranscriptionStatus>(consentPath(projectId), { method: 'PUT' });

export const revokeTranscriptionConsent = (projectId: string): Promise<TranscriptionStatus> => apiFetch<TranscriptionStatus>(consentPath(projectId), { method: 'DELETE' });
