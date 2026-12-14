import { afterEach, describe, expect, it, vi } from 'vitest';
import { apiFetch } from '../../../local-editor/overlays/lib/api/client';

afterEach(() => vi.unstubAllGlobals());

describe('a refused engine token in the local editor', () => {
  it('reports a lost engine connection, without any sign-in wording or redirect', async () => {
    vi.stubGlobal('fetch', vi.fn(async () => new Response('{"error":"unauthorized"}', { status: 401 })));
    const error = await apiFetch('/api/v1/projects/p/edit-timelines/t').catch((e: unknown) => e as { status: number; message: string });
    expect(error).toMatchObject({ status: 400 });
    expect((error as { message: string }).message).toContain('lost its connection to the ReelBolt engine');
    expect((error as { message: string }).message).not.toMatch(/sign|session|account/i);
  });
});
