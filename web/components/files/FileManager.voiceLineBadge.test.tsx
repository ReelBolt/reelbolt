// @vitest-environment jsdom
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import type { ProjectFile } from '@/lib/types/project';

vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
Element.prototype.scrollIntoView = vi.fn();

vi.mock('@/components/assistant/AssistantShellProvider', () => ({ useAssistantShell: () => ({ openWithPrompt: vi.fn() }) }));
const queue = { entries: [], enqueue: vi.fn(), retry: vi.fn(), clearFinished: vi.fn() };
vi.mock('@/lib/hooks/use-upload-queue', () => ({ useUploadQueue: () => queue }));
vi.mock('@/lib/hooks/use-file-drop', () => ({ useWindowFileDrop: () => false }));

import { FileManager } from './FileManager';

const file = (id: string, name: string): ProjectFile => ({
  id, projectId: 'p', originalFileName: name, category: 'userFiles', mimeType: 'image/png',
  sizeBytes: 1, storageKey: 'k', agentSummary: null, summaryStatus: 'Done', indexingStatus: 'NotIndexed', uploadedAt: '2026-10-01T00:00:00Z',
});

beforeEach(() => {
  global.matchMedia = ((q: string) => ({ matches: true, media: q, addListener() {}, removeListener() {}, addEventListener() {}, removeEventListener() {}, dispatchEvent: () => true })) as unknown as typeof matchMedia;
});
afterEach(cleanup);

describe('FileManager voice-over badge', () => {
  it('badges the spoken lines of a film "Voiceover" and a re-recorded line "Pickup" and leaves other files alone', () => {
    const line = { ...file('f1', 'Voiceover 1.wav'), sourceKind: 'voice_line' };
    const pickup = { ...file('f3', 'Pickup 2.wav'), sourceKind: 'pickup_line' };
    render(
      <MantineProvider>
        <FileManager projectId="p" files={[line, file('f2', 'plain.png'), pickup]} onChanged={vi.fn()} />
      </MantineProvider>,
    );
    const badges = (id: string) => [...document.querySelectorAll(`[data-file-id="${id}"] [data-testid="file-voice-line-badge"]`)].map((b) => b.textContent);
    expect(badges('f1')).toEqual(['Voiceover']);
    expect(badges('f3')).toEqual(['Pickup']);
    expect(badges('f2')).toEqual([]);
  });
});
