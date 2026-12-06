import { afterEach, describe, expect, it, vi } from 'vitest';

const notFound = vi.hoisted(() =>
  vi.fn(() => {
    throw new Error('NEXT_NOT_FOUND');
  }),
);
vi.mock('next/navigation', () => ({ notFound }));

import AdminPartnersLayout from './layout';

afterEach(() => {
  vi.unstubAllEnvs();
  notFound.mockClear();
});

describe('the admin Partners layout', () => {
  it('answers 404 when AFFILIATES_ENABLED is off', () => {
    vi.stubEnv('AFFILIATES_ENABLED', 'false');
    expect(() => AdminPartnersLayout({ children: null })).toThrow('NEXT_NOT_FOUND');
    expect(notFound).toHaveBeenCalled();
  });

  it('renders the page when AFFILIATES_ENABLED is true', () => {
    vi.stubEnv('AFFILIATES_ENABLED', 'true');
    expect(() => AdminPartnersLayout({ children: null })).not.toThrow();
    expect(notFound).not.toHaveBeenCalled();
  });
});
