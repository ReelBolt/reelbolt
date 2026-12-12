// @vitest-environment jsdom
import React from 'react';
import { copyFileSync, readFileSync, rmSync } from 'node:fs';
import path from 'node:path';
import { afterAll, afterEach, beforeAll, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { LocalCapabilitiesProvider } from './context';

const web = path.resolve(__dirname, '..', '..', '..');
const overlay = path.join(web, 'local-editor', 'overlays', 'components', 'editor', 'phone', 'PhoneHeader.tsx');
const staged = path.join(web, 'components', 'editor', 'phone', 'PhoneHeaderLocalProbe.tsx');

let PhoneHeader: typeof import('@/components/editor/phone/PhoneHeader').PhoneHeader;

beforeAll(async () => {
  copyFileSync(overlay, staged);
  ({ PhoneHeader } = (await import(staged)) as { PhoneHeader: typeof PhoneHeader });
  global.matchMedia = (query: string): MediaQueryList =>
    ({ matches: false, media: query, onchange: null, addListener: () => {}, removeListener: () => {}, addEventListener: () => {}, removeEventListener: () => {}, dispatchEvent: () => true }) as MediaQueryList;
});

afterAll(() => rmSync(staged, { force: true }));

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

const base = {
  name: 'Cut',
  save: { status: 'saved' } as never,
  backHref: '/editor/p',
  reviewHref: '/review',
  canUndo: false,
  canRedo: false,
  onUndo: vi.fn(),
  onRedo: vi.fn(),
  onExport: vi.fn(),
  onOpenSheet: vi.fn(),
  touchDrag: false,
  onToggleTouchDrag: vi.fn(),
  onOpenAiTools: vi.fn(),
};

const serve = (hubLinks: boolean) =>
  vi.stubGlobal(
    'fetch',
    vi.fn(async () => new Response(JSON.stringify({ engine: 'local-1', features: { 'hub-links': { available: hubLinks } } }), { status: 200 })),
  );

async function openMenu() {
  render(
    <MantineProvider>
      <LocalCapabilitiesProvider>
        <PhoneHeader {...base} />
      </LocalCapabilitiesProvider>
    </MantineProvider>,
  );
  await screen.findByTestId('phone-more');
  fireEvent.click(screen.getByTestId('phone-more'));
  await screen.findByTestId('phone-more-history');
}

describe('the phone header in the local build', () => {
  it('hides the review-page link when hub-links is unavailable', async () => {
    serve(false);
    await openMenu();
    expect(screen.queryByTestId('phone-more-review-page')).toBeNull();
    expect(screen.getByTestId('phone-more-ai-tools')).toBeTruthy();
  });

  it('shows the review-page link when hub-links is available', async () => {
    serve(true);
    await openMenu();
    expect(await screen.findByTestId('phone-more-review-page')).toBeTruthy();
  });

  it('keeps the shell overlay passing the AI tools sheet only when ai-helpers is on', () => {
    const shell = readFileSync(path.join(web, 'local-editor', 'overlays', 'components', 'editor', 'workspace', 'view', 'useEditorShellView.tsx'), 'utf8');
    expect(shell).toMatch(/renderAiTools=\{aiHelpersOn \? /);
    expect(shell).toMatch(/const aiHelpersOn = useCapabilityOn\('ai-helpers'\);/);
  });
});
