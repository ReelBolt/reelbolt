// @vitest-environment jsdom
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { cleanup, render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { CostBadge } from './CostBadge';

beforeEach(() => {
  global.matchMedia = ((q: string) => ({ matches: false, media: q, addListener() {}, removeListener() {}, addEventListener() {}, removeEventListener() {}, dispatchEvent: () => true })) as unknown as typeof matchMedia;
});
afterEach(cleanup);
const mount = (openBeta?: boolean) =>
  render(<MantineProvider><CostBadge costClass="Uses credits" withHint openBeta={openBeta} /></MantineProvider>);

describe('CostBadge', () => {
  it('says credits when the beta is off', () => {
    mount();
    expect(screen.getByText('Uses credits')).toBeTruthy();
  });

  it('says AI keys, never credits, when the open beta is on', () => {
    mount(true);
    expect(screen.getByText('Uses your AI keys')).toBeTruthy();
    expect(screen.queryByText('Uses credits')).toBeNull();
  });
});
