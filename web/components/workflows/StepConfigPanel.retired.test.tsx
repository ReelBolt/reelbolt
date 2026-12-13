// @vitest-environment jsdom
'use client';

import { describe, it, expect, vi, beforeAll, afterEach } from 'vitest';
import { render, screen, cleanup } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { StepConfigPanel } from './StepConfigPanel';
import { createDefaultVideoAnalyzeStepConfig } from './VideoAnalyzeStepConfig';
import { RETIRED_COMPILE_STEP_TYPE } from '@/lib/types/workflow';
import type { StepData } from './WorkflowStepList';

vi.mock('@/lib/hooks/use-agents', () => ({
  useAgents: () => ({ data: [{ id: 'vt-agent', agentType: 'VideoTransform' }], isLoading: false }),
}));

beforeAll(() => {
  Object.defineProperty(window, 'matchMedia', {
    writable: true,
    value: vi.fn().mockImplementation((query) => ({
      matches: false,
      media: query,
      onchange: null,
      addListener: vi.fn(),
      removeListener: vi.fn(),
      addEventListener: vi.fn(),
      removeEventListener: vi.fn(),
      dispatchEvent: vi.fn(),
    })),
  });
  global.ResizeObserver = vi.fn().mockImplementation(function () {
    return { observe: vi.fn(), unobserve: vi.fn(), disconnect: vi.fn() };
  });
});

afterEach(() => cleanup());

function makeStep(stepType: string): StepData {
  return {
    id: 's1',
    label: 'Stored step',
    agentDefinitionId: 'vt-agent',
    stepType,
    maxIterations: 3,
    selectedPriorStepOrders: [],
    parallelAgentIds: [],
    videoAnalyzeConfig: createDefaultVideoAnalyzeStepConfig(),
  } as unknown as StepData;
}

function renderPanel(step: StepData) {
  return render(
    <MantineProvider>
      <StepConfigPanel step={step} opened onClose={vi.fn()} onChange={vi.fn()} allSteps={[step]} previousSteps={[]} currentStepIndex={0} />
    </MantineProvider>,
  );
}

describe('StepConfigPanel with a stored compile step', () => {
  it('shows the runnable notice instead of a form, and no step settings', () => {
    renderPanel(makeStep(RETIRED_COMPILE_STEP_TYPE));

    const notice = screen.getByTestId('retired-step-notice');
    expect(notice.textContent).toContain('runs as usual');
    expect(notice.textContent).not.toMatch(/cannot be edited or run/);
    expect(screen.queryByText('Step settings')).toBeNull();
  });
});

describe('StepConfigPanel with a converted timeline step', () => {
  it('shows the runnable notice instead of a form, and no step settings', () => {
    renderPanel(makeStep('ResolveRunTimeline'));

    const notice = screen.getByTestId('resolve-run-timeline-notice');
    expect(notice.textContent).toContain('runs as usual');
    expect(screen.queryByText('Step settings')).toBeNull();
  });
});
