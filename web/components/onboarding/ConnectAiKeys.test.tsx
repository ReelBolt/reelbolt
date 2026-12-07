// @vitest-environment jsdom
import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';

const mocks = vi.hoisted(() => ({ isOrgAdmin: true, test: vi.fn(), create: vi.fn(), list: vi.fn() }));
vi.mock('@/lib/hooks/use-auth', () => ({ useAuth: () => ({ isOrgAdmin: mocks.isOrgAdmin }) }));
vi.mock('@/lib/api/inference-providers', () => ({ testProviderConfig: mocks.test, createProvider: mocks.create, getProviders: mocks.list }));

import { ConnectAiKeys } from './ConnectAiKeys';

beforeAll(() => {
  window.matchMedia ??= ((q: string) => ({
    matches: false, media: q, onchange: null, addEventListener() {}, removeEventListener() {},
    addListener() {}, removeListener() {}, dispatchEvent: () => false,
  })) as unknown as typeof window.matchMedia;
});
afterEach(() => { cleanup(); vi.clearAllMocks(); mocks.isOrgAdmin = true; });
beforeEach(() => { mocks.list.mockResolvedValue([]); });

const wrap = (ui: React.ReactElement) => render(<MantineProvider>{ui}</MantineProvider>);

describe('ConnectAiKeys', () => {
  it('tells a member to ask the workspace owner', () => {
    mocks.isOrgAdmin = false;
    wrap(<ConnectAiKeys onDone={() => {}} />);
    expect(screen.getByTestId('connect-keys-member')).toBeTruthy();
    expect(screen.queryByTestId('preset-openai')).toBeNull();
  });

  it('saves only after a successful test, through the org scope', async () => {
    mocks.test.mockResolvedValue({ ok: true, latencyMs: 5, error: null, responsePreview: null });
    mocks.create.mockResolvedValue({});
    wrap(<ConnectAiKeys onDone={() => {}} />);
    fireEvent.click(screen.getByTestId('preset-openai'));
    fireEvent.change(screen.getByLabelText('OpenAI key'), { target: { value: 'sk-test' } });
    expect((screen.getByTestId('connect-save') as HTMLButtonElement).disabled).toBe(true);
    fireEvent.click(screen.getByTestId('connect-test'));
    await waitFor(() => expect(screen.getByTestId('connect-tested')).toBeTruthy());
    fireEvent.click(screen.getByTestId('connect-save'));
    await waitFor(() => expect(mocks.create).toHaveBeenCalledTimes(1));
    expect(mocks.test.mock.calls[0]![1]).toBe('org');
    expect(mocks.create.mock.calls[0]![1]).toBe('org');
    const body = mocks.create.mock.calls[0]![0];
    expect(body.apiKey).toBe('sk-test');
    expect(body.models[0].capabilities.map((c: { capability: string }) => c.capability)).toEqual(['Chat', 'Vision']);
  });

  it('makes the preset the default only for capabilities the workspace has no default for yet', async () => {
    mocks.list.mockResolvedValue([{ models: [{ capabilities: [{ capability: 'Chat', isDefault: true }, { capability: 'Vision', isDefault: false }] }] }]);
    mocks.test.mockResolvedValue({ ok: true, latencyMs: 5, error: null, responsePreview: null });
    mocks.create.mockResolvedValue({});
    wrap(<ConnectAiKeys onDone={() => {}} />);
    fireEvent.click(screen.getByTestId('preset-openai'));
    fireEvent.change(screen.getByLabelText('OpenAI key'), { target: { value: 'sk-test' } });
    fireEvent.click(screen.getByTestId('connect-test'));
    await waitFor(() => expect(screen.getByTestId('connect-tested')).toBeTruthy());
    fireEvent.click(screen.getByTestId('connect-save'));
    await waitFor(() => expect(mocks.create).toHaveBeenCalledTimes(1));
    const caps = mocks.create.mock.calls[0]![0].models.flatMap((m: { capabilities: Array<{ capability: string; isDefault: boolean }> }) => m.capabilities);
    expect(caps.find((c: { capability: string }) => c.capability === 'Chat').isDefault).toBe(false);
    expect(caps.find((c: { capability: string }) => c.capability === 'Vision').isDefault).toBe(true);
  });

  it('still saves, without any default, when the workspace providers cannot be read', async () => {
    mocks.list.mockRejectedValue(new Error('offline'));
    mocks.test.mockResolvedValue({ ok: true, latencyMs: 5, error: null, responsePreview: null });
    mocks.create.mockResolvedValue({});
    wrap(<ConnectAiKeys onDone={() => {}} />);
    fireEvent.click(screen.getByTestId('preset-openai'));
    fireEvent.change(screen.getByLabelText('OpenAI key'), { target: { value: 'sk-test' } });
    fireEvent.click(screen.getByTestId('connect-test'));
    await waitFor(() => expect(screen.getByTestId('connect-tested')).toBeTruthy());
    fireEvent.click(screen.getByTestId('connect-save'));
    await waitFor(() => expect(mocks.create).toHaveBeenCalledTimes(1));
    const caps = mocks.create.mock.calls[0]![0].models.flatMap((m: { capabilities: Array<{ isDefault: boolean }> }) => m.capabilities);
    expect(caps.length).toBeGreaterThan(0);
    expect(caps.every((c: { isDefault: boolean }) => c.isDefault === false)).toBe(true);
  });

  it('keeps Save disabled when the test fails', async () => {
    mocks.test.mockResolvedValue({ ok: false, latencyMs: 5, error: 'bad key', responsePreview: null });
    wrap(<ConnectAiKeys onDone={() => {}} />);
    fireEvent.click(screen.getByTestId('preset-anthropic'));
    fireEvent.change(screen.getByLabelText('Anthropic key'), { target: { value: 'x' } });
    fireEvent.click(screen.getByTestId('connect-test'));
    await waitFor(() => expect(screen.getByTestId('connect-error').textContent).toContain('bad key'));
    expect((screen.getByTestId('connect-save') as HTMLButtonElement).disabled).toBe(true);
  });
});
