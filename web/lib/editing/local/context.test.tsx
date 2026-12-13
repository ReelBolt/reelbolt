import { afterEach, describe, expect, it, vi } from 'vitest';
import { screen, waitFor, cleanup } from '@testing-library/react';
import { renderWithI18n } from '@/test/i18n';
import { CapabilityGate } from '@/components/editor/local/CapabilityGate';
import { LocalCapabilitiesProvider, useCapabilityOn } from './context';
import { LOCAL_EDITOR_TARGET } from './target';

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

function Probe() {
  return <span data-testid="probe">{String(useCapabilityOn('billing'))}</span>;
}

const serve = (body: unknown, status = 200) =>
  vi.stubGlobal('fetch', vi.fn(async () => new Response(JSON.stringify(body), { status })));

describe('hosted build (no provider)', () => {
  it('has the local target off and every capability on, and asks nobody', () => {
    const fetchSpy = vi.fn();
    vi.stubGlobal('fetch', fetchSpy);
    renderWithI18n(
      <>
        <Probe />
        <CapabilityGate feature="ai-helpers">
          <span data-testid="child">helpers</span>
        </CapabilityGate>
      </>,
      { locale: 'en' },
    );
    expect(LOCAL_EDITOR_TARGET).toBe(false);
    expect(screen.getByTestId('probe').textContent).toBe('true');
    expect(screen.getByTestId('child').textContent).toBe('helpers');
    expect(fetchSpy).not.toHaveBeenCalled();
  });
});

describe('local build (provider)', () => {
  it('explains an unavailable feature with the engine reason and shows an available one', async () => {
    serve({ engine: 'local-1', features: { billing: { available: false, reason: 'No account in the local app' }, anchors: { available: true } } });
    renderWithI18n(
      <LocalCapabilitiesProvider>
        <Probe />
        <CapabilityGate feature="billing">
          <span>never</span>
        </CapabilityGate>
        <CapabilityGate feature="anchors">
          <span data-testid="anchors">anchors</span>
        </CapabilityGate>
        <CapabilityGate feature="ai-helpers">
          <span>never</span>
        </CapabilityGate>
      </LocalCapabilitiesProvider>,
      { locale: 'en' },
    );
    await waitFor(() => expect(screen.getByTestId('capability-reason-billing').textContent).toBe('No account in the local app'));
    expect(screen.getByTestId('probe').textContent).toBe('false');
    expect(screen.getByTestId('anchors')).toBeTruthy();
    expect(screen.getByTestId('capability-reason-ai-helpers').textContent).toBe('Needs ReelBolt cloud or your own keys');
  });

  it('hides content and says nothing while the answer is pending, and never defaults to on', async () => {
    vi.stubGlobal('fetch', vi.fn(() => new Promise<Response>(() => undefined)));
    renderWithI18n(
      <LocalCapabilitiesProvider>
        <Probe />
        <CapabilityGate feature="billing">
          <span>never</span>
        </CapabilityGate>
      </LocalCapabilitiesProvider>,
      { locale: 'en' },
    );
    expect(screen.getByTestId('probe').textContent).toBe('false');
    expect(screen.queryByText('never')).toBeNull();
    expect(screen.queryByTestId('capability-reason-billing')).toBeNull();
  });

  it('keeps every feature off and explains it when the endpoint is missing', async () => {
    serve({}, 404);
    renderWithI18n(
      <LocalCapabilitiesProvider>
        <Probe />
        <CapabilityGate feature="billing">
          <span>never</span>
        </CapabilityGate>
      </LocalCapabilitiesProvider>,
      { locale: 'en' },
    );
    await waitFor(() => expect(screen.getByTestId('capability-reason-billing')).toBeTruthy());
    expect(screen.getByTestId('probe').textContent).toBe('false');
    expect(screen.queryByText('never')).toBeNull();
  });
});
