// @vitest-environment jsdom
import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { ApiError } from '@/lib/api/client';

const mocks = vi.hoisted(() => ({ push: vi.fn(), create: vi.fn() }));
vi.mock('next/navigation', () => ({ useRouter: () => ({ push: mocks.push }) }));
vi.mock('@/lib/api/onboarding', () => ({ createSampleProject: mocks.create, SAMPLE_PROJECT_UNAVAILABLE_CODE: 'SAMPLE_PROJECT_UNAVAILABLE' }));

import { TrySampleProject } from './TrySampleProject';

beforeAll(() => {
  window.matchMedia ??= ((q: string) => ({
    matches: false, media: q, onchange: null, addEventListener() {}, removeEventListener() {},
    addListener() {}, removeListener() {}, dispatchEvent: () => false,
  })) as unknown as typeof window.matchMedia;
});
afterEach(() => { cleanup(); vi.clearAllMocks(); });

const wrap = () => render(<MantineProvider><TrySampleProject /></MantineProvider>);

describe('TrySampleProject', () => {
  it('explains the sample and opens the project the API returns', async () => {
    mocks.create.mockResolvedValue({ projectId: 'p-1', created: true });
    wrap();
    expect(screen.getByTestId('try-sample-project').textContent).toContain('Sample results.md');
    fireEvent.click(screen.getByTestId('try-sample-project-action'));
    await waitFor(() => expect(mocks.push).toHaveBeenCalledWith('/projects/p-1'));
  });

  it('says so when the sample is unavailable', async () => {
    mocks.create.mockRejectedValue(new ApiError('x', 404, [], { code: 'SAMPLE_PROJECT_UNAVAILABLE' }));
    wrap();
    fireEvent.click(screen.getByTestId('try-sample-project-action'));
    await waitFor(() => expect(screen.getByTestId('try-sample-project-error').textContent).toContain('not available'));
    expect(mocks.push).not.toHaveBeenCalled();
  });

  it('shows a visible message on any other error', async () => {
    mocks.create.mockRejectedValue(new Error('boom'));
    wrap();
    fireEvent.click(screen.getByTestId('try-sample-project-action'));
    await waitFor(() => expect(screen.getByTestId('try-sample-project-error').textContent).toContain('could not open'));
  });
});
