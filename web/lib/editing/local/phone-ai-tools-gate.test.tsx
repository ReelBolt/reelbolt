// @vitest-environment jsdom
import React from 'react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { PhoneEditor, type PhoneEditorProps } from '@/components/editor/phone/PhoneEditor';

vi.mock('@/components/editor/phone/PhoneActionBar', () => ({ PhoneActionBar: () => null }));

beforeEach(() => {
  global.matchMedia = (query: string): MediaQueryList =>
    ({ matches: false, media: query, onchange: null, addListener: () => {}, removeListener: () => {}, addEventListener: () => {}, removeEventListener: () => {}, dispatchEvent: () => true }) as MediaQueryList;
});

afterEach(cleanup);

const slot = (testId: string) => <div data-testid={testId} />;

function props(overrides: Partial<PhoneEditorProps>): PhoneEditorProps {
  return {
    name: 'Cut',
    save: { status: 'saved' } as never,
    backHref: '/editor/p',
    reviewHref: '/review',
    canUndo: false,
    canRedo: false,
    onUndo: vi.fn(),
    onRedo: vi.fn(),
    onRetry: vi.fn(),
    onSignIn: vi.fn(),
    actions: {} as never,
    readOnly: false,
    picture: slot('picture'),
    transport: slot('transport'),
    timeline: slot('timeline'),
    banner: null,
    dialogs: null,
    workspace: 'edit',
    onWorkspace: vi.fn(),
    workspaceTools: null,
    rightPanel: null,
    leftPanel: null,
    onRightTab: vi.fn(),
    onLeftTab: vi.fn(),
    ...overrides,
  };
}

async function openOverflow(editor: PhoneEditorProps) {
  render(
    <MantineProvider>
      <PhoneEditor {...editor} />
    </MantineProvider>,
  );
  fireEvent.click(await screen.findByTestId('phone-more'));
  await screen.findByTestId('phone-more-history');
}

describe('the phone editor without the AI tools slot (ai-helpers off)', () => {
  it('has no AI tools menu item and mounts no AI tools sheet', async () => {
    await openOverflow(props({ renderAiTools: undefined }));
    expect(screen.queryByTestId('phone-more-ai-tools')).toBeNull();
    expect(screen.queryByTestId('ai-tools-sheet')).toBeNull();
  });

  it('shows the menu item and mounts the sheet once the slot is passed (ai-helpers on)', async () => {
    const renderAiTools = vi.fn(() => <div data-testid="ai-tools-sheet" />);
    await openOverflow(props({ renderAiTools }));
    expect(screen.getByTestId('phone-more-ai-tools')).toBeTruthy();
    expect(screen.getByTestId('ai-tools-sheet')).toBeTruthy();
  });
});
