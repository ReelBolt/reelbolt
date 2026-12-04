// @vitest-environment jsdom
import { render, screen, cleanup, fireEvent, waitFor } from '@testing-library/react';
import { describe, it, expect, vi, afterEach, beforeAll } from 'vitest';
import { MantineProvider } from '@mantine/core';
import { SWRConfig } from 'swr';

const api = vi.hoisted(() => ({
  available: vi.fn(),
  open: vi.fn(),
  push: vi.fn(),
}));
vi.mock('@/lib/editing/sync/api', () => ({
  runEditorCopyKey: (p: string, e: string) => `/k/${p}/${e}`,
  getRunEditorCopyAvailable: api.available,
  openRunInEditor: api.open,
}));
vi.mock('next/navigation', () => ({ useRouter: () => ({ push: api.push }) }));
vi.mock('@mantine/notifications', () => ({ notifications: { show: vi.fn() } }));

import { OpenRunInEditorButton } from './OpenRunInEditorButton';

beforeAll(() => {
  Object.defineProperty(window, 'matchMedia', {
    writable: true,
    value: vi.fn().mockImplementation((query) => ({
      matches: false, media: query, onchange: null,
      addListener: vi.fn(), removeListener: vi.fn(), addEventListener: vi.fn(), removeEventListener: vi.fn(), dispatchEvent: vi.fn(),
    })),
  });
});
afterEach(() => { cleanup(); vi.clearAllMocks(); });

function renderButton() {
  render(
    <SWRConfig value={{ provider: () => new Map() }}>
      <MantineProvider>
        <OpenRunInEditorButton projectId="p1" executionId="e1" />
      </MantineProvider>
    </SWRConfig>,
  );
}

describe('OpenRunInEditorButton', () => {
  it('is hidden when the API answers 404 (flag off)', async () => {
    api.available.mockRejectedValue(new Error('404'));
    renderButton();
    await waitFor(() => expect(api.available).toHaveBeenCalled());
    expect(screen.queryByTestId('open-run-in-editor')).toBeNull();
  });

  it('copies the run and opens the new timeline', async () => {
    api.available.mockResolvedValue({ available: true });
    api.open.mockResolvedValue({ id: 't9' });
    renderButton();
    fireEvent.click(await screen.findByTestId('open-run-in-editor'));
    await waitFor(() => expect(api.push).toHaveBeenCalledWith('/editor/p1/timeline/t9'));
    expect(api.open).toHaveBeenCalledWith('p1', 'e1');
  });
});
