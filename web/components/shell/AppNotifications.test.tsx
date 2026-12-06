import { act, render } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { AppNotifications, DEFAULT_TOAST_LIMIT, PHONE_PERSISTENT_TOAST_MS, PHONE_TOAST_LIMIT } from './AppNotifications';

let deviceClass = 'desktop';
const state = vi.hoisted(() => ({
  props: null as { limit?: number; position?: string } | null,
  store: { notifications: [] as Array<{ id: string; autoClose?: number | false }>, queue: [] as Array<{ id: string }> },
  hide: vi.fn(),
}));

vi.mock('@/lib/hooks/use-device-class', () => ({ useDeviceClass: () => deviceClass }));
vi.mock('@mantine/notifications', () => ({
  Notifications: (props: { limit?: number; position?: string }) => {
    state.props = props;
    return null;
  },
  useNotifications: () => state.store,
  notifications: { hide: (id: string) => state.hide(id) },
}));

describe('AppNotifications', () => {
  beforeEach(() => {
    state.props = null;
    state.store = { notifications: [], queue: [] };
    state.hide.mockClear();
    vi.useFakeTimers();
  });
  afterEach(() => vi.useRealTimers());

  it('shows one toast at a time on a phone and queues the rest', () => {
    deviceClass = 'phone';
    render(<AppNotifications />);
    expect(state.props).toMatchObject({ limit: PHONE_TOAST_LIMIT, position: 'top-right' });
    expect(PHONE_TOAST_LIMIT).toBe(1);
  });

  it.each(['tablet', 'desktop'])('keeps the usual limit on a %s and never closes a toast', (device) => {
    deviceClass = device;
    state.store = { notifications: [{ id: 'a', autoClose: false }], queue: [{ id: 'b' }] };
    render(<AppNotifications />);
    expect(state.props?.limit).toBe(DEFAULT_TOAST_LIMIT);
    act(() => vi.advanceTimersByTime(PHONE_PERSISTENT_TOAST_MS * 2));
    expect(state.hide).not.toHaveBeenCalled();
  });

  it('on a phone, a toast that never closes gives its slot to a waiting one', () => {
    deviceClass = 'phone';
    state.store = { notifications: [{ id: 'sticky', autoClose: false }], queue: [{ id: 'next' }] };
    render(<AppNotifications />);
    act(() => vi.advanceTimersByTime(PHONE_PERSISTENT_TOAST_MS - 1));
    expect(state.hide).not.toHaveBeenCalled();
    act(() => vi.advanceTimersByTime(1));
    expect(state.hide).toHaveBeenCalledWith('sticky');
  });

  it('on a phone, a persistent toast with nothing waiting stays', () => {
    deviceClass = 'phone';
    state.store = { notifications: [{ id: 'sticky', autoClose: false }], queue: [] };
    render(<AppNotifications />);
    act(() => vi.advanceTimersByTime(PHONE_PERSISTENT_TOAST_MS * 3));
    expect(state.hide).not.toHaveBeenCalled();
  });
});
