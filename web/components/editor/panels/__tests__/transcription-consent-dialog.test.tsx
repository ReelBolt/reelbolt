/** @vitest-environment jsdom */
import React from 'react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import en from '@/messages/en/editor.json';
import { TranscriptionConsentDialog } from '../TranscriptionConsentDialog';

const ui = (providerHost: string, onConfirm = vi.fn()) =>
  render(
    <MantineProvider>
      <TranscriptionConsentDialog opened busy={false} providerHost={providerHost} error={null} onCancel={vi.fn()} onConfirm={onConfirm} />
    </MantineProvider>,
  );

beforeEach(() => {
  global.matchMedia = (query: string): MediaQueryList =>
    ({ matches: false, media: query, onchange: null, addListener: () => {}, removeListener: () => {}, addEventListener: () => {}, removeEventListener: () => {}, dispatchEvent: () => true }) as MediaQueryList;
  (globalThis as { ResizeObserver?: unknown }).ResizeObserver ??= class {
    observe() {}
    unobserve() {}
    disconnect() {}
  };
});
afterEach(cleanup);

describe('the transcription consent dialog', () => {
  it('lets the user agree when the provider is named', () => {
    ui('api.example.test');
    fireEvent.click(screen.getByTestId('transcription-consent-check'));
    expect((screen.getByTestId('transcription-consent-confirm') as HTMLButtonElement).disabled).toBe(false);
  });

  it('refuses consent and says why when the provider host is empty', () => {
    const onConfirm = vi.fn();
    ui('  ', onConfirm);
    fireEvent.click(screen.getByTestId('transcription-consent-check'));
    expect((screen.getByTestId('transcription-consent-confirm') as HTMLButtonElement).disabled).toBe(true);
    expect(screen.getByTestId('transcription-consent-no-host').textContent).toBe(en.panels.analysePanel.transcriptionConsentNoHost);
    expect(onConfirm).not.toHaveBeenCalled();
  });
});
