'use client';

import { useEffect } from 'react';
import { Notifications, notifications, useNotifications } from '@mantine/notifications';
import { useDeviceClass } from '@/lib/hooks/use-device-class';

/** Mantine shows five toasts at once by default; a phone has room for one before they cover the editor's controls. */
export const PHONE_TOAST_LIMIT = 1;
export const DEFAULT_TOAST_LIMIT = 5;

/** A toast that never closes by itself gives its slot back after this long once another one is waiting (phone only). */
export const PHONE_PERSISTENT_TOAST_MS = 10_000;

/** With a limit of one, a toast that stays until dismissed would hold back every later one (refusals, Undo). */
function PhoneQueueRelease() {
  const { notifications: shown, queue } = useNotifications();
  const stuck = queue.length > 0 ? shown.find((n) => n.autoClose === false) : undefined;
  const stuckId = stuck?.id;
  useEffect(() => {
    if (!stuckId) return undefined;
    const timer = setTimeout(() => notifications.hide(stuckId), PHONE_PERSISTENT_TOAST_MS);
    return () => clearTimeout(timer);
  }, [stuckId]);
  return null;
}

export function AppNotifications() {
  const phone = useDeviceClass() === 'phone';
  return (
    <>
      <Notifications position="top-right" limit={phone ? PHONE_TOAST_LIMIT : DEFAULT_TOAST_LIMIT} />
      {phone && <PhoneQueueRelease />}
    </>
  );
}
