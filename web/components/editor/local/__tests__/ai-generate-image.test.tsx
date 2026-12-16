/** @vitest-environment jsdom */
import React from 'react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import imageStatus from '@/lib/editing/local/__fixtures__/contract/ai-image-status.json';
import imageStatusCloud from '@/lib/editing/local/__fixtures__/contract/ai-image-status-cloud.json';
import imageUnpriced from '@/lib/editing/local/__fixtures__/contract/ai-image-estimate-unpriced.json';
import tooLarge from '@/lib/editing/local/__fixtures__/contract/ai-image-source-too-large.json';
import { ApiError } from '@/lib/api/client';
import imageJob from '@/lib/editing/local/__fixtures__/contract/ai-image-job.json';
import imageStart from '@/lib/editing/local/__fixtures__/contract/ai-image-start-request.json';
import imageEditStart from '@/lib/editing/local/__fixtures__/contract/ai-image-edit-start-request.json';
import started from '@/lib/editing/local/__fixtures__/contract/ai-start.json';
import { IntlProvider } from '@/i18n/provider';
import en from '@/messages/en/editorLocal.json';
import itCatalogue from '@/messages/it/editorLocal.json';

const mocks = vi.hoisted(() => ({
  status: vi.fn(),
  grant: vi.fn(),
  estimate: vi.fn(),
  start: vi.fn(),
  job: vi.fn(),
  cancel: vi.fn(),
}));

vi.mock('@/lib/editing/local/context', () => ({
  useCapabilityState: () => ({ state: { status: 'ready' }, retry: vi.fn() }),
  useCapability: () => ({ status: 'available' }),
}));

vi.mock('@/lib/editing/local/ai', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/lib/editing/local/ai')>()),
  fetchAiStatus: mocks.status,
  grantAiConsent: mocks.grant,
  estimateAi: mocks.estimate,
  startAi: mocks.start,
  fetchAiJob: mocks.job,
  cancelAiJob: mocks.cancel,
}));

import { AiCreateMenu } from '../AiCreateMenu';
import { AiGenerateDialog } from '../AiGenerateDialog';

const onCreated = vi.fn();
const priced = { estimate: { kind: 'provider-usd', low: 0.04, high: 0.04 }, affordable: true };
const typeText = (value: string) => fireEvent.change(screen.getByTestId('ai-input'), { target: { value } });

beforeEach(() => {
  Element.prototype.scrollIntoView = () => {};
  global.matchMedia = (query: string): MediaQueryList =>
    ({ matches: false, media: query, onchange: null, addListener: () => {}, removeListener: () => {}, addEventListener: () => {}, removeEventListener: () => {}, dispatchEvent: () => true }) as MediaQueryList;
  (globalThis as { ResizeObserver?: unknown }).ResizeObserver ??= class {
    observe() {}
    unobserve() {}
    disconnect() {}
  };
  mocks.status.mockResolvedValue({ ...imageStatus, consent: true });
  mocks.grant.mockResolvedValue({ ...imageStatus, consent: true });
  mocks.estimate.mockResolvedValue(priced);
  mocks.start.mockResolvedValue(started);
  mocks.job.mockResolvedValue(imageJob);
  mocks.cancel.mockResolvedValue({ state: 'cancelled' });
  onCreated.mockClear();
});
afterEach(cleanup);

const dialog = (props: { imageMode?: 'generate' | 'edit'; sourceFileId?: string }) =>
  render(
    <MantineProvider>
      <AiGenerateDialog projectId="p1" capability="image" opened onClose={vi.fn()} onCreated={onCreated} {...props} />
    </MantineProvider>,
  );

describe('the image create entry', () => {
  it('is in the create menu and opens the picture dialog', async () => {
    render(
      <MantineProvider>
        <AiCreateMenu projectId="p1" readOnly={false} onCreated={onCreated} />
      </MantineProvider>,
    );
    fireEvent.click(screen.getByTestId('media-create'));
    fireEvent.click(await screen.findByTestId('media-create-image'));
    expect(await screen.findByTestId('ai-dialog-image')).toBeTruthy();
  });
});

describe('generating a picture', () => {
  it('estimates and starts with the contract params and the accepted estimate', async () => {
    dialog({});
    await screen.findByTestId('ai-destination');
    typeText('a fox in the snow');
    fireEvent.change(screen.getByTestId('ai-aspect'), { target: { value: '16:9' } });
    fireEvent.click(screen.getByTestId('ai-estimate-button'));
    await screen.findByTestId('ai-estimate-amount');
    expect(mocks.estimate).toHaveBeenCalledWith('p1', 'image', imageStart.params);
    fireEvent.click(screen.getByTestId('ai-accept'));
    fireEvent.click(screen.getByTestId('ai-start'));
    await waitFor(() => expect(mocks.start).toHaveBeenCalledWith('p1', 'image', imageStart.params, imageStart.acceptedEstimate));
    await screen.findByTestId('ai-done', undefined, { timeout: 4000 });
  });

  it('asks for consent first and names the destination', async () => {
    mocks.status.mockResolvedValue({ ...imageStatus, consent: false });
    dialog({});
    await screen.findByTestId('ai-destination');
    typeText('a fox');
    fireEvent.click(screen.getByTestId('ai-estimate-button'));
    expect((await screen.findByTestId('ai-consent-body')).textContent).toContain('api.openai.com');
    expect(mocks.estimate).not.toHaveBeenCalled();
  });

  it('uses the cloud consent with ReelBolt cloud named', async () => {
    mocks.status.mockResolvedValue({ ...imageStatusCloud, consent: false });
    dialog({});
    await screen.findByTestId('ai-destination');
    typeText('a fox');
    fireEvent.click(screen.getByTestId('ai-estimate-button'));
    expect((await screen.findByTestId('ai-consent-body')).textContent).toContain('ReelBolt cloud');
  });

  it('shows the price-not-available state and keeps Start disabled', async () => {
    mocks.estimate.mockResolvedValue(imageUnpriced);
    dialog({});
    await screen.findByTestId('ai-destination');
    typeText('a fox');
    fireEvent.click(screen.getByTestId('ai-estimate-button'));
    expect((await screen.findByTestId('ai-price-unavailable')).textContent).toBe(en.ai.refusal.ai_price_unavailable);
    expect((screen.getByTestId('ai-start') as HTMLButtonElement).disabled).toBe(true);
  });

  it('cancels a running job when the dialog closes', async () => {
    mocks.job.mockResolvedValue({ ...imageJob, state: 'running', fileId: null });
    dialog({});
    await screen.findByTestId('ai-destination');
    typeText('a fox');
    fireEvent.click(screen.getByTestId('ai-estimate-button'));
    await screen.findByTestId('ai-estimate-amount');
    fireEvent.click(screen.getByTestId('ai-accept'));
    fireEvent.click(screen.getByTestId('ai-start'));
    await screen.findByTestId('ai-progress');
    fireEvent.click(screen.getByTestId('ai-close'));
    await waitFor(() => expect(mocks.cancel).toHaveBeenCalledWith('p1', started.jobId));
  });
});

describe('editing a picture with AI', () => {
  it('sends the chosen picture as the source and says it leaves the PC', async () => {
    mocks.status.mockResolvedValue({ ...imageStatus, consent: false });
    dialog({ imageMode: 'edit', sourceFileId: imageEditStart.params.sourceFileId });
    await screen.findByTestId('ai-image-edit-note');
    typeText('make the sky pink');
    fireEvent.click(screen.getByTestId('ai-send-picture'));
    fireEvent.click(screen.getByTestId('ai-estimate-button'));
    expect((await screen.findByTestId('ai-consent-body')).textContent).toContain('the picture you chose');
    fireEvent.click(screen.getByTestId('ai-consent-check'));
    fireEvent.click(screen.getByTestId('ai-consent-confirm'));
    await screen.findByTestId('ai-estimate-amount');
    expect(mocks.estimate).toHaveBeenCalledWith('p1', 'image', expect.objectContaining({ mode: 'edit', prompt: 'make the sky pink', sourceFileId: imageEditStart.params.sourceFileId }));
  });
});

describe('image refusals and cloud shapes', () => {
  it('offers the cloud aspect ratios as the select', async () => {
    mocks.status.mockResolvedValue(imageStatusCloud);
    dialog({});
    await screen.findByTestId('ai-destination');
    fireEvent.click(screen.getByTestId('ai-aspect'));
    for (const ratio of imageStatusCloud.aspectRatios) expect((await screen.findAllByText(ratio)).length).toBeGreaterThan(0);
  });

  it('names a start refusal for an unpriced model and keeps Start disabled', async () => {
    mocks.start.mockRejectedValue(new ApiError('raw', 409, [], { code: 'ai_price_unavailable', message: 'raw' }));
    dialog({});
    await screen.findByTestId('ai-destination');
    typeText('a fox');
    fireEvent.click(screen.getByTestId('ai-estimate-button'));
    await screen.findByTestId('ai-estimate-amount');
    fireEvent.click(screen.getByTestId('ai-accept'));
    fireEvent.click(screen.getByTestId('ai-start'));
    await waitFor(() => expect((screen.getByTestId('ai-start') as HTMLButtonElement).disabled).toBe(true));
  });
});

describe('the picture confirmation in edit mode', () => {
  const reachStart = async (mode: 'generate' | 'edit') => {
    dialog(mode === 'edit' ? { imageMode: 'edit', sourceFileId: imageEditStart.params.sourceFileId } : {});
    await screen.findByTestId('ai-destination');
    typeText('a fox');
    if (mode === 'edit') fireEvent.click(screen.getByTestId('ai-send-picture'));
    fireEvent.click(screen.getByTestId('ai-estimate-button'));
    await screen.findByTestId('ai-estimate-amount');
    fireEvent.click(screen.getByTestId('ai-accept'));
  };

  it('is required, unchecked, and names the host even with prior consent', async () => {
    await reachStart('edit');
    const box = screen.getByTestId('ai-send-picture') as HTMLInputElement;
    expect(box.checked).toBe(true);
    expect(screen.getByText('This picture will be sent to api.openai.com')).toBeTruthy();
    expect((screen.getByTestId('ai-start') as HTMLButtonElement).disabled).toBe(false);
  });

  it('sends no estimate before the tick, estimates after it, and unticking clears it', async () => {
    dialog({ imageMode: 'edit', sourceFileId: imageEditStart.params.sourceFileId });
    await screen.findByTestId('ai-destination');
    typeText('a fox');
    expect(screen.getByTestId('ai-confirm-for-price').textContent).toBe(en.ai.confirmForPrice);
    expect((screen.getByTestId('ai-estimate-button') as HTMLButtonElement).disabled).toBe(true);
    expect(mocks.estimate).not.toHaveBeenCalled();
    fireEvent.click(screen.getByTestId('ai-send-picture'));
    fireEvent.click(screen.getByTestId('ai-estimate-button'));
    await screen.findByTestId('ai-estimate-amount');
    expect(mocks.estimate).toHaveBeenCalledTimes(1);
    fireEvent.click(screen.getByTestId('ai-send-picture'));
    await waitFor(() => expect(screen.queryByTestId('ai-estimate-amount')).toBeNull());
    expect(screen.getByTestId('ai-confirm-for-price')).toBeTruthy();
  });

  it('is not asked when generating', async () => {
    await reachStart('generate');
    expect(screen.queryByTestId('ai-send-picture')).toBeNull();
    expect((screen.getByTestId('ai-start') as HTMLButtonElement).disabled).toBe(false);
  });
});

describe('the finished job note', () => {
  it('shows the engine note beside Done', async () => {
    mocks.job.mockResolvedValue({ ...imageJob, message: 'Saved as a .bin file because its type was not recognised.' });
    dialog({});
    await screen.findByTestId('ai-destination');
    typeText('a fox');
    fireEvent.click(screen.getByTestId('ai-estimate-button'));
    await screen.findByTestId('ai-estimate-amount');
    fireEvent.click(screen.getByTestId('ai-accept'));
    fireEvent.click(screen.getByTestId('ai-start'));
    expect((await screen.findByTestId('ai-done-note', undefined, { timeout: 4000 })).textContent).toBe('Saved as a .bin file because its type was not recognised.');
  });
});

describe('the image strings', () => {
  it('exist in English and Italian, including the named refusals', () => {
    for (const catalogue of [en, itCatalogue]) {
      for (const key of ['imageMenu', 'editWithAi', 'imageTitle', 'imageEditTitle', 'imagePrompt', 'imageEditPrompt', 'imageEditNote', 'sendPicture', 'confirmForPrice'] as const) expect(catalogue.ai[key].length).toBeGreaterThan(0);
      for (const key of ['CONTENT_BLOCKED', 'ai_price_unavailable'] as const) expect(catalogue.ai.refusal[key].length).toBeGreaterThan(0);
    }
  });
});

describe.each([
  ['en', en],
  ['it', itCatalogue],
] as const)('engine codes localised in %s', (locale, catalogue) => {
  const show = () =>
    render(
      <IntlProvider locale={locale} messages={{ editorLocal: catalogue }}>
        <MantineProvider>
          <AiGenerateDialog projectId="p1" capability="image" opened onClose={vi.fn()} onCreated={onCreated} />
        </MantineProvider>
      </IntlProvider>,
    );

  it.each(['ai_image_source_too_many_pixels', 'ai_image_converter_busy'] as const)('shows %s from the catalogue', async (code) => {
    mocks.estimate.mockRejectedValue(new ApiError('raw engine text', 400, [], { code, message: 'raw engine text' }));
    show();
    await screen.findByTestId('ai-destination');
    typeText('a fox');
    fireEvent.click(screen.getByTestId('ai-estimate-button'));
    const refusals: Record<string, string> = catalogue.ai.refusal;
    expect(refusals[code]).toBeTruthy();
    expect((await screen.findByTestId('ai-message')).textContent).toBe(refusals[code]);
  });

  const invalid = locale === 'en' ? 'This file is not a picture that can be sent. Choose a PNG, JPEG or WebP picture from this project.' : "Questo file non è un'immagine che si può inviare. Scegli un'immagine PNG, JPEG o WebP di questo progetto.";
  const limited = (mb: string) => (locale === 'en' ? `This picture is larger than ${mb} MB. Choose a smaller picture to edit.` : `Questa immagine supera i ${mb} MB. Scegline una più piccola da modificare.`);
  const unlimited = locale === 'en' ? 'This picture is too large to send. Choose a smaller picture to edit.' : "Questa immagine è troppo grande per essere inviata. Scegline una più piccola da modificare.";

  it.each([
    ['ai_image_source_too_large', tooLarge.message, limited('12')],
    ['CLOUD_IMAGE_SOURCE_TOO_LARGE', 'That picture is larger than 2.95 MB. Choose a smaller picture to edit.', limited(locale === 'en' ? '2.95' : '2,95')],
    ['ai_image_source_too_large', 'raw engine text', unlimited],
    ['CLOUD_IMAGE_SOURCE_TOO_LARGE', 'raw engine text', unlimited],
    ['ai_image_source_invalid', 'raw engine text', invalid],
    ['CLOUD_IMAGE_SOURCE_INVALID', 'raw engine text', invalid],
  ])('shows %s for "%s" from the catalogue', async (code, message, expected) => {
    mocks.estimate.mockRejectedValue(new ApiError(message, 400, [], { code, message }));
    show();
    await screen.findByTestId('ai-destination');
    typeText('a fox');
    fireEvent.click(screen.getByTestId('ai-estimate-button'));
    expect((await screen.findByTestId('ai-message')).textContent).toBe(expected);
  });

  it('shows the unrecognised-format note from the catalogue, not the engine text', async () => {
    mocks.job.mockResolvedValue({ ...imageJob, message: 'raw engine text', messageCode: 'ai_result_format_unrecognised' });
    show();
    await screen.findByTestId('ai-destination');
    typeText('a fox');
    fireEvent.click(screen.getByTestId('ai-estimate-button'));
    await screen.findByTestId('ai-estimate-amount');
    fireEvent.click(screen.getByTestId('ai-accept'));
    fireEvent.click(screen.getByTestId('ai-start'));
    const notes: Record<string, string> = catalogue.ai.jobNote ?? {};
    const note = await screen.findByTestId('ai-done-note', undefined, { timeout: 4000 });
    expect(notes.ai_result_format_unrecognised).toBeTruthy();
    expect(note.textContent).toBe(notes.ai_result_format_unrecognised);
  });
});
