import { afterEach, describe, expect, it, vi } from 'vitest';
import { fetchTranscriptionStatus, grantTranscriptionConsent, revokeTranscriptionConsent } from './transcription';

const status = { configured: true, providerHost: 'api.example.test', model: 'whisper-1', consent: true, consentedAt: '2026-12-01T00:00:00Z' };

afterEach(() => vi.unstubAllGlobals());

describe('transcription routes', () => {
  it('reads the status, grants and revokes consent on the project routes', async () => {
    const fetchMock = vi.fn().mockImplementation(async () => new Response(JSON.stringify(status), { status: 200, headers: { 'content-type': 'application/json' } }));
    vi.stubGlobal('fetch', fetchMock);
    expect(await fetchTranscriptionStatus('p 1')).toEqual(status);
    await grantTranscriptionConsent('p 1');
    await revokeTranscriptionConsent('p 1');
    const calls = fetchMock.mock.calls.map(([url, init]) => `${(init as RequestInit | undefined)?.method ?? 'GET'} ${String(url)}`);
    expect(calls).toEqual([
      'GET /api/v1/projects/p%201/local/transcription',
      'PUT /api/v1/projects/p%201/local/transcription-consent',
      'DELETE /api/v1/projects/p%201/local/transcription-consent',
    ]);
  });
});
