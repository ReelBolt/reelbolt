// @vitest-environment jsdom
import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';

const mocks = vi.hoisted(() => ({ isOrgAdmin: true }));
vi.mock('@/lib/hooks/use-auth', () => ({ useAuth: () => ({ isOrgAdmin: mocks.isOrgAdmin }) }));
vi.mock('next/link', () => ({ default: ({ children, href, ...rest }: { children: React.ReactNode; href: string }) => <a href={href} {...rest}>{children}</a> }));

import { ConnectCapabilityAction } from './ConnectCapabilityAction';

beforeAll(() => {
  window.matchMedia ??= ((q: string) => ({
    matches: false, media: q, onchange: null, addEventListener() {}, removeEventListener() {},
    addListener() {}, removeListener() {}, dispatchEvent: () => false,
  })) as unknown as typeof window.matchMedia;
});
afterEach(() => { cleanup(); mocks.isOrgAdmin = true; });
const wrap = (ui: React.ReactElement) => render(<MantineProvider>{ui}</MantineProvider>);

describe('ConnectCapabilityAction', () => {
  it('links an owner to the providers page', () => {
    wrap(<ConnectCapabilityAction code="NO_TRANSCRIPTION_PROVIDER" />);
    const link = screen.getByTestId('connect-capability');
    expect(link.textContent).toBe('Connect transcription');
    expect(link.getAttribute('href')).toBe('/org/inference-providers');
  });
  it('asks a member to contact the owner', () => {
    mocks.isOrgAdmin = false;
    wrap(<ConnectCapabilityAction code="IMAGE_ERASE_NO_PROVIDER" />);
    expect(screen.getByTestId('connect-ask-owner')).toBeTruthy();
  });
  it('renders nothing for another code', () => {
    wrap(<ConnectCapabilityAction code="INPUT_MISSING" />);
    expect(screen.queryByTestId('connect-capability')).toBeNull();
  });
});
