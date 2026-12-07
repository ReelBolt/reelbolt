/**
 * Whether the free open beta is on, read from the **server** environment per request (`OPEN_BETA_ENABLED`, the same
 * switch the API reads), so a signed-out visitor to a public page gets the right wording without any API call.
 * Run-time: a change is a container restart, not a rebuild. Wording only, never an authorization decision.
 */
export function openBetaEnabled(env: Record<string, string | undefined> = process.env): boolean {
  return env.OPEN_BETA_ENABLED?.trim().toLowerCase() === 'true';
}
