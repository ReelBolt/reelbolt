import type { UserInfo } from '../../types/auth';

/** The one account of the local editor, which has no sign-in: every stored editor entry on the device belongs to it. */
export const LOCAL_EDITOR_USER: Readonly<UserInfo> = Object.freeze({ email: 'editor@local.invalid', displayName: '', mustChangePassword: false });

/** Stands in for the account cookie reader in the local build. */
export function readLocalUser(): UserInfo {
  return LOCAL_EDITOR_USER;
}
