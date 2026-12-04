import React from 'react';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { cleanup, render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { SeedWarningBanner } from '../SeedWarningBanner';

beforeEach(() => {
  global.matchMedia = ((q: string) => ({ matches: false, media: q, addListener() {}, removeListener() {}, addEventListener() {}, removeEventListener() {}, dispatchEvent: () => true })) as unknown as typeof matchMedia;
});

afterEach(cleanup);

const mount = (reason: 'NoTimeline' | 'TimelineGone' | 'NotAvailable' | null) =>
  render(
    <MantineProvider>
      <SeedWarningBanner reason={reason} />
    </MantineProvider>,
  );

describe('the seed warning banner', () => {
  it('names the no-timeline case and says the footage is the original', () => {
    mount('NoTimeline');
    const banner = screen.getByTestId('seed-warning-banner');
    expect(banner.getAttribute('data-reason')).toBe('NoTimeline');
    expect(banner.textContent).toContain('This film has no timeline yet');
    expect(banner.textContent).toContain('effects were not carried over');
    expect(banner.textContent).toContain('footage below is the original');
  });

  it('names the timeline-gone case', () => {
    mount('TimelineGone');
    const banner = screen.getByTestId('seed-warning-banner');
    expect(banner.getAttribute('data-reason')).toBe('TimelineGone');
    expect(banner.textContent).toContain("This film's timeline is gone");
    expect(banner.textContent).toContain('footage below is the original');
  });

  it('names the not-available case', () => {
    mount('NotAvailable');
    const banner = screen.getByTestId('seed-warning-banner');
    expect(banner.getAttribute('data-reason')).toBe('NotAvailable');
    expect(banner.textContent).toContain("This film's timeline is not available");
    expect(banner.textContent).toContain('footage below is the original');
  });

  it('offers no close control, so it cannot be hidden while the effects are missing', () => {
    mount('NoTimeline');
    const banner = screen.getByTestId('seed-warning-banner');
    expect(banner.querySelector('button')).toBeNull();
    expect(screen.queryByRole('button')).toBeNull();
  });

  it('renders nothing when the create response carried no seed warning', () => {
    mount(null);
    expect(screen.queryByTestId('seed-warning-banner')).toBeNull();
  });
});
